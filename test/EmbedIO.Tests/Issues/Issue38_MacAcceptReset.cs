using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO.PlatformTests;
using EmbedIO.Tests.TestObjects;
using NUnit.Framework;

namespace EmbedIO.Tests.Issues
{
    public class Issue38_MacAcceptReset
    {
        // Keep server ports below OS dynamic ranges (Linux 32768+, Windows/macOS 49152+)
        // and above Resources.GetServerAddress() (11000+) so client TIME_WAIT sockets never collide.
        private const int PortRangeFirst = 20000;
        private const int PortRangeSize = 10000;
        private static int _nextPortOffset = Random.Shared.Next(PortRangeSize);

        [TestCase(false, false, false, false)]
        [TestCase(false, false, true, false)]
        [TestCase(false, true, false, false)]
        [TestCase(false, true, true, false)]
        [TestCase(true, false, false, false)]
        [TestCase(true, false, true, false)]
        [TestCase(true, true, false, false)]
        [TestCase(true, true, true, false)]
        [TestCase(false, true, false, true)]
        [TestCase(false, true, true, true)]
        [TestCase(true, true, false, true)]
        [TestCase(true, true, true, true)]
        public async Task ImmediateResetsKeepFreshHttpAndHttpsConnectionsAvailable(bool secure, bool ipv6, bool partialRequest, bool dualStack)
        {
            using var certificate = HttpsSmoke.CreateCertificate();
            var (prefix, url) = GetEndpoint(secure, ipv6, dualStack);
            using var server = HttpsSmoke.CreateServer(prefix, certificate);
            using var stop = new CancellationTokenSource();
            var running = server.RunAsync(stop.Token);
            using var client = HttpsSmoke.CreateClient(certificate);
            // Every healthy probe must exercise another accept, rather than pooled keep-alive.
            client.DefaultRequestHeaders.ConnectionClose = true;
            var address = new Uri(url);
            try
            {
                for (var batch = 0; batch < 20; batch++)
                {
                    await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
                    {
                        using var socket = new TcpClient(ipv6 && !dualStack ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
                        await socket.ConnectAsync(ipv6 && !dualStack ? IPAddress.IPv6Loopback : IPAddress.Loopback, address.Port);
                        if (partialRequest)
                            await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost:"));
                        // Deliberately do NOT wait for a server accept or parser progress.
                        socket.Client.LingerState = new LingerOption(true, 0);
                        socket.Close();
                    }));
                    Assert.That(await client.GetStringAsync(url), Is.EqualTo(secure ? "encrypted" : "plaintext"));
                }

                Assert.That(server.State, Is.EqualTo(WebServerState.Listening));
            }
            finally
            {
                stop.Cancel();
                await running.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task IdleAcceptWorkerCompletesWhenEndpointStops(bool ipv6, bool dispose)
        {
            var (url, _) = GetEndpoint(false, ipv6, false);
            using var listener = new Net.HttpListener();
            listener.AddPrefix(url);
            listener.Start();
            // Observe the internal worker so shutdown cannot pass while leaking a thread.
            var endpoint = TcpRegistrationInventory.Find(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, new Uri(url).Port);
            var worker = (Task?)((endpoint ?? throw new AssertionException("Expected a non-null test value.")).GetType().GetField("_acceptWorker", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new AssertionException("Expected a non-null test value.")).GetValue(endpoint);
            var ownedLoop = typeof(WebServer).Assembly.GetType("EmbedIO.Net.Internal.TcpAcceptLoop") != null;
            Assert.That(worker != null, Is.EqualTo(ownedLoop || ipv6 && RuntimeInformation.IsOSPlatform(OSPlatform.OSX)));
            if (dispose)
                listener.Dispose();
            else
                listener.Stop();
            if (worker != null)
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(listener.IsListening, Is.False);
        }

        [Test]
        public async Task DualStackPortAllocationSkipsPortsOccupiedOnIpv4()
        {
            if (!Socket.OSSupportsIPv6)
                Assert.Ignore("IPv6 is unavailable on this host.");

            var occupiedPort = AllocatePort(ipv6: true, dualStack: true);
            var fallbackPort = AllocatePort(ipv6: true, dualStack: true);
            Assert.That(fallbackPort, Is.Not.EqualTo(occupiedPort));

            using var ipv4Occupant = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            ipv4Occupant.Bind(new IPEndPoint(IPAddress.Loopback, occupiedPort));
            ipv4Occupant.Listen(1);

            Assert.That(TryProbePort(occupiedPort, ipv6: true, dualStack: true), Is.False);

            var candidates = new Queue<int>([occupiedPort, fallbackPort]);
            var selected = AllocatePort(ipv6: true, dualStack: true, candidates.Dequeue);
            Assert.That(selected, Is.EqualTo(fallbackPort));

            using var certificate = HttpsSmoke.CreateCertificate();
            using var server = HttpsSmoke.CreateServer($"http://+:{selected}/", certificate);
            using var stop = new CancellationTokenSource();
            var running = server.RunAsync(stop.Token);
            using var client = HttpsSmoke.CreateClient(certificate);
            try
            {
                Assert.That(await client.GetStringAsync($"http://127.0.0.1:{selected}/"), Is.EqualTo("plaintext"));
            }
            finally
            {
                stop.Cancel();
                await running.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        [Test]
        public void LoopbackPortProbeRejectsOccupiedPortOnMatchingFamily()
        {
            var ipv4Port = AllocatePort(ipv6: false, dualStack: false);
            using (var ipv4Occupant = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                ipv4Occupant.Bind(new IPEndPoint(IPAddress.Loopback, ipv4Port));
                ipv4Occupant.Listen(1);
                Assert.That(TryProbePort(ipv4Port, ipv6: false, dualStack: false), Is.False);
            }

            if (!Socket.OSSupportsIPv6)
                return;

            var ipv6Port = AllocatePort(ipv6: true, dualStack: false);
            using var ipv6Occupant = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            ipv6Occupant.Bind(new IPEndPoint(IPAddress.IPv6Loopback, ipv6Port));
            ipv6Occupant.Listen(1);
            Assert.That(TryProbePort(ipv6Port, ipv6: true, dualStack: false), Is.False);
            Assert.That(TryProbePort(ipv6Port, ipv6: true, dualStack: true), Is.False);
        }

        [Test]
        public void AllocatedPortsStayBelowDynamicRangeAndAdvance()
        {
            var seen = new HashSet<int>();
            var count = Socket.OSSupportsIPv6 ? 8 : 4;
            for (var index = 0; index < count; index++)
            {
                var useDualStack = index >= 4;
                var port = AllocatePort(ipv6: useDualStack, dualStack: useDualStack);
                Assert.That(port, Is.InRange(PortRangeFirst, PortRangeFirst + PortRangeSize - 1));
                Assert.That(Resources.IsExcluded(port), Is.False);
                Assert.That(seen.Add(port), Is.True, "Sequential allocations should not immediately reuse a port.");
            }
        }

        private static (string Prefix, string ClientUrl) GetEndpoint(bool secure, bool ipv6, bool dualStack)
        {
            if (ipv6 && !Socket.OSSupportsIPv6)
                Assert.Ignore("IPv6 is unavailable on this host.");

            var port = AllocatePort(ipv6, dualStack);
            var scheme = secure ? "https" : "http";
            var prefixHost = dualStack ? "+" : ipv6 ? "[::1]" : "127.0.0.1";
            var clientHost = ipv6 && !dualStack ? "[::1]" : "127.0.0.1";
            return ($"{scheme}://{prefixHost}:{port}/", $"{scheme}://{clientHost}:{port}/");
        }

        internal static int AllocatePort(bool ipv6, bool dualStack, Func<int>? candidateSource = null)
        {
            for (var attempt = 0; attempt < 256; attempt++)
            {
                var port = candidateSource is null ? NextCandidatePort() : candidateSource();
                if (Resources.IsExcluded(port))
                    continue;

                if (TryProbePort(port, ipv6, dualStack))
                    return port;
            }

            throw new InvalidOperationException(
                $"No free non-ephemeral TCP port found for ipv6={ipv6}, dualStack={dualStack}."
            );
        }

        internal static bool TryProbePort(int port, bool ipv6, bool dualStack)
        {
            if (dualStack)
            {
                return TryBind(IPAddress.Any, port, dualMode: false)
                    && TryBind(IPAddress.Loopback, port, dualMode: false)
                    && TryBind(IPAddress.IPv6Loopback, port, dualMode: true)
                    && TryBind(IPAddress.IPv6Any, port, dualMode: true);
            }

            if (ipv6)
                return TryBind(IPAddress.IPv6Loopback, port, dualMode: Net.EndPointManager.UseIpv6);

            return TryBind(IPAddress.Loopback, port, dualMode: false);
        }

        private static int NextCandidatePort()
        {
            var offset = (Interlocked.Increment(ref _nextPortOffset) & int.MaxValue) % PortRangeSize;
            return PortRangeFirst + offset;
        }

        private static bool TryBind(IPAddress address, int port, bool dualMode)
        {
            try
            {
                using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                if (dualMode && address.AddressFamily == AddressFamily.InterNetworkV6)
                    socket.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, false);

                socket.Bind(new IPEndPoint(address, port));
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }
    }
}
