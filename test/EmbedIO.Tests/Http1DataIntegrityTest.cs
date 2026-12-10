using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO.Actions;
using EmbedIO.Tests.TestObjects;
using NUnit.Framework;

namespace EmbedIO.Tests
{
    public sealed class Http1DataIntegrityTest
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        [TestCase("gzip", false, "producer")]
        [TestCase("gzip", true, "producer")]
        [TestCase("br", false, "producer")]
        [TestCase("br", true, "producer")]
        [TestCase("deflate", false, "producer")]
        [TestCase("deflate", true, "producer")]
        [TestCase("gzip", false, "cleanup")]
        [TestCase("br", true, "cleanup")]
        [TestCase("deflate", false, "size")]
        [TestCase("br", true, "size")]
        public async Task CompressedJsonStreamMidStreamFailureAbortsWithoutTerminatorOrCleanupException(
            string coding,
            bool ndjson,
            string failureKind
        )
        {
            var disposed = 0;
            var observedError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var expectedProducerFailure = new InvalidOperationException("producer failed");
            var expectedCleanupFailure = new InvalidOperationException("cleanup failed");

            async IAsyncEnumerable<string> Produce()
            {
                try
                {
                    yield return "first-record-payload-" + new string('a', 128);
                    await Task.Yield();

                    if (failureKind == "size")
                    {
                        yield return new string('x', 512);
                        yield break;
                    }

                    if (failureKind == "producer") throw expectedProducerFailure;
                }

                finally
                {
                    Interlocked.Increment(ref disposed);

                    if (failureKind == "cleanup") throw expectedCleanupFailure;
                }
            }

            await using var host = await WireHost.StartAsync(async context =>
            {
                var options = new JsonStreamOptions(
                    maxItemBytes: failureKind == "size" ? 256 : 1024 * 1024,
                    flushEvery: 1,
                    preferCompression: true
                );
                JsonStreamResult result = ndjson
                    ? JsonStream.Ndjson(Produce(), Http1IntegrityJsonContext.Default.String, options)
                    : JsonStream.Array(Produce(), Http1IntegrityJsonContext.Default.String, options);

                try
                {
                    await result.WriteAsync(context);
                }

                catch (Exception error)
                {
                    observedError.TrySetResult(error);
                    throw;
                }
            });

            var wire = await host.ReadRawAsync("GET / HTTP/1.1", "Accept-Encoding: " + coding);
            var failure = await observedError.Task.WaitAsync(Deadline);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(wire.StatusLine, Does.StartWith("HTTP/1.1 200"));
                Assert.That(wire.Headers, Does.Contain("Content-Encoding: " + coding).IgnoreCase);
                Assert.That(wire.Headers, Does.Contain("Transfer-Encoding: chunked").IgnoreCase);
                Assert.That(wire.RawBody.Length, Is.GreaterThan(0), "Initial compressed output should have been committed.");
                Assert.That(EndsWithChunkTerminator(wire.RawBody), Is.False, "An aborted compressed stream must never emit a final 0 chunk.");
                Assert.That(CanDecodeCompleteCompressedJson(wire.RawBody, coding, ndjson, expectedRecords: 2), Is.False);
                Assert.That(Volatile.Read(ref disposed), Is.EqualTo(1));
                Assert.That(failure, Is.Not.InstanceOf<AggregateException>(), "Abandoning the compressor must not wrap the error in a stream-disposal AggregateException.");

                if (failureKind == "producer") Assert.That(failure, Is.SameAs(expectedProducerFailure));
                else if (failureKind == "cleanup") Assert.That(failure, Is.SameAs(expectedCleanupFailure));
                else Assert.That(failure, Is.InstanceOf<InvalidOperationException>());
            }

