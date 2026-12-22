using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Actions;
using EmbedIO.Routing;
using EmbedIO.Testing;
using EmbedIO.WebApi;

internal static class JsonStreamingFuzz
{
    internal static Task Http1Async(StateMachineTrace trace, CancellationToken token) => Http1CoreAsync(trace, token, false);

    internal static async Task Http1CoreAsync(StateMachineTrace trace, CancellationToken token, bool fault)
    {
        var url = ConnectionIsolationFuzz.Prefix(false);
        var active = 0;
        var disposed = 0;
        var cleanupAggregates = new ConcurrentQueue<Exception>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var server = new WebServer(options => options.WithUrlPrefix(url).WithMode(HttpListenerMode.EmbedIO))
            .WithModule(new ActionModule("/", HttpVerbs.Any, async context =>
            {
                var path = context.Request.Url.AbsolutePath;
                if (path == "/health")
                {
                    await context.SendStringAsync("healthy", "text/plain", WebServer.Utf8NoBomEncoding).ConfigureAwait(false);
                    return;
                }

                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var kind = parts[0];
                var count = int.Parse(parts[1], CultureInfo.InvariantCulture);
                var flushEvery = int.Parse(parts[2], CultureInfo.InvariantCulture);
                var preferCompression = parts[3] == "1";
                var failAt = int.Parse(parts[4], CultureInfo.InvariantCulture);
                var maxItemBytes = kind == "limited" ? 1 : 1024 * 1024;
                var options = new JsonStreamOptions(maxItemBytes, flushEvery, preferCompression);
                var ndjson = kind == "lines";
                var source = ProduceRows(count, failAt, fault, context.CancellationToken);
                JsonStreamResult result = ndjson
                    ? JsonStream.Ndjson(source, StreamingFuzzJson.Default.StreamingWireRow, options)
                    : JsonStream.Array(source, StreamingFuzzJson.Default.StreamingWireRow, options);

                try
                {
                    await result.WriteAsync(context).ConfigureAwait(false);
                }

                catch (Exception error)
                {
                    if (error is AggregateException) cleanupAggregates.Enqueue(error);
                    throw;
                }
            }));
        var running = server.RunAsync(stop.Token);
        var clients = Enumerable.Range(0, 3).Select(_ => CreateHttp1Client()).ToArray();
        var codings = new[] { "identity", "gzip", "br", "deflate" };
        var expectedDisposals = 0;

        try
        {
            // Mandatory overlap ensures even a shrunk empty trace verifies real HTTP/1.1 streaming.
            await Task.WhenAll(Enumerable.Range(0, 3).Select(actor => ExecuteAsync(actor, actor % 4, actor + 2, actor)));

            foreach (var step in trace.Steps)
            {
                token.ThrowIfCancellationRequested();
                await Task.WhenAll(Enumerable.Range(0, 3).Select(actor =>
                {
                    var mode = (int)((uint)(step.Command + actor) % 7);
                    var count = (int)((uint)(step.Value + actor) % 10);
                    var codingIndex = (int)((uint)(step.Value + actor) % (uint)codings.Length);
                    return ExecuteAsync(actor, mode, count, codingIndex);
                }));
            }

            // Final healthy follow-up across all three reused connections.
            await Task.WhenAll(Enumerable.Range(0, 3).Select(async actor =>
            {
                using var response = await clients[actor].GetAsync(url + "health", token).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK || body != "healthy")
                    throw new StateMachineFailure("json-stream.followup-health", $"actor={actor}, status={response.StatusCode}");
            }));

            if (cleanupAggregates.TryDequeue(out var aggregate))
                throw new StateMachineFailure("json-stream.cleanup-aggregate", aggregate.Message);

            if (Volatile.Read(ref active) != 0 || Volatile.Read(ref disposed) != expectedDisposals)
                throw new StateMachineFailure("json-stream.lifetime", $"active={Volatile.Read(ref active)}, disposed={Volatile.Read(ref disposed)}, expected={expectedDisposals}");

            trace.Cover("json-stream.http1-complete");
        }

