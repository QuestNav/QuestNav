using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using NUnit.Framework;
using QuestNav.Network;

namespace QuestNav.Tests
{
    public class LocalAddressMonitorTests
    {
        private static IPAddress Ip(string s) => s == null ? null : IPAddress.Parse(s);

        /// <summary>Scripted network: each route lookup takes the next result, optionally gated.</summary>
        private sealed class Network
        {
            public readonly Queue<Func<IPAddress>> Routes = new Queue<Func<IPAddress>>();
            public readonly List<IPAddress> Targets = new List<IPAddress>();
            public IPAddress[] Assigned = Array.Empty<IPAddress>();
            public int Calls,
                Active,
                MaxActive,
                ThreadId = -1;
            public ManualResetEventSlim Gate = new ManualResetEventSlim(true);

            public IPAddress Route(IPAddress target)
            {
                Interlocked.Increment(ref Calls);
                int active = Interlocked.Increment(ref Active);
                if (active > MaxActive)
                    MaxActive = active;
                ThreadId = Environment.CurrentManagedThreadId;
                try
                {
                    // Bounded, so a Poll that waits for the lookup fails the test instead of hanging
                    Gate.Wait(TimeSpan.FromSeconds(5));
                    lock (Targets)
                        Targets.Add(target);
                    return Routes.Dequeue()();
                }
                finally
                {
                    Interlocked.Decrement(ref Active);
                }
            }
        }

        private sealed class Harness
        {
            public readonly Network Network = new Network();
            public double Now;
            public readonly LocalAddressMonitor Monitor;
            public readonly List<string> Changes = new List<string>();
            public readonly List<int> ChangeThreads = new List<int>();

            public Harness()
            {
                Monitor = new LocalAddressMonitor(Network.Route, () => Network.Assigned, () => Now);
                Monitor.Changed += a =>
                {
                    Changes.Add(a ?? "none");
                    ChangeThreads.Add(Environment.CurrentManagedThreadId);
                };
            }

            public void Route(string source) => Network.Routes.Enqueue(() => Ip(source));

            public void RouteThrows(Exception e) => Network.Routes.Enqueue(() => throw e);

            public void Assign(params string[] addresses) =>
                Network.Assigned = Array.ConvertAll(addresses, Ip);

            /// <summary>Starts a worker lookup, waits for it to finish, then polls to apply it.</summary>
            public void Cycle()
            {
                Monitor.Poll();
                var task = Monitor.InFlightLookup;
                Assert.IsNotNull(task, "no lookup started");
                Assert.IsTrue(SpinWait.SpinUntil(() => task.IsCompleted, 2000), "lookup hung");
                Monitor.Poll();
                Now += 5;
            }

            public string History => string.Join(" -> ", Changes);
        }

        [TestCase(5152, "10.51.52.2")]
        [TestCase(254, "10.2.54.2")]
        [TestCase(1, "10.0.1.2")]
        [TestCase(12345, "10.123.45.2")]
        [TestCase(25599, "10.255.99.2")]
        [TestCase(0, null)]
        [TestCase(-1, null)]
        [TestCase(25600, null)]
        public void RobotAddressForTeam(int team, string expected)
        {
            Assert.AreEqual(Ip(expected), LocalAddressMonitor.RobotAddressForTeam(team));
        }

        [Test]
        public void ProbesTowardTheRobot()
        {
            var h = new Harness();
            h.Route("192.168.1.20");
            h.Cycle();
            Assert.AreEqual(Ip("8.8.8.8"), h.Network.Targets[0], "default route without a robot");

            // USB Ethernet on the robot network, Wi-Fi with internet as the default route
            h.Monitor.RobotAddress = Ip("10.51.52.2");
            h.Route("10.51.52.11");
            h.Cycle();
            Assert.AreEqual(Ip("10.51.52.2"), h.Network.Targets[1]);
            Assert.AreEqual("192.168.1.20 -> 10.51.52.11", h.History);
        }

