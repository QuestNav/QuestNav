using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using QuestNav.Utils;

namespace QuestNav.Network
{
    /// <summary>
    /// Tracks the headset's local IPv4 address without blocking the caller.
    /// Lookups run on the thread pool with at most one in flight; results are applied and
    /// <see cref="Changed"/> is raised only from <see cref="Poll"/>, on the caller's thread.
    /// </summary>
    /// <remarks>
    /// The address is the one the routing table picks for traffic to the robot, so with USB
    /// Ethernet and Wi-Fi both up it is the address the robot sees. Without a route, the current
    /// address is kept while the headset still has it. A lookup that throws keeps the current
    /// address and retries at the next refresh.
    /// </remarks>
    public sealed class LocalAddressMonitor
    {
        /// <summary>The "no address" value of <see cref="INetworkTableConnection.IpAddress"/>.</summary>
        public const string NoAddress = "127.0.0.1";

        /// <summary>How long to wait after a lookup completes before starting the next.</summary>
        public const double DefaultRefreshSeconds = 5.0;

        /// <summary>Probed while no robot address is known, so the default route decides.</summary>
        private static readonly IPAddress DefaultRouteTarget = IPAddress.Parse("8.8.8.8");

        private readonly Func<IPAddress, IPAddress> routeSource;
        private readonly Func<IEnumerable<IPAddress>> assignedAddresses;
        private readonly Func<double> clock;
        private readonly double refreshSeconds;
        private Task<IPAddress> inFlight;
        private IPAddress inFlightTarget;
        private double nextLookupAt = double.NegativeInfinity;
        private bool lookupFailing;
        private IPAddress robotAddress;

        /// <param name="routeSource">
        /// Source address for traffic to a target, or null when there is no route. Run off the
        /// calling thread.
        /// </param>
        /// <param name="assignedAddresses">The headset's current addresses. Run off the calling thread.</param>
        /// <param name="clock">Monotonic time in seconds</param>
        public LocalAddressMonitor(
            Func<IPAddress, IPAddress> routeSource = null,
            Func<IEnumerable<IPAddress>> assignedAddresses = null,
            Func<double> clock = null,
            double refreshSeconds = DefaultRefreshSeconds
        )
        {
            this.routeSource = routeSource ?? RouteSourceAddress;
            this.assignedAddresses = assignedAddresses ?? InterfaceAddresses;
            if (clock == null)
            {
                var stopwatch = Stopwatch.StartNew();
                clock = () => stopwatch.Elapsed.TotalSeconds;
            }
            this.clock = clock;
            this.refreshSeconds = refreshSeconds;
        }

        /// <summary>
        /// The selected IPv4 address, or null when none is known. Never loopback or unspecified.
        /// </summary>
        public string Address { get; private set; }

        /// <summary>
        /// The robot's address, or null to use the default route. A change is looked up at the
        /// next <see cref="Poll"/>.
        /// </summary>
        public IPAddress RobotAddress
        {
            get => robotAddress;
            set
            {
                if (Equals(value, robotAddress))
                    return;
                robotAddress = value;
                nextLookupAt = double.NegativeInfinity;
            }
        }

        /// <summary>
        /// Raised from <see cref="Poll"/> when <see cref="Address"/> changes; null means lost.
        /// </summary>
        public event Action<string> Changed;

        /// <summary>The running lookup, if any. Exposed for tests.</summary>
        internal Task InFlightLookup => inFlight;

        /// <summary>The robot's address on the FRC network, 10.TE.AM.2, or null for an invalid team.</summary>
        public static IPAddress RobotAddressForTeam(int teamNumber)
        {
            if (teamNumber <= 0 || teamNumber > 25599)
                return null;
            return new IPAddress(
                new byte[] { 10, (byte)(teamNumber / 100), (byte)(teamNumber % 100), 2 }
            );
        }

        /// <summary>
        /// Applies a finished lookup and starts the next one when due. Never waits for a lookup.
        /// </summary>
        public void Poll()
        {
            if (inFlight != null)
            {
                if (!inFlight.IsCompleted)
                    return;
                var finished = inFlight;
                inFlight = null;
                // A robot address set during the lookup is looked up right away
                nextLookupAt = Equals(inFlightTarget, robotAddress)
                    ? clock() + refreshSeconds
                    : double.NegativeInfinity;
                Apply(finished);
            }

            if (clock() >= nextLookupAt)
            {
                var target = robotAddress;
                string current = Address;
                inFlightTarget = target;
                inFlight = Task.Run(() =>
                    Select(routeSource(target ?? DefaultRouteTarget), current, assignedAddresses)
                );
            }
        }

        private void Apply(Task<IPAddress> finished)
        {
            if (finished.Status != TaskStatus.RanToCompletion)
            {
                // Read on every failure, not only the logged one, so the fault is observed
                var error = finished.Exception;
                if (!lookupFailing)
                {
                    string reason =
                        error == null
                            ? "canceled"
                            : string.Join(
                                "; ",
                                error.Flatten().InnerExceptions.Select(e => e.Message)
                            );
                    QueuedLogger.LogWarning(
                        $"Local address lookup failed; keeping {Address ?? "no address"}: {reason}"
                    );
                }
                lookupFailing = true;
                return;
            }
            lookupFailing = false;

            string next = finished.Result?.ToString();
            if (next == Address)
                return;

            Address = next;
            Changed?.Invoke(next);
        }

        /// <summary>
        /// The route's source address when usable, otherwise the current address while the
        /// headset still has it, otherwise null.
        /// </summary>
        internal static IPAddress Select(
            IPAddress routeSource,
            string current,
            Func<IEnumerable<IPAddress>> assignedAddresses
        )
        {
            if (IsUsable(routeSource))
                return routeSource;
            if (current == null)
                return null;
            return assignedAddresses().FirstOrDefault(a => IsUsable(a) && a.ToString() == current);
        }

        /// <summary>True for an IPv4 address other than loopback, unspecified, or broadcast.</summary>
        internal static bool IsUsable(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork)
                return false;
            byte[] b = address.GetAddressBytes();
            return b[0] != 0
                && b[0] != 127
                && !(b[0] == 255 && b[1] == 255 && b[2] == 255 && b[3] == 255);
        }

        /// <summary>
        /// Source address for traffic to <paramref name="target"/>, or null when there is no
        /// route. Connecting a UDP socket only selects a route, so no packets are sent.
        /// </summary>
        private static IPAddress RouteSourceAddress(IPAddress target)
        {
            try
            {
                using var socket = new Socket(
                    AddressFamily.InterNetwork,
                    SocketType.Dgram,
                    ProtocolType.Udp
                );
                socket.Connect(new IPEndPoint(target, 65530));
                return (socket.LocalEndPoint as IPEndPoint)?.Address;
            }
            catch (SocketException e)
                when (e.SocketErrorCode == SocketError.NetworkUnreachable
                    || e.SocketErrorCode == SocketError.HostUnreachable
                    || e.SocketErrorCode == SocketError.NetworkDown
                    || e.SocketErrorCode == SocketError.AddressNotAvailable
                )
            {
                return null;
            }
        }

        private static IEnumerable<IPAddress> InterfaceAddresses() =>
            NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(i => i.OperationalStatus == OperationalStatus.Up)
                .SelectMany(i => i.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address)
                .ToList();
    }
}