        finally
        {
            foreach (var client in clients) client.Dispose();
            stop.Cancel();
            try { await running.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async IAsyncEnumerable<StreamingWireRow> ProduceRows(
            int count,
            int failAt,
            bool injectFault,
            [EnumeratorCancellation] CancellationToken itemToken = default
        )
        {
            Interlocked.Increment(ref active);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    itemToken.ThrowIfCancellationRequested();
                    await Task.Yield();
                    if (failAt >= 0 && i == failAt)
                        throw new InvalidOperationException("Injected mid-stream DB producer fault.");

                    var amount = 100.0000m + i * 0.2500m;
                    if (injectFault && i == 0) amount += 0.0001m;

                    yield return new StreamingWireRow
                    {
                        Id = long.MaxValue - i,
                        Amount = amount,
                        CreatedUtc = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i),
                        Text = "row\n\"\u00e9\ud83d\ude00-" + i.ToString(CultureInfo.InvariantCulture),
                        Blob = [(byte)(i & 255), (byte)((i * 31) & 255), 0, 255]
                    };
                }
            }

            finally
            {
                Interlocked.Decrement(ref active);
                Interlocked.Increment(ref disposed);
            }
        }

        async Task ExecuteAsync(int actor, int mode, int count, int codingIndex)
        {
            var head = mode == 6;
            var failMidStream = mode == 5 && count >= 2;
            var limited = mode == 4;
            var ndjson = mode is 1 or 3;
            var coding = codings[codingIndex];
            var preferCompression = coding != "identity";
            var flushEvery = failMidStream ? 1 : count % 3 + 1;
            var failAt = failMidStream ? 1 : -1;
            var kind = limited ? "limited" : ndjson ? "lines" : "array";

            if (!head) Interlocked.Increment(ref expectedDisposals);
            trace.Cover($"json-stream.http1.mode-{mode}.{coding}");

            using var request = new HttpRequestMessage(
                head ? HttpMethod.Head : HttpMethod.Get,
                $"{url}{kind}/{count}/{flushEvery}/{(preferCompression ? "1" : "0")}/{failAt}"
            )
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            request.Headers.AcceptEncoding.ParseAdd(coding);

            if (failMidStream)
            {
                var failed = false;
                try
                {
                    using var aborted = await clients[actor].SendAsync(request, token).ConfigureAwait(false);
                    _ = await aborted.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is HttpRequestException or IOException)
                {
                    failed = true;
                }

                if (!failed)
                    throw new StateMachineFailure("json-stream.midstream-abort", $"Mid-stream failure looked complete for coding={coding}, ndjson={ndjson}.");

                return;
            }

            using var response = await clients[actor].SendAsync(request, token).ConfigureAwait(false);

            if (limited && count > 0)
            {
                if (response.StatusCode != HttpStatusCode.InternalServerError)
                    throw new StateMachineFailure("json-stream.first-record-limit", $"status={response.StatusCode}");
                return;
            }

            if (response.StatusCode != HttpStatusCode.OK)
                throw new StateMachineFailure("json-stream.status", $"status={response.StatusCode}, kind={kind}, coding={coding}");

            var wire = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (head)
            {
                if (wire.Length != 0) throw new StateMachineFailure("json-stream.head-body", $"len={wire.Length}");
                return;
            }

            var encodings = response.Content.Headers.ContentEncoding.ToArray();
            var actualCoding = encodings.Length == 0 ? "identity" : encodings[0];
            if (actualCoding != coding)
                throw new StateMachineFailure("json-stream.coding", $"expected={coding}, actual={actualCoding}");

            var decodedBytes = Decode(wire, actualCoding);
            var text = WebServer.Utf8NoBomEncoding.GetString(decodedBytes);

            if (!ndjson)
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.GetArrayLength() != count)
                    throw new StateMachineFailure("json-stream.array-count", $"expected={count}, actual={document.RootElement.GetArrayLength()}");
                for (var i = 0; i < count; i++) VerifyWireRow(document.RootElement[i], i);
            }

            else
            {
                var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length != count || (count > 0 && !text.EndsWith('\n', StringComparison.Ordinal)))
                    throw new StateMachineFailure("json-stream.ndjson-framing", $"expected={count}, actual={lines.Length}");
                for (var i = 0; i < count; i++)
                {
                    using var item = JsonDocument.Parse(lines[i]);
                    VerifyWireRow(item.RootElement, i);
                }
            }
        }

        static void VerifyWireRow(JsonElement element, int i)
        {
            var expectedId = long.MaxValue - i;
            var expectedAmount = 100.0000m + i * 0.2500m;
            var expectedTime = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i);
            var expectedText = "row\n\"\u00e9\ud83d\ude00-" + i.ToString(CultureInfo.InvariantCulture);
            byte[] expectedBlob = [(byte)(i & 255), (byte)((i * 31) & 255), 0, 255];

            if (
                element.GetProperty("Id").GetInt64() != expectedId
                || !decimal.GetBits(element.GetProperty("Amount").GetDecimal()).SequenceEqual(decimal.GetBits(expectedAmount))
                || element.GetProperty("CreatedUtc").GetDateTime() != expectedTime
                || element.GetProperty("Text").GetString() != expectedText
                || !element.GetProperty("Blob").GetBytesFromBase64().SequenceEqual(expectedBlob)
            )
            {
                throw new StateMachineFailure("json-stream.record-value", $"row={i}");
            }
        }

        static byte[] Decode(byte[] wire, string coding)
        {
            if (coding == "identity") return wire;
            using var input = new MemoryStream(wire);
            using Stream decoder = coding switch
            {
                "gzip" => new GZipStream(input, CompressionMode.Decompress),
                "br" => new BrotliStream(input, CompressionMode.Decompress),
                _ => new DeflateStream(input, CompressionMode.Decompress)
            };
            using var output = new MemoryStream();
            decoder.CopyTo(output);
            return output.ToArray();
        }

        static HttpClient CreateHttp1Client() =>
            new(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 })
            {
                DefaultRequestVersion = HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Timeout = Timeout.InfiniteTimeSpan
            };
    }

    internal static async Task RunAsync(StateMachineTrace trace, CancellationToken token)
    {
        var controllers = new[] { new StreamingFuzzController(), new StreamingFuzzController() };
        using var reflection = new TestWebServer();
        using var generated = new TestWebServer();
        reflection.WithModule(new WebApiModule("/").WithController(() => controllers[0]));
        generated.WithModule(new WebApiModule("/").WithController(StreamingFuzzBindings.StreamingFuzzController, () => controllers[1]));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var runs = new[] { reflection.RunAsync(stop.Token), generated.RunAsync(stop.Token) };
        var expectedDisposals = 0;
        try
        {
            foreach (var step in trace.Steps)
                await Task.WhenAll(Enumerable.Range(0, 3).Select(actor => Check((int)((uint)step.Command % 6), (int)((uint)(step.Value + actor) % 16))));
            foreach (var controller in controllers)
                if (controller.Active != 0 || controller.Disposed != expectedDisposals)
                    throw new InvalidOperationException("Streaming lifetime ledger mismatch.");
        }
        finally { stop.Cancel(); await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(5)); }

        async Task Check(int mode, int count)
        {
            var head = mode == 5;
            if (!head) Interlocked.Increment(ref expectedDisposals);
            var ndjson = mode is 1 or 3;
            var path = (mode == 4 ? "limited" : ndjson ? "lines" : "array") + "/" + count;
            trace.Cover("stream-mode-" + mode);
            trace.Cover(count == 0 ? "empty" : "records");
            await Task.WhenAll(Send(reflection), Send(generated));
            async Task Send(TestWebServer server)
            {
                using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, "/" + path);
                using var response = await server.Client.SendAsync(request, token);
                var text = await response.Content.ReadAsStringAsync(token);
                if (mode == 4 && count > 0)
                {
                    if (response.StatusCode != HttpStatusCode.InternalServerError) throw new InvalidOperationException("First-record budget oracle mismatch.");
                    return;
                }
                if (response.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException($"Streaming status mismatch: path={path}, generated={ReferenceEquals(server, generated)}, status={response.StatusCode}, body={text}");
                if (head) { if (text.Length != 0) throw new InvalidOperationException("HEAD body oracle mismatch."); return; }
                if (!ndjson)
                {
                    using var document = JsonDocument.Parse(text);
                    if (document.RootElement.GetArrayLength() != count) throw new InvalidOperationException("Array record count mismatch.");
                    for (var i = 0; i < count; i++) CheckItem(document.RootElement[i], i);
                }
                else
                {
                    var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length != count || count > 0 && !text.EndsWith('\n', StringComparison.Ordinal)) throw new InvalidOperationException("NDJSON framing mismatch.");
                    for (var i = 0; i < count; i++) { using var item = JsonDocument.Parse(lines[i]); CheckItem(item.RootElement, i); }
                }
                static void CheckItem(JsonElement item, int i)
                {
                    if (item.GetProperty("Index").GetInt32() != i || item.GetProperty("Text").GetString() != "item\n\"\u00e9\ud83d\ude00" + i)
                        throw new InvalidOperationException("Independent record-value oracle mismatch.");
                }
            }
        }
    }
}

