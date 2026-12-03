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
        private static IPAddress Ip(string s) => IPAddress.Parse(s);

        private static LocalAddressLookup Hosts(IPAddress preferred, params string[] candidates) =>
            new LocalAddressLookup(preferred, Array.ConvertAll(candidates, Ip));

        /// <summary>Scripted lookup: each call takes the next result, optionally gated.</summary>
        private sealed class Resolver
        {
            public readonly Queue<Func<LocalAddressLookup>> Script =
                new Queue<Func<LocalAddressLookup>>();
            public int Calls,
                Active,
                MaxActive,
                ThreadId = -1;
            public ManualResetEventSlim Gate = new ManualResetEventSlim(true);

            public LocalAddressLookup Lookup()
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
                    return Script.Dequeue()();
                }
                finally
                {
                    Interlocked.Decrement(ref Active);
                }
            }
        }

        private sealed class Harness
        {
            public readonly Resolver Resolver = new Resolver();
            public double Now;
            public readonly LocalAddressMonitor Monitor;
            public readonly List<string> Changes = new List<string>();
            public readonly List<int> ChangeThreads = new List<int>();

            public Harness()
            {
                Monitor = new LocalAddressMonitor(Resolver.Lookup, () => Now, refreshSeconds: 5);
                Monitor.Changed += a =>
                {
                    Changes.Add(a ?? "none");
                    ChangeThreads.Add(Environment.CurrentManagedThreadId);
                };
            }

            public void Next(LocalAddressLookup result) => Resolver.Script.Enqueue(() => result);

            public void NextThrows(Exception e) => Resolver.Script.Enqueue(() => throw e);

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

        [Test]
        public void ReorderedResultsDoNotAlternate()
        {
            var h = new Harness();
            h.Next(Hosts(null, "192.168.1.2", "10.0.0.2"));
            h.Next(Hosts(null, "192.168.1.2", "10.0.0.2"));
            h.Next(Hosts(null, "10.0.0.2", "192.168.1.2"));
            h.Next(Hosts(null, "192.168.1.2", "10.0.0.2"));
            for (int i = 0; i < 4; i++)
                h.Cycle();
            Assert.AreEqual("10.0.0.2", h.History);

            // The current address is kept while the host still has it, even if a lower one appears
            h.Next(Hosts(null, "10.0.0.1", "192.168.1.2", "10.0.0.2"));
            h.Cycle();
            Assert.AreEqual("10.0.0.2", h.History);
        }

        [Test]
        public void PrefersRouteAddressAndIgnoresUnusableOnes()
        {
            var h = new Harness();
            h.Next(Hosts(null, "127.0.0.1", "0.0.0.0", "255.255.255.255", "::1", "fe80::1"));
            h.Cycle();
            Assert.IsEmpty(h.Changes);
            Assert.IsNull(h.Monitor.Address);

            h.Next(Hosts(Ip("127.0.0.1"), "169.254.3.4", "172.22.11.2"));
            h.Cycle();
            Assert.AreEqual("172.22.11.2", h.History, "link-local is used last");

            h.Next(Hosts(Ip("10.12.34.5"), "172.22.11.2"));
            h.Cycle();
            h.Next(Hosts(Ip("10.12.34.5"), "172.22.11.2", "10.12.34.5"));
            h.Cycle();
            Assert.AreEqual("172.22.11.2 -> 10.12.34.5", h.History);

            // Route temporarily unknown: the current address stays while the host still has it
            h.Next(Hosts(null, "172.22.11.2", "10.12.34.5"));
            h.Cycle();
            Assert.AreEqual("10.12.34.5", h.Monitor.Address);
        }

        [Test]
        public void LookupErrorsKeepTheAddressAndLossClearsIt()
        {
            var h = new Harness();
            h.Next(Hosts(Ip("10.0.0.5")));
            h.Cycle();
            h.NextThrows(new SocketException((int)SocketError.HostNotFound));
            h.NextThrows(new InvalidOperationException("resolver broke"));
            h.Cycle();
            h.Cycle();
            Assert.AreEqual("10.0.0.5", h.Monitor.Address);

            h.Next(Hosts(Ip("10.0.0.6")));
            h.Cycle();
            h.Next(Hosts(null));
            h.Cycle();
            h.Next(Hosts(Ip("10.0.0.6")));
            h.Cycle();
            Assert.AreEqual("10.0.0.5 -> 10.0.0.6 -> none -> 10.0.0.6", h.History);

            int pollingThread = Environment.CurrentManagedThreadId;
            Assert.IsTrue(h.ChangeThreads.TrueForAll(t => t == pollingThread), "raised by Poll");
            Assert.AreNotEqual(pollingThread, h.Resolver.ThreadId, "lookup runs off the thread");
        }

        [Test]
        public void SlowLookupNeverBlocksOrOverlaps()
        {
            var h = new Harness();
            h.Resolver.Gate = new ManualResetEventSlim(false);
            h.Next(Hosts(Ip("10.0.0.7")));
            h.Monitor.Poll();
            var slow = h.Monitor.InFlightLookup;
            SpinWait.SpinUntil(() => h.Resolver.Active == 1, 2000);

            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                h.Now += 1;
                h.Monitor.Poll();
            }
            Assert.Less(watch.ElapsedMilliseconds, 500, "Poll waited for the lookup");
            Assert.AreEqual(1, h.Resolver.Calls);
            Assert.AreSame(slow, h.Monitor.InFlightLookup);
            Assert.IsNull(h.Monitor.Address);

            h.Resolver.Gate.Set();
            SpinWait.SpinUntil(() => slow.IsCompleted, 2000);
            Assert.IsEmpty(h.Changes, "results wait for Poll");
            h.Monitor.Poll();
            Assert.AreEqual("10.0.0.7", h.History);
            Assert.IsNull(h.Monitor.InFlightLookup, "no restart right after applying");

            h.Now += 4.9;
            h.Monitor.Poll();
            Assert.IsNull(h.Monitor.InFlightLookup, "next lookup waits for the refresh interval");
            h.Next(Hosts(Ip("10.0.0.7")));
            h.Now += 0.1;
            h.Monitor.Poll();
            Assert.IsNotNull(h.Monitor.InFlightLookup);
            Assert.AreEqual(1, h.Resolver.MaxActive);
        }

        [Test]
        public void SelectionIgnoresInputOrder()
        {
            var forward = LocalAddressMonitor.Select(
                null,
                null,
                new[] { Ip("192.168.0.9"), Ip("10.1.1.1"), Ip("169.254.0.1") }
            );
            var reverse = LocalAddressMonitor.Select(
                null,
                null,
                new[] { Ip("169.254.0.1"), Ip("10.1.1.1"), Ip("192.168.0.9") }
            );
            Assert.AreEqual(Ip("10.1.1.1"), forward);
            Assert.AreEqual(forward, reverse);
        }

        [Test]
        public void LookupPolicy()
        {
            int interfaceCalls = 0,
                hostNameCalls = 0;
            Func<IReadOnlyList<IPAddress>> Interfaces(params string[] a) =>
                () =>
                {
                    interfaceCalls++;
                    return Array.ConvertAll(a, Ip);
                };
            Func<IReadOnlyList<IPAddress>> HostName(params string[] a) =>
                () =>
                {
                    hostNameCalls++;
                    return Array.ConvertAll(a, Ip);
                };
            Func<IReadOnlyList<IPAddress>> Fails(SocketError e) =>
                () => throw new SocketException((int)e);
            Func<IReadOnlyList<IPAddress>> unsupported = () =>
            {
                interfaceCalls++;
                throw new PlatformNotSupportedException();
            };
            Func<IPAddress> Route(string a) => () => a == null ? null : Ip(a);
            Func<IPAddress> routeFails = () =>
                throw new SocketException((int)SocketError.AccessDenied);
            IPAddress Selected(LocalAddressLookup r) =>
                LocalAddressMonitor.Select(null, r.Preferred, r.Candidates);

            // A usable route answer skips the slower sources entirely
            var r = LocalAddressMonitor.Lookup(
                Route("10.0.0.9"),
                Interfaces("10.0.0.1"),
                HostName("10.0.0.2")
            );
            Assert.AreEqual(Ip("10.0.0.9"), r.Preferred);
            Assert.AreEqual(0, interfaceCalls + hostNameCalls);

            // No route: interfaces supply the address and DNS is not consulted
            r = LocalAddressMonitor.Lookup(
                Route(null),
                Interfaces("127.0.0.1", "172.22.11.2"),
                HostName("10.0.0.2")
            );
            Assert.AreEqual(Ip("172.22.11.2"), Selected(r));
            Assert.AreEqual(0, hostNameCalls);

            // No route, no interface address and no host name address is a successful "none"
            r = LocalAddressMonitor.Lookup(Route(null), Interfaces("127.0.0.1"), HostName());
            Assert.IsNull(Selected(r));

            // Interfaces that list nothing usable fall back to the host name
            r = LocalAddressMonitor.Lookup(Route(null), Interfaces(), HostName("10.0.0.4"));
            Assert.AreEqual(Ip("10.0.0.4"), Selected(r));

            // Enumeration unsupported: the host name is the fallback
            r = LocalAddressMonitor.Lookup(Route(null), unsupported, HostName("10.0.0.2"));
            Assert.AreEqual(Ip("10.0.0.2"), Selected(r));
            r = LocalAddressMonitor.Lookup(Route(null), unsupported, HostName("127.0.0.1"));
            Assert.IsNull(Selected(r));

            // A resolver error after an empty enumeration is still a successful "none"
            r = LocalAddressMonitor.Lookup(Route(null), Interfaces(), Fails(SocketError.TryAgain));
            Assert.IsNull(Selected(r));

            // Errors are not "none": they throw so the monitor keeps the current address
            Assert.Throws<AggregateException>(() =>
                LocalAddressMonitor.Lookup(Route(null), unsupported, Fails(SocketError.TryAgain))
            );
            Assert.Throws<AggregateException>(() =>
                LocalAddressMonitor.Lookup(routeFails, Interfaces(), HostName())
            );
            r = LocalAddressMonitor.Lookup(routeFails, Interfaces("10.0.0.3"), HostName());
            Assert.AreEqual(Ip("10.0.0.3"), Selected(r));

            // Every source's error is kept for the log
            var error = Assert.Throws<AggregateException>(() =>
                LocalAddressMonitor.Lookup(routeFails, unsupported, HostName("127.0.0.1"))
            );
            Assert.AreEqual(2, error.InnerExceptions.Count);
            Assert.IsInstanceOf<SocketException>(error.InnerExceptions[0]);
            Assert.IsInstanceOf<PlatformNotSupportedException>(error.InnerExceptions[1]);
        }
    }
}