        [Test]
        public void RobotAddressChangeLooksUpAgainRightAway()
        {
            var h = new Harness();
            h.Network.Gate = new ManualResetEventSlim(false);
            h.Route("192.168.1.20");
            h.Monitor.Poll();
            var first = h.Monitor.InFlightLookup;
            Assert.IsTrue(
                SpinWait.SpinUntil(() => h.Network.Active == 1, 2000),
                "lookup never started"
            );

            // Set while the default-route lookup is running
            h.Monitor.RobotAddress = Ip("10.51.52.2");
            h.Network.Gate.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => first.IsCompleted, 2000), "lookup hung");
            h.Route("10.51.52.11");
            h.Monitor.Poll();
            var second = h.Monitor.InFlightLookup;
            Assert.IsNotNull(second, "the new target doesn't wait a refresh");
            Assert.IsTrue(SpinWait.SpinUntil(() => second.IsCompleted, 2000), "lookup hung");
            h.Monitor.Poll();
            Assert.AreEqual("192.168.1.20 -> 10.51.52.11", h.History);

            // Setting the same address again doesn't start a lookup early
            h.Monitor.RobotAddress = Ip("10.51.52.2");
            h.Monitor.Poll();
            Assert.IsNull(h.Monitor.InFlightLookup);
        }

        [Test]
        public void KeepsTheAddressWithoutARouteWhileTheHeadsetHasIt()
        {
            var h = new Harness();
            h.Route("10.51.52.11");
            h.Cycle();

            h.Assign("192.168.1.20", "10.51.52.11");
            h.Route(null);
            h.Cycle();
            h.Route("127.0.0.1");
            h.Cycle();
            Assert.AreEqual("10.51.52.11", h.History, "kept while assigned");

            h.Assign("192.168.1.20");
            h.Route(null);
            h.Cycle();
            Assert.AreEqual("10.51.52.11 -> none", h.History, "no route and no longer assigned");

            h.Route(null);
            h.Cycle();
            Assert.AreEqual("10.51.52.11 -> none", h.History, "no address is not picked at random");
        }

        [Test]
        public void LookupErrorsKeepTheAddress()
        {
            var h = new Harness();
            h.Route("10.0.0.5");
            h.Cycle();
            h.RouteThrows(new SocketException((int)SocketError.AccessDenied));
            h.RouteThrows(new InvalidOperationException("broke"));
            h.Cycle();
            h.Cycle();
            Assert.AreEqual("10.0.0.5", h.Monitor.Address);

            h.Route("10.0.0.6");
            h.Cycle();
            Assert.AreEqual("10.0.0.5 -> 10.0.0.6", h.History);
        }

        [Test]
        public void SlowLookupNeverBlocksOrOverlaps()
        {
            var h = new Harness();
            h.Network.Gate = new ManualResetEventSlim(false);
            h.Route("10.0.0.7");
            h.Monitor.Poll();
            var slow = h.Monitor.InFlightLookup;
            Assert.IsTrue(
                SpinWait.SpinUntil(() => h.Network.Active == 1, 2000),
                "lookup never started"
            );

            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                h.Now += 1;
                h.Monitor.Poll();
            }
            Assert.Less(watch.ElapsedMilliseconds, 500, "Poll waited for the lookup");
            Assert.AreEqual(1, h.Network.Calls);
            Assert.AreSame(slow, h.Monitor.InFlightLookup);
            Assert.IsNull(h.Monitor.Address);

            h.Network.Gate.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => slow.IsCompleted, 2000), "lookup hung");
            Assert.IsEmpty(h.Changes, "results wait for Poll");
            h.Monitor.Poll();
            Assert.AreEqual("10.0.0.7", h.History);
            int pollingThread = Environment.CurrentManagedThreadId;
            Assert.IsTrue(h.ChangeThreads.TrueForAll(t => t == pollingThread), "raised by Poll");
            Assert.AreNotEqual(pollingThread, h.Network.ThreadId, "lookup runs off the thread");
            Assert.IsNull(h.Monitor.InFlightLookup, "no restart right after applying");

            h.Now += 4.9;
            h.Monitor.Poll();
            Assert.IsNull(h.Monitor.InFlightLookup, "next lookup waits for the refresh interval");
            h.Route("10.0.0.7");
            h.Now += 0.1;
            h.Monitor.Poll();
            Assert.IsNotNull(h.Monitor.InFlightLookup);
            Assert.AreEqual(1, h.Network.MaxActive);
        }
    }
}