[GeneratedControllerBinding(typeof(StreamingFuzzController))]
internal static partial class StreamingFuzzBindings { }

internal sealed class StreamingFuzzController : WebApiController
{
    internal int Active;
    internal int Disposed;
    [Route(HttpVerbs.Get, "/array/{count}")]
    [Route(HttpVerbs.Head, "/array/{count}")]
    public JsonArrayStream<StreamingFuzzItem> Array(int count) => JsonStream.Array(Items(count), StreamingFuzzJson.Default.StreamingFuzzItem, new JsonStreamOptions(flushEvery: count % 4 + 1));
    [Route(HttpVerbs.Get, "/lines/{count}")]
    public Task<NdjsonStream<StreamingFuzzItem>> Lines(int count) => Task.FromResult(JsonStream.Ndjson(Items(count), StreamingFuzzJson.Default.StreamingFuzzItem));
    [Route(HttpVerbs.Get, "/limited/{count}")]
    public JsonArrayStream<StreamingFuzzItem> Limited(int count) => JsonStream.Array(Items(count), StreamingFuzzJson.Default.StreamingFuzzItem, new JsonStreamOptions(maxItemBytes: 1));
    private async IAsyncEnumerable<StreamingFuzzItem> Items(int count, [EnumeratorCancellation] CancellationToken token = default)
    {
        Interlocked.Increment(ref Active);
        try { for (var i = 0; i < count; i++) { token.ThrowIfCancellationRequested(); await Task.Yield(); yield return new StreamingFuzzItem { Index = i, Text = "item\n\"\u00e9\ud83d\ude00" + i }; } }
        finally { Interlocked.Decrement(ref Active); Interlocked.Increment(ref Disposed); }
    }
}
internal sealed class StreamingFuzzItem { public int Index { get; set; } public string Text { get; set; } = string.Empty; }
internal sealed class StreamingWireRow
{
    public long Id { get; set; }
    public decimal Amount { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string Text { get; set; } = string.Empty;
    public byte[] Blob { get; set; } = Array.Empty<byte>();
}
[JsonSerializable(typeof(StreamingFuzzItem))]
[JsonSerializable(typeof(StreamingWireRow))]
internal sealed partial class StreamingFuzzJson : JsonSerializerContext { }