            Assert.That(await host.ProbeAsync(), Is.EqualTo("healthy"));
        }

        [TestCase("gzip", false)]
        [TestCase("br", true)]
        [TestCase("deflate", false)]
        public async Task CompressedJsonStreamUnflushedFailureAbortsCleanlyWithoutCleanupException(
            string coding,
            bool ndjson
        )
        {
            var disposed = 0;
            var observedError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var expectedFailure = new InvalidOperationException("producer failed before flush");

            async IAsyncEnumerable<string> Produce()
            {
                try
                {
                    yield return "small";
                    await Task.Yield();
                    throw expectedFailure;
                }

                finally
                {
                    Interlocked.Increment(ref disposed);
                }
            }

            await using var host = await WireHost.StartAsync(async context =>
            {
                var options = new JsonStreamOptions(flushEvery: 4, preferCompression: true);
                JsonStreamResult result = ndjson
                    ? JsonStream.Ndjson(Produce(), Http1IntegrityJsonContext.Default.String, options)
                    : JsonStream.Array(Produce(), Http1IntegrityJsonContext.Default.String, options);

                try
                {
                    await result.WriteAsync(context);
                }

                catch (Exception error)
                {
                    observedError.TrySetResult(error);
                    throw;
                }
            });

            var rawBytes = await host.ReadRawBytesAsync("GET / HTTP/1.1", "Accept-Encoding: " + coding);
            var failure = await observedError.Task.WaitAsync(Deadline);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure, Is.SameAs(expectedFailure));
                Assert.That(Volatile.Read(ref disposed), Is.EqualTo(1));
                Assert.That(EndsWithChunkTerminator(rawBytes), Is.False, "An aborted unflushed compressed stream must never emit a final 0 chunk.");
            }

            Assert.That(await host.ProbeAsync(), Is.EqualTo("healthy"));
        }

        [TestCase("gzip")]
        [TestCase("br")]
        [TestCase("deflate")]
        public async Task CompressedRawStreamMidStreamFailureDoesNotTerminateBody(string coding)
        {
            var payload = Encoding.UTF8.GetBytes("partial-compressed-payload-" + new string('z', 256));
            await using var host = await WireHost.StartAsync(async context =>
            {
                context.Response.ContentType = "text/plain";
                var stream = context.OpenResponseStream(buffered: false, preferCompression: true);
                await stream.WriteAsync(payload, 0, payload.Length);
                await stream.FlushAsync();
                throw new InvalidOperationException("after compressed commitment");
            });

            var wire = await host.ReadRawAsync("GET / HTTP/1.1", "Accept-Encoding: " + coding);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(wire.StatusLine, Does.StartWith("HTTP/1.1 200"));
                Assert.That(wire.Headers, Does.Contain("Content-Encoding: " + coding).IgnoreCase);
                Assert.That(wire.Headers, Does.Contain("Transfer-Encoding: chunked").IgnoreCase);
                Assert.That(wire.RawBody.Length, Is.GreaterThan(0));
                Assert.That(EndsWithChunkTerminator(wire.RawBody), Is.False);
            }

            Assert.That(await host.ProbeAsync(), Is.EqualTo("healthy"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task NonSeekableStreamResultMidReadOrCleanupFailureAbortsChunkedWire(bool failOnDispose)
        {
            var chunk = Encoding.ASCII.GetBytes("blob-prefix-0123456789-abcdef");
            var sourceDisposals = 0;
            using var requestCompleted = new SemaphoreSlim(0);

            await using var host = await WireHost.StartAsync(async context =>
            {
                var source = new FaultingNonSeekableStream(
                    chunk,
                    failOnDispose,
                    () => Interlocked.Increment(ref sourceDisposals)
                );

                try
                {
                    await HttpResults.Stream(source, "application/octet-stream").ExecuteAsync(context);
                }

                finally
                {
                    requestCompleted.Release();
                }
            });

            var wire = await host.ReadRawAsync("GET / HTTP/1.1");
            Assert.That(
                await requestCompleted.WaitAsync(Deadline),
                Is.True,
                "Timed out waiting for server-side stream result cleanup."
            );

            using (Assert.EnterMultipleScope())
            {
                Assert.That(wire.StatusLine, Does.StartWith("HTTP/1.1 200"));
                Assert.That(wire.Headers, Does.Contain("Transfer-Encoding: chunked").IgnoreCase);
                Assert.That(Encoding.ASCII.GetString(wire.RawBody), Does.Contain("blob-prefix-0123456789-abcdef"));
                Assert.That(EndsWithChunkTerminator(wire.RawBody), Is.False, "A failed non-seekable stream result must never emit a clean 0 chunk.");
                Assert.That(Volatile.Read(ref sourceDisposals), Is.EqualTo(1));
            }

            using var client = WireHost.CreateClient();
            Assert.That(
                async () =>
                {
                    using var response = await client.GetAsync(host.Url);
                    _ = await response.Content.ReadAsByteArrayAsync();
                },
                Throws.InstanceOf<HttpRequestException>().Or.InstanceOf<IOException>()
            );

            Assert.That(
                await requestCompleted.WaitAsync(Deadline),
                Is.True,
                "Timed out waiting for server-side stream result cleanup."
            );
            Assert.That(Volatile.Read(ref sourceDisposals), Is.EqualTo(2));
            Assert.That(await host.ProbeAsync(), Is.EqualTo("healthy"));
        }

        [TestCase(null)]
        [TestCase("bytes=0-127")]
        [TestCase("bytes=0-31,64-127")]
        public async Task SendRepresentationTruncatedSourceClosesShortOfDeclaredLengthOnWire(string? rangeHeader)
        {
            var sourceDisposals = 0;
            using var requestCompleted = new SemaphoreSlim(0);
            var backing = new byte[80];
            for (var i = 0; i < backing.Length; i++) backing[i] = (byte)('A' + (i % 26));

            await using var host = await WireHost.StartAsync(async context =>
            {
                var source = new TruncatedSeekableStream(
                    backing,
                    declaredLength: 256,
                    () => Interlocked.Increment(ref sourceDisposals)
                );

                try
                {
                    await context.SendRepresentationAsync(source, "application/octet-stream", "\"v1\"");
                }

                finally
                {
                    requestCompleted.Release();
                }
            });

            var wire = rangeHeader == null
                ? await host.ReadRawAsync("GET / HTTP/1.1")
                : await host.ReadRawAsync("GET / HTTP/1.1", "Range: " + rangeHeader);
            var declaredLength = ParseContentLength(wire.Headers);
            Assert.That(
                await requestCompleted.WaitAsync(Deadline),
                Is.True,
                "Timed out waiting for server-side representation cleanup."
            );

            using (Assert.EnterMultipleScope())
            {
                Assert.That(wire.StatusLine, Does.StartWith(rangeHeader == null ? "HTTP/1.1 200" : "HTTP/1.1 206"));
                Assert.That(declaredLength, Is.GreaterThan(wire.RawBody.Length), "Declared Content-Length must remain unsatisfied so HTTP/1.1 clients detect truncation.");
                Assert.That(Volatile.Read(ref sourceDisposals), Is.EqualTo(1));
            }

            using var client = WireHost.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, host.Url);
            if (rangeHeader != null) request.Headers.TryAddWithoutValidation("Range", rangeHeader);
            Assert.That(
                async () =>
                {
                    using var response = await client.SendAsync(request);
                    _ = await response.Content.ReadAsByteArrayAsync();
                },
                Throws.InstanceOf<HttpRequestException>().Or.InstanceOf<IOException>()
            );

            Assert.That(
                await requestCompleted.WaitAsync(Deadline),
                Is.True,
                "Timed out waiting for server-side representation cleanup."
            );
            Assert.That(Volatile.Read(ref sourceDisposals), Is.EqualTo(2));
            Assert.That(await host.ProbeAsync(), Is.EqualTo("healthy"));
        }

        [TestCase("identity")]
        [TestCase("gzip")]
        [TestCase("br")]
        [TestCase("text")]
        public async Task UnbufferedStreamDisposedWhileUnwindingTerminatesPartialBody(string mode)
        {
            const string partial = "partial-unwound-row";
            await using var host = await WireHost.StartAsync(async context =>
            {
                context.Response.ContentType = "text/plain";

                if (mode == "text")
                {
                    await using var writer = context.OpenResponseText(
                        WebServer.Utf8NoBomEncoding,
                        buffered: false,
                        preferCompression: false
                    );
                    await writer.WriteAsync(partial);
                    await writer.FlushAsync();
                    throw new InvalidOperationException("after text write");
                }

                await using var stream = context.OpenResponseStream(
                    buffered: false,
                    preferCompression: mode != "identity"
                );
                var bytes = Encoding.UTF8.GetBytes(partial);
                await stream.WriteAsync(bytes, 0, bytes.Length);
                await stream.FlushAsync();
                throw new InvalidOperationException("after stream write");
            });

            var wire = mode is "gzip" or "br"
                ? await host.ReadRawAsync("GET / HTTP/1.1", "Accept-Encoding: " + mode)
                : await host.ReadRawAsync("GET / HTTP/1.1");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(wire.StatusLine, Does.StartWith("HTTP/1.1 200"));
                Assert.That(wire.Headers, Does.Contain("Transfer-Encoding: chunked").IgnoreCase);
                Assert.That(
                    EndsWithChunkTerminator(wire.RawBody),
                    Is.True,
                    "Disposing an unbuffered OpenResponseStream/OpenResponseText while unwinding finishes the body before ExceptionHandler runs."
                );
            }

            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli
            };
            using var client = new HttpClient(handler) { Timeout = Deadline };
            using var request = new HttpRequestMessage(HttpMethod.Get, host.Url);
            if (mode is "gzip" or "br") request.Headers.AcceptEncoding.ParseAdd(mode);
            using var response = await client.SendAsync(request);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(partial));
            }
        }

        [TestCase(false, "identity")]
        [TestCase(true, "identity")]
        [TestCase(false, "gzip")]
        [TestCase(true, "gzip")]
        [TestCase(false, "br")]
        [TestCase(true, "br")]
        [TestCase(false, "deflate")]
        [TestCase(true, "deflate")]
        public async Task JsonStreamPreservesDatabaseRowTypesAndBitExactValuesOverHttp1(bool ndjson, string coding)
        {
            var expected = CreateRepresentativeRows();

            async IAsyncEnumerable<DatabaseRelayRow> Produce([EnumeratorCancellation] CancellationToken token = default)
            {
                foreach (var row in expected)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Yield();
                    yield return row;
                }
            }

            await using var host = await WireHost.StartAsync(async context =>
            {
                var options = new JsonStreamOptions(flushEvery: 2, preferCompression: coding != "identity");
                JsonStreamResult result = ndjson
                    ? JsonStream.Ndjson(Produce(context.CancellationToken), Http1IntegrityJsonContext.Default.DatabaseRelayRow, options)
                    : JsonStream.Array(Produce(context.CancellationToken), Http1IntegrityJsonContext.Default.DatabaseRelayRow, options);
                await result.WriteAsync(context);
            });

            using var handler = new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 };
            using var client = new HttpClient(handler) { Timeout = Deadline };

            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, host.Url)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact
                };
                request.Headers.AcceptEncoding.ParseAdd(coding);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(
                    response.Content.Headers.ContentEncoding,
                    Is.EqualTo(coding == "identity" ? Array.Empty<string>() : new[] { coding })
                );

                await using var wireStream = await response.Content.ReadAsStreamAsync();
                await using var decoded = WrapDecompressor(wireStream, coding);
                var received = new List<DatabaseRelayRow>();

                if (!ndjson)
                {
                    await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable(
                        decoded,
                        Http1IntegrityJsonContext.Default.DatabaseRelayRow
                    ))
                    {
                        Assert.That(item, Is.Not.Null);
                        if (item != null) received.Add(item);
                    }
                }

                else
                {
                    using var reader = new StreamReader(decoded, WebServer.Utf8NoBomEncoding, detectEncodingFromByteOrderMarks: false);

                    while (await reader.ReadLineAsync() is { } line)
                    {
                        var item = JsonSerializer.Deserialize(line, Http1IntegrityJsonContext.Default.DatabaseRelayRow);
                        Assert.That(item, Is.Not.Null);
                        if (item != null) received.Add(item);
                    }
                }

                AssertRowsBitExact(expected, received);
            }
        }

        internal static DatabaseRelayRow[] CreateRepresentativeRows()
        {
            var fullByteRange = new byte[256];
            for (var i = 0; i < fullByteRange.Length; i++) fullByteRange[i] = (byte)i;
            var largeBlob = new byte[8192];
            new Random(20261209).NextBytes(largeBlob);

            return
            [
                new DatabaseRelayRow
                {
                    Id = long.MaxValue,
                    CorrelationId = new Guid("11223344-5566-7788-99aa-bbccddeeff00"),
                    Name = "caf\u00e9 \u6f22\u5b57 <>& \"\\\r\n\t \ud83d\ude00",
                    Amount = 123.4500m,
                    CreatedUtc = new DateTime(2026, 12, 9, 18, 34, 56, DateTimeKind.Utc).AddTicks(1234567),
                    UpdatedOffset = new DateTimeOffset(2026, 12, 9, 23, 59, 59, TimeSpan.FromMinutes(330)).AddTicks(7654321),
                    Blob = fullByteRange,
                    Note = "first"
                },
                new DatabaseRelayRow
                {
                    Id = long.MinValue,
                    CorrelationId = Guid.Empty,
                    Name = null,
                    Amount = decimal.MaxValue,
                    CreatedUtc = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    UpdatedOffset = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.FromHours(-8)),
                    Blob = null,
                    Note = null
                },
                new DatabaseRelayRow
                {
                    Id = 0,
                    CorrelationId = new Guid("ffffffff-eeee-dddd-cccc-bbbbbbbbbbbb"),
                    Name = string.Empty,
                    Amount = decimal.MinValue,
                    CreatedUtc = new DateTime(2026, 2, 28, 12, 0, 0, DateTimeKind.Utc),
                    UpdatedOffset = new DateTimeOffset(2026, 2, 28, 12, 0, 0, TimeSpan.Zero),
                    Blob = Array.Empty<byte>(),
                    Note = "empty-blob"
                },
                new DatabaseRelayRow
                {
                    Id = 42,
                    CorrelationId = new Guid("01234567-89ab-cdef-0123-456789abcdef"),
                    Name = "line1\nline2\u0001\u001f",
                    Amount = -0.000100m,
                    CreatedUtc = new DateTime(2026, 6, 15, 8, 15, 30, DateTimeKind.Utc),
                    UpdatedOffset = new DateTimeOffset(2026, 6, 15, 10, 15, 30, TimeSpan.FromHours(2)),
                    Blob = largeBlob,
                    Note = "binary-8k"
                }
            ];
        }

        internal static void AssertRowsBitExact(IReadOnlyList<DatabaseRelayRow> expected, IReadOnlyList<DatabaseRelayRow> actual)
        {
            Assert.That(actual.Count, Is.EqualTo(expected.Count));

            for (var i = 0; i < expected.Count; i++)
            {
                var left = expected[i];
                var right = actual[i];

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(right.Id, Is.EqualTo(left.Id), $"Row {i} Id");
                    Assert.That(right.CorrelationId, Is.EqualTo(left.CorrelationId), $"Row {i} CorrelationId");
                    Assert.That(right.Name, Is.EqualTo(left.Name), $"Row {i} Name");
                    Assert.That(right.Amount, Is.EqualTo(left.Amount), $"Row {i} Amount");
                    Assert.That(decimal.GetBits(right.Amount), Is.EqualTo(decimal.GetBits(left.Amount)), $"Row {i} decimal scale");
                    Assert.That(right.CreatedUtc, Is.EqualTo(left.CreatedUtc), $"Row {i} CreatedUtc");
                    Assert.That(right.CreatedUtc.Kind, Is.EqualTo(DateTimeKind.Utc), $"Row {i} CreatedUtc.Kind");
                    Assert.That(right.UpdatedOffset, Is.EqualTo(left.UpdatedOffset), $"Row {i} UpdatedOffset");
                    Assert.That(right.UpdatedOffset.Offset, Is.EqualTo(left.UpdatedOffset.Offset), $"Row {i} UpdatedOffset.Offset");
                    Assert.That(right.Blob, Is.EqualTo(left.Blob), $"Row {i} Blob");
                    Assert.That(right.Note, Is.EqualTo(left.Note), $"Row {i} Note");
                }
            }
        }

        private static Stream WrapDecompressor(Stream wireStream, string coding) => coding switch
        {
            "gzip" => new GZipStream(wireStream, CompressionMode.Decompress, leaveOpen: true),
            "br" => new BrotliStream(wireStream, CompressionMode.Decompress, leaveOpen: true),
            "deflate" => new DeflateStream(wireStream, CompressionMode.Decompress, leaveOpen: true),
            _ => wireStream
        };

        private static bool EndsWithChunkTerminator(byte[] rawBody) =>
            rawBody.Length >= 5
                && rawBody[^5] == (byte)'0'
                && rawBody[^4] == 13
                && rawBody[^3] == 10
                && rawBody[^2] == 13
                && rawBody[^1] == 10;

        private static bool CanDecodeCompleteCompressedJson(byte[] rawChunkedBody, string coding, bool ndjson, int expectedRecords)
        {
            if (!TryExtractCompleteChunkedPayload(rawChunkedBody, out var compressed)) return false;

            try
            {
                using var input = new MemoryStream(compressed);
                using var decompressor = WrapDecompressor(input, coding);
                using var reader = new StreamReader(decompressor, WebServer.Utf8NoBomEncoding);
                var text = reader.ReadToEnd();

                if (!ndjson)
                {
                    using var doc = JsonDocument.Parse(text);
                    return doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() == expectedRecords;
                }

                var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length != expectedRecords) return false;
                foreach (var line in lines)
                {
                    using var _ = JsonDocument.Parse(line);
                }

                return true;
            }

            catch (Exception error) when (error is InvalidDataException or IOException or JsonException)
            {
                return false;
            }
        }

        private static bool TryExtractCompleteChunkedPayload(byte[] wire, out byte[] payload)
        {
            payload = Array.Empty<byte>();
            using var output = new MemoryStream();
            var position = 0;

            while (position < wire.Length)
            {
                var cr = Array.IndexOf(wire, (byte)13, position);
                if (cr < 0 || cr + 1 >= wire.Length || wire[cr + 1] != 10) return false;

                var sizeText = Encoding.ASCII.GetString(wire, position, cr - position);
                if (!int.TryParse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size) || size < 0)
                    return false;

                position = cr + 2;

                if (size == 0)
                {
                    if (position + 2 != wire.Length || wire[position] != 13 || wire[position + 1] != 10) return false;

                    payload = output.ToArray();
                    return true;
                }

                if (position + size + 2 > wire.Length) return false;

                output.Write(wire, position, size);
                position += size;
                if (wire[position] != 13 || wire[position + 1] != 10) return false;
                position += 2;
            }

            return false;
        }

        private static long ParseContentLength(string headers)
        {
            foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    return long.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
            }

            throw new AssertionException("Missing Content-Length header: " + headers);
        }

        private sealed class FaultingNonSeekableStream(byte[] chunk, bool failOnDispose, Action onDispose) : Stream
        {
            private int _reads;
            private int _disposed;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await Task.Yield();
                var read = Interlocked.Increment(ref _reads);

                if (read == 1)
                {
                    var copied = Math.Min(count, chunk.Length);
                    Buffer.BlockCopy(chunk, 0, buffer, offset, copied);
                    return copied;
                }

                if (!failOnDispose) throw new IOException("Database BLOB stream read failed mid-transfer.");

                return 0;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    onDispose();
                    if (failOnDispose) throw new InvalidOperationException("Database BLOB stream cleanup failed.");
                }

                base.Dispose(disposing);
            }
        }

        private sealed class TruncatedSeekableStream(byte[] backing, long declaredLength, Action onDispose) : MemoryStream(backing, writable: false)
        {
            private int _disposed;

            public override long Length => declaredLength;

            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0) onDispose();
                base.Dispose(disposing);
            }
        }

        private sealed record RawWireResponse(string StatusLine, string Headers, byte[] RawBody);

        private sealed class WireHost : IAsyncDisposable
        {
            private readonly WebServer _server;
            private readonly CancellationTokenSource _stop = new();
            private Task? _running;

            private WireHost(WebServer server, string url)
            {
                _server = server;
                Url = url;
            }

            internal string Url { get; }

            internal static Task<WireHost> StartAsync(Func<IHttpContext, Task> handler)
            {
                var url = Resources.GetServerAddress();
                var module = new ActionModule("/", HttpVerbs.Get, context => context.Request.Url.AbsolutePath == "/probe"
                    ? context.SendStringAsync("healthy", "text/plain", WebServer.Utf8NoBomEncoding)
                    : handler(context));
                var server = new WebServer(options => options.WithUrlPrefix(url).WithMode(HttpListenerMode.EmbedIO))
                    .WithModule(module);
                var host = new WireHost(server, url);
                host._running = server.RunAsync(host._stop.Token);
                return Task.FromResult(host);
            }

            internal static HttpClient CreateClient() =>
                new(new SocketsHttpHandler { UseProxy = false })
                {
                    DefaultRequestVersion = HttpVersion.Version11,
                    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
                    Timeout = Deadline
                };

            internal async Task<string> ProbeAsync()
            {
                using var client = CreateClient();
                return await client.GetStringAsync(Url + "probe");
            }

            internal async Task<byte[]> ReadRawBytesAsync(string requestLine, params string[] headers)
            {
                var address = new Uri(Url);
                using var socket = new TcpClient();
                await socket.ConnectAsync(address.Host, address.Port);
                var stream = socket.GetStream();
                var request = new StringBuilder(requestLine).Append("\r\nHost: ").Append(address.Authority).Append("\r\n");
                foreach (var header in headers) request.Append(header).Append("\r\n");
                request.Append("Connection: close\r\n\r\n");
                var requestBytes = Encoding.ASCII.GetBytes(request.ToString());
                await stream.WriteAsync(requestBytes, 0, requestBytes.Length);

                using var received = new MemoryStream();
                var buffer = new byte[16384];
                using var timeout = new CancellationTokenSource(Deadline);

                try
                {
                    while (true)
                    {
                        var count = await stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token);
                        if (count == 0) break;
                        received.Write(buffer, 0, count);
                    }
                }

                catch (IOException) { }

                return received.ToArray();
            }

            internal async Task<RawWireResponse> ReadRawAsync(string requestLine, params string[] headers)
            {
                var all = await ReadRawBytesAsync(requestLine, headers);
                var headEnd = FindHeaderEnd(all);
                Assert.That(headEnd, Is.GreaterThan(0), "Missing HTTP/1.1 response header block.");
                var head = Encoding.Latin1.GetString(all, 0, headEnd);
                var lineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);
                var statusLine = lineEnd < 0 ? head : head[..lineEnd];
                var headerText = lineEnd < 0 ? string.Empty : head[(lineEnd + 2)..];
                var body = all[(headEnd + 4)..];
                return new RawWireResponse(statusLine, headerText, body);
            }

            private static int FindHeaderEnd(byte[] bytes)
            {
                for (var i = 0; i <= bytes.Length - 4; i++)
                {
                    if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10)
                        return i;
                }

                return -1;
            }

            public async ValueTask DisposeAsync()
            {
                _stop.Cancel();
                if (_running != null) await _running.WaitAsync(Deadline);
                _server.Dispose();
                _stop.Dispose();
            }
        }
    }

    public sealed class DatabaseRelayRow
    {
        public long Id { get; set; }
        public Guid CorrelationId { get; set; }
        public string? Name { get; set; }
        public decimal Amount { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTimeOffset UpdatedOffset { get; set; }
        public byte[]? Blob { get; set; }
        public string? Note { get; set; }
    }

    // Metadata mode uses ByteArrayConverter so nullable byte[]? preserves null distinct from empty byte[0].
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(DatabaseRelayRow))]
    [JsonSerializable(typeof(DatabaseRelayRow[]))]
    [JsonSerializable(typeof(List<DatabaseRelayRow>))]
    internal sealed partial class Http1IntegrityJsonContext : JsonSerializerContext { }
}
