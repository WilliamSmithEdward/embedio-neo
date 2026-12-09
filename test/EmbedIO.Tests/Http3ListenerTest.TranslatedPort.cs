using System;
using System.Collections.Generic;
using System.Net.Quic;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace EmbedIO.Tests
{
    // Behind port translation a request's authority names the public port rather than the
    // socket's. As the TCP listener's routes do, a wildcard prefix accepts it on its socket's
    // port, while a named prefix keeps matching host and port exactly.
    public partial class Http3ListenerTest
    {
        [TestCase("*", false, "200")]
        [TestCase("+", false, "200")]
        [TestCase("*", true, "200")]
        [TestCase("localhost", false, "404")]
        [TestCase("localhost", true, "404")]
        public async Task TranslatedAuthorityPortsMatchOnlyWildcardPrefixes(string host, bool defaultPort, string status)
        {
            if (!QuicConnection.IsSupported) { Assert.Ignore("QUIC unavailable."); return; }

            await TranslatedAuthorityPort(host, defaultPort, status);
        }

        [SupportedOSPlatform("windows")]
        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        private static async Task TranslatedAuthorityPort(string host, bool defaultPort, string status)
        {
            using var certificate = Certificate();
            var uri = new Uri(Prefix());
            var prefix = $"https://{host}:{uri.Port}/";
            var translated = defaultPort
                ? "localhost"
                : $"localhost:{(uri.Port == 65535 ? uri.Port - 1 : uri.Port + 1)}";
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var server = new WebServer(options => options
                    .WithUrlPrefix(prefix)
                    .WithMode(HttpListenerMode.EmbedIOHttp3)
                    .WithCertificate(certificate))
                .WithAction(
                    "/",
                    HttpVerbs.Any,
                    context => context.SendStringAsync("healthy", "text/plain", WebServer.Utf8NoBomEncoding)
                );
            var running = server.RunAsync(stop.Token);
            var peers = new List<QuicStream>();

            try
            {
                await using var connection = await ConnectRawAsync(uri, certificate, stop.Token);
                await using var control = await SendClientSettingsAsync(connection, [], stop.Token);
                _ = await ReadServerSettingsAsync(connection, peers, stop.Token);
                await using var request = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, stop.Token);
                await SendFieldSection(
                    request,
                    [(":method", "GET"), (":scheme", "https"), (":authority", translated), (":path", "/healthy")],
                    true,
                    stop.Token
                );
                Assert.That((await ReadResponseFields(request, stop.Token))[":status"], Is.EqualTo(status));
            }

            finally
            {
                await StopAsync(stop, running, peers);
            }
        }
    }
}
