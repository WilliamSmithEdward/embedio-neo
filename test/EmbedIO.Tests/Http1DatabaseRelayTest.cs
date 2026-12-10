using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO.Actions;
using EmbedIO.Caching;
using EmbedIO.Idempotency;
using EmbedIO.Tests.TestObjects;
using NUnit.Framework;

namespace EmbedIO.Tests
{
    public sealed class Http1DatabaseRelayTest
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        [TestCase(false)]
        [TestCase(true)]
        public async Task SnapshotIsolatedDbRelayPreservesConsistentRowsAndTrailerContentDigestOverKeepAlive(bool ndjson)
        {
            var db = new InMemoryRelayDatabase(Http1DataIntegrityTest.CreateRepresentativeRows());
            var url = Resources.GetServerAddress();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            using var server = new WebServer(options => options.WithUrlPrefix(url).WithMode(HttpListenerMode.EmbedIO))
                .WithModule(new ActionModule("/rows", HttpVerbs.Get, async context =>
                {
                    var sections = context.Response as IHttpResponseSections
                        ?? throw new AssertionException("Missing HTTP/1.1 trailer capability.");
                    sections.DeclareTrailers("Content-Digest", "X-Snapshot-Generation");
                    context.Response.ContentType = ndjson ? "application/x-ndjson" : MimeType.Json;
                    context.Response.ContentEncoding = WebServer.Utf8NoBomEncoding;
                    context.Response.SendChunked = true;

                    await using var connection = db.OpenConnection();
                    await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Snapshot, context.CancellationToken);
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "SELECT * FROM rows";
                    await using var reader = await command.ExecuteReaderAsync(context.CancellationToken);

                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var output = context.Response.OutputStream;
                    long generation = -1;
                    var first = true;

                    if (!ndjson) await WriteHashedAsync(output, hasher, [(byte)'['], context.CancellationToken);

                    while (await reader.ReadAsync(context.CancellationToken))
                    {
                        var record = ReadRecord(reader);
                        generation = record.Generation;
                        var serialized = JsonSerializer.SerializeToUtf8Bytes(record, Http1DatabaseRelayJsonContext.Default.SnapshotRecord);
                        if (!ndjson && !first) await WriteHashedAsync(output, hasher, [(byte)','], context.CancellationToken);
                        await WriteHashedAsync(output, hasher, serialized, context.CancellationToken);
                        await WriteHashedAsync(output, hasher, [(byte)'\n'], context.CancellationToken);
                        first = false;
                        await Task.Yield();
                    }

                    if (!ndjson) await WriteHashedAsync(output, hasher, [(byte)']'], context.CancellationToken);

                    var digest = "sha-256=:" + Convert.ToBase64String(hasher.GetHashAndReset()) + ":";
                    sections.SetTrailers(new WebHeaderCollection
                    {
                        ["Content-Digest"] = digest,
                        ["X-Snapshot-Generation"] = generation.ToString(CultureInfo.InvariantCulture)
                    });
                }));

            var running = server.RunAsync(stop.Token);
            using var writerStop = new CancellationTokenSource();
            var mutator = Task.Run(async () =>
            {
                while (!writerStop.IsCancellationRequested)
                {
                    db.CommitAtomicGenerationBump();
                    await Task.Delay(2, writerStop.Token);
                }
            });

            try
            {
                using var handler = new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 2 };
                using var client = new HttpClient(handler)
                {
                    Timeout = Deadline,
                    DefaultRequestVersion = HttpVersion.Version11,
                    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
                };

                var readers = Enumerable.Range(0, 8).Select(async _ =>
                {
                    for (var iteration = 0; iteration < 5; iteration++)
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, url + "rows")
                        {
                            Version = HttpVersion.Version11,
                            VersionPolicy = HttpVersionPolicy.RequestVersionExact
                        };
                        request.Headers.TE.ParseAdd("trailers");
                        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                        Assert.That(response.Headers.TransferEncodingChunked, Is.True);
                        var bodyBytes = await response.Content.ReadAsByteArrayAsync(stop.Token);
                        var computedDigest = "sha-256=:" + Convert.ToBase64String(SHA256.HashData(bodyBytes)) + ":";
                        var trailerDigest = response.TrailingHeaders.GetValues("Content-Digest").Single();
                        var trailerGeneration = long.Parse(
                            response.TrailingHeaders.GetValues("X-Snapshot-Generation").Single(),
                            CultureInfo.InvariantCulture
                        );
                        Assert.That(trailerDigest, Is.EqualTo(computedDigest), "Trailer Content-Digest must match received HTTP/1.1 body bytes.");

                        var records = ParseSnapshotRecords(bodyBytes, ndjson);
                        var snapshot = db.GetHistoricalSnapshot(trailerGeneration);

                        using (Assert.EnterMultipleScope())
                        {
                            Assert.That(records.Count, Is.EqualTo(snapshot.Count));
                            Assert.That(records.Select(r => r.Generation).Distinct().ToArray(), Is.EqualTo(new[] { trailerGeneration }), "All rows in one HTTP response must come from one atomic DB snapshot.");
                            Http1DataIntegrityTest.AssertRowsBitExact(
                                snapshot.Select(s => s.Row).ToArray(),
                                records.Select(r => r.Row).ToArray()
                            );
                        }
                    }
                }).ToArray();

                await Task.WhenAll(readers);
            }

            finally
            {
                writerStop.Cancel();
                try { await mutator; }
                catch (OperationCanceledException) { }
                stop.Cancel();
                await running.WaitAsync(Deadline);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.OpenConnections, Is.Zero, "All DbConnection instances must be disposed.");
                Assert.That(db.OpenTransactions, Is.Zero, "All DbTransaction instances must be disposed.");
                Assert.That(db.OpenReaders, Is.Zero, "All DbDataReader instances must be disposed.");
            }
        }

        [Test]
        public async Task KeysetPaginationAndOptimisticConcurrencyPreventDriftAndLostUpdatesOverHttp1()
        {
            var initial = Enumerable.Range(1, 18).Select(id => new DatabaseRelayRow
            {
                Id = id,
                CorrelationId = Guid.NewGuid(),
                Name = "row-" + id.ToString(CultureInfo.InvariantCulture),
                Amount = id + 0.2500m,
                CreatedUtc = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc).AddMinutes(id),
                UpdatedOffset = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.FromHours(1)).AddMinutes(id),
                Blob = [(byte)id, (byte)(255 - id)],
                Note = id % 3 == 0 ? null : "note-" + id.ToString(CultureInfo.InvariantCulture)
            }).ToArray();

            var db = new InMemoryRelayDatabase(initial);
            var url = Resources.GetServerAddress();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            using var server = new WebServer(options => options.WithUrlPrefix(url).WithMode(HttpListenerMode.EmbedIO))
                .WithModule(new ActionModule("/pages", HttpVerbs.Get, async context =>
                {
                    var afterId = long.TryParse(context.Request.QueryString["afterId"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAfter) ? parsedAfter : 0L;
                    var limit = int.TryParse(context.Request.QueryString["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLimit) ? parsedLimit : 5;
                    var snapshot = db.CapturePage(afterId, limit);
                    var etag = "\"" + snapshot.Generation.ToString(CultureInfo.InvariantCulture) + "-" + afterId.ToString(CultureInfo.InvariantCulture) + "\"";
                    var payload = JsonSerializer.SerializeToUtf8Bytes(snapshot.Rows, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRowArray);
                    using var stream = new MemoryStream(payload, writable: false);
                    await context.SendRepresentationAsync(stream, MimeType.Json, etag, leaveOpen: true);
                }))
                .WithModule(new ActionModule("/record", HttpVerbs.Put, async context =>
                {
                    var id = long.Parse(context.Request.QueryString["id"] ?? "0", CultureInfo.InvariantCulture);
                    var current = db.GetRowWithVersion(id) ?? throw HttpException.NotFound();
                    var etag = "\"v" + current.Version.ToString(CultureInfo.InvariantCulture) + "\"";
                    var precondition = context.Request.EvaluatePreconditions(etag, lastModified: null);
                    if (precondition.HasValue)
                    {
                        context.Response.StatusCode = (int)precondition.Value;
                        context.Response.ContentLength64 = 0;
                        return;
                    }

                    using var body = context.OpenRequestStream();
                    var updated = await JsonSerializer.DeserializeAsync(body, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow, context.CancellationToken)
                        ?? throw HttpException.BadRequest();
                    var nextVersion = db.UpdateRow(id, updated);
                    context.Response.Headers[HttpHeaderNames.ETag] = "\"v" + nextVersion.ToString(CultureInfo.InvariantCulture) + "\"";
                    await context.SendDataWithMetadataAsync(updated, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow);
                }))
                .WithModule(new ActionModule("/record", HttpVerbs.Get, async context =>
                {
                    var id = long.Parse(context.Request.QueryString["id"] ?? "0", CultureInfo.InvariantCulture);
                    var current = db.GetRowWithVersion(id) ?? throw HttpException.NotFound();
                    var etag = "\"v" + current.Version.ToString(CultureInfo.InvariantCulture) + "\"";
                    var payload = JsonSerializer.SerializeToUtf8Bytes(current.Row, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow);
                    using var stream = new MemoryStream(payload, writable: false);
                    await context.SendRepresentationAsync(stream, MimeType.Json, etag, leaveOpen: true);
                }));

            var running = server.RunAsync(stop.Token);
            try
            {
                using var handler = new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 };
                using var client = new HttpClient(handler)
                {
                    Timeout = Deadline,
                    DefaultRequestVersion = HttpVersion.Version11,
                    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
                };

                // Walk keyset pages while inserting higher IDs mid-walk; keyset pagination never duplicates or skips existing IDs.
                var seenIds = new List<long>();
                long cursor = 0;
                var pageIndex = 0;

                while (true)
                {
                    using var pageResponse = await client.GetAsync(url + $"pages?afterId={cursor}&limit=5", stop.Token);
                    Assert.That(pageResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                    var pageRows = JsonSerializer.Deserialize(
                        await pageResponse.Content.ReadAsByteArrayAsync(stop.Token),
                        Http1DatabaseRelayJsonContext.Default.DatabaseRelayRowArray
                    ) ?? Array.Empty<DatabaseRelayRow>();

                    if (pageIndex == 1)
                    {
                        db.InsertRow(new DatabaseRelayRow { Id = 100, CorrelationId = Guid.NewGuid(), Name = "inserted-100", Amount = 100.00m, CreatedUtc = DateTime.UtcNow, UpdatedOffset = DateTimeOffset.UtcNow });
                        db.InsertRow(new DatabaseRelayRow { Id = 101, CorrelationId = Guid.NewGuid(), Name = "inserted-101", Amount = 101.00m, CreatedUtc = DateTime.UtcNow, UpdatedOffset = DateTimeOffset.UtcNow });
                    }

                    if (pageRows.Length == 0) break;

                    foreach (var row in pageRows) seenIds.Add(row.Id);
                    cursor = pageRows[^1].Id;
                    pageIndex++;
                }

                var expectedIds = Enumerable.Range(1, 18).Select(i => (long)i).Concat([100L, 101L]).ToArray();
                Assert.That(seenIds, Is.EqualTo(expectedIds), "Keyset pagination over HTTP/1.1 keep-alive must not skip or duplicate rows under concurrent appends.");

                // Optimistic concurrency: ETag + If-None-Match (304) + stale If-Match (412) + fresh If-Match (200).
                using var firstGet = await client.GetAsync(url + "record?id=5", stop.Token);
                Assert.That(firstGet.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                var originalTag = firstGet.Headers.ETag?.Tag ?? throw new AssertionException("Missing ETag.");

                using var notModifiedReq = new HttpRequestMessage(HttpMethod.Get, url + "record?id=5");
                notModifiedReq.Headers.TryAddWithoutValidation("If-None-Match", originalTag);
                using var notModified = await client.SendAsync(notModifiedReq, stop.Token);
                Assert.That(notModified.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));

                var mutated = new DatabaseRelayRow
                {
                    Id = 5,
                    CorrelationId = Guid.NewGuid(),
                    Name = "updated-safely",
                    Amount = 555.5500m,
                    CreatedUtc = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc),
                    UpdatedOffset = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero),
                    Blob = [9, 8, 7],
                    Note = "ok"
                };

                using var stalePut = new HttpRequestMessage(HttpMethod.Put, url + "record?id=5")
                {
                    Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(mutated, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow))
                };
                stalePut.Headers.TryAddWithoutValidation("If-Match", "\"v999\"");
                using var staleResult = await client.SendAsync(stalePut, stop.Token);
                Assert.That(staleResult.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
                Assert.That(db.GetRowWithVersion(5)?.Row.Name, Is.EqualTo("row-5"), "Stale If-Match must not mutate the database.");

                using var freshPut = new HttpRequestMessage(HttpMethod.Put, url + "record?id=5")
                {
                    Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(mutated, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow))
                };
                freshPut.Headers.TryAddWithoutValidation("If-Match", originalTag);
                using var freshResult = await client.SendAsync(freshPut, stop.Token);
                Assert.That(freshResult.StatusCode, Is.EqualTo(HttpStatusCode.OK));

                using var verifyGet = await client.GetAsync(url + "record?id=5", stop.Token);
                var reloaded = JsonSerializer.Deserialize(
                    await verifyGet.Content.ReadAsByteArrayAsync(stop.Token),
                    Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow
                ) ?? throw new AssertionException("Missing reloaded row.");
                Http1DataIntegrityTest.AssertRowsBitExact([mutated], [reloaded]);
            }

            finally
            {
                stop.Cancel();
                await running.WaitAsync(Deadline);
            }
        }

        [TestCase("mid-cursor-error")]
        [TestCase("compressed-mid-cursor-error")]
        [TestCase("client-disconnect")]
        public async Task DbCursorFaultAndClientAbortDisposeTransactionAndPreventTruncatedSuccessOverHttp1(string scenario)
        {
            var db = new InMemoryRelayDatabase(Http1DataIntegrityTest.CreateRepresentativeRows());
            var url = Resources.GetServerAddress();
            var firstRowEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverCleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observedError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            async IAsyncEnumerable<SnapshotRecord> StreamFromDatabase(
                IHttpContext context,
                [EnumeratorCancellation] CancellationToken token = default
            )
            {
                try
                {
                    await using var connection = db.OpenConnection();
                    await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Snapshot, token);
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "SELECT * FROM rows";
                    await using var reader = await command.ExecuteReaderAsync(token);

                    var index = 0;

                    while (await reader.ReadAsync(token))
                    {
                        var record = ReadRecord(reader);
                        index++;
                        yield return record;
                        firstRowEmitted.TrySetResult();

                        if (scenario is "mid-cursor-error" or "compressed-mid-cursor-error" && index == 2)
                            throw new IOException("Simulated database cursor I/O failure on row 3.");

                        if (scenario == "client-disconnect")
                            await Task.Delay(Timeout.Infinite, token);
                    }
                }

                finally
                {
                    serverCleanedUp.TrySetResult();
                }
            }

            using var server = new WebServer(options => options.WithUrlPrefix(url).WithMode(HttpListenerMode.EmbedIO))
                .WithModule(new ActionModule("/health", HttpVerbs.Get, c => c.SendStringAsync("healthy", "text/plain", WebServer.Utf8NoBomEncoding)))
                .WithModule(new ActionModule("/stream", HttpVerbs.Get, async context =>
                {
                    var abortToken = scenario == "client-disconnect"
                        ? context.GetRequestAbortedToken(cancelOnHttp1InputEnd: true)
                        : context.CancellationToken;
                    var options = new JsonStreamOptions(
                        flushEvery: 1,
                        preferCompression: scenario == "compressed-mid-cursor-error"
                    );

                    try
                    {
                        await JsonStream
                            .Array(StreamFromDatabase(context, abortToken), Http1DatabaseRelayJsonContext.Default.SnapshotRecord, options)
                            .WriteAsync(context, abortToken);
                    }

                    catch (Exception error)
                    {
                        observedError.TrySetResult(error);
                        throw;
                    }
                }));

            var running = server.RunAsync(stop.Token);
            try
            {
                if (scenario == "client-disconnect")
                {
                    var uri = new Uri(url);
                    using (var socket = new TcpClient())
                    {
                        await socket.ConnectAsync(uri.Host, uri.Port, stop.Token);
                        var stream = socket.GetStream();
                        await stream.WriteAsync(
                            Encoding.ASCII.GetBytes($"GET /stream HTTP/1.1\r\nHost: {uri.Authority}\r\n\r\n"),
                            stop.Token
                        );
                        await firstRowEmitted.Task.WaitAsync(Deadline);
                        socket.Client.Shutdown(SocketShutdown.Send);
                        await serverCleanedUp.Task.WaitAsync(Deadline);
                    }

                    var failure = await observedError.Task.WaitAsync(Deadline);
                    Assert.That(failure, Is.InstanceOf<OperationCanceledException>());
                }

                else
                {
                    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                    {
                        Timeout = Deadline,
                        DefaultRequestVersion = HttpVersion.Version11,
                        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
                    };
                    using var request = new HttpRequestMessage(HttpMethod.Get, url + "stream");
                    if (scenario == "compressed-mid-cursor-error") request.Headers.AcceptEncoding.ParseAdd("br");

                    Assert.That(
                        async () =>
                        {
                            using var response = await client.SendAsync(request, stop.Token);
                            _ = await response.Content.ReadAsByteArrayAsync(stop.Token);
                        },
                        Throws.InstanceOf<HttpRequestException>().Or.InstanceOf<IOException>()
                    );

                    await serverCleanedUp.Task.WaitAsync(Deadline);
                    var failure = await observedError.Task.WaitAsync(Deadline);
                    Assert.That(failure, Is.InstanceOf<IOException>(), "Original DB cursor failure must propagate without an output-disposal AggregateException.");
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(db.OpenConnections, Is.Zero, "DbConnection must be disposed after failure or client abort.");
                    Assert.That(db.OpenTransactions, Is.Zero, "DbTransaction must be disposed after failure or client abort.");
                    Assert.That(db.OpenReaders, Is.Zero, "DbDataReader must be disposed after failure or client abort.");
                }

                using var healthClient = new HttpClient { Timeout = Deadline };
                Assert.That(await healthClient.GetStringAsync(url + "health", stop.Token), Is.EqualTo("healthy"));
            }

            finally
            {
                stop.Cancel();
                await running.WaitAsync(Deadline);
            }
        }

        [Test]
        public async Task CompressedWriteIdempotencyAndOutputCacheInvalidationMaintainEndToEndConsistencyOverHttp1()
        {
            var db = new InMemoryRelayDatabase(Http1DataIntegrityTest.CreateRepresentativeRows());
            var coordinator = new IdempotencyCoordinator();
            var idempotencyPolicy = new IdempotencyPolicy("db-writes", _ => "trusted-client", TimeSpan.FromMinutes(1));
            var cache = new OutputCache();
            var cachePolicy = new OutputCachePolicy(TimeSpan.FromMinutes(1), tags: ["db-records"]);
            var inserts = 0;
            var reads = 0;
            var url = Resources.GetServerAddress();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            using var server = new WebServer(options => options
                    .WithUrlPrefix(url)
                    .WithMode(HttpListenerMode.EmbedIO)
                    .WithSupportCompressedRequests(true))
                .WithModule(new ActionModule("/records", HttpVerbs.Post, context =>
                    coordinator.ExecuteAsync(context, idempotencyPolicy, async staged =>
                    {
                        using var body = staged.OpenRequestStream();
                        var row = await JsonSerializer.DeserializeAsync(body, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow, staged.CancellationToken)
                            ?? throw HttpException.BadRequest();
                        Interlocked.Increment(ref inserts);
                        db.InsertRow(row);
                        cache.InvalidateTag("db-records");
                        await staged.SendDataWithMetadataAsync(row, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow);
                    })))
                .WithModule(new ActionModule("/records", HttpVerbs.Get, context =>
                    cache.ExecuteAsync(context, cachePolicy, async staged =>
                    {
                        Interlocked.Increment(ref reads);
                        var snapshot = db.CapturePage(0, 100);
                        await staged.SendDataWithMetadataAsync(snapshot.Rows, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRowArray);
                    })));

            var running = server.RunAsync(stop.Token);
            try
            {
                using var handler = new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 };
                using var client = new HttpClient(handler)
                {
                    Timeout = Deadline,
                    DefaultRequestVersion = HttpVersion.Version11,
                    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
                };

                // Populate OutputCache before mutation.
                var initialBytes = await client.GetByteArrayAsync(url + "records", stop.Token);
                var cachedBytes = await client.GetByteArrayAsync(url + "records", stop.Token);
                Assert.That(cachedBytes, Is.EqualTo(initialBytes));
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(1));

                var newRow = new DatabaseRelayRow
                {
                    Id = 777,
                    CorrelationId = new Guid("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                    Name = "compressed-insert-\u00e9-\ud83d\ude80",
                    Amount = 98765.432100m,
                    CreatedUtc = new DateTime(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc),
                    UpdatedOffset = new DateTimeOffset(2026, 12, 9, 18, 0, 0, TimeSpan.FromHours(-5)),
                    Blob = [0, 127, 128, 255],
                    Note = "gzip-body"
                };

                var rawJson = JsonSerializer.SerializeToUtf8Bytes(newRow, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow);
                var gzipped = CompressGzip(rawJson);

                // First POST and retry with identical Idempotency-Key execute DB insert once and return identical bytes.
                byte[]? firstPostBody = null;

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    using var post = new HttpRequestMessage(HttpMethod.Post, url + "records")
                    {
                        Content = new ByteArrayContent(gzipped)
                    };
                    post.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    post.Content.Headers.ContentEncoding.Add("gzip");
                    post.Headers.Add("Idempotency-Key", "insert-777");
                    using var postResponse = await client.SendAsync(post, stop.Token);
                    Assert.That(postResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                    var bytes = await postResponse.Content.ReadAsByteArrayAsync(stop.Token);
                    if (firstPostBody == null) firstPostBody = bytes;
                    else Assert.That(bytes, Is.EqualTo(firstPostBody));
                }

                Assert.That(Volatile.Read(ref inserts), Is.EqualTo(1));

                // Reusing the same Idempotency-Key with a different payload must return 409 Conflict without mutating DB.
                var conflictingRow = new DatabaseRelayRow { Id = 778, Name = "conflict", Amount = 1m, CreatedUtc = DateTime.UtcNow, UpdatedOffset = DateTimeOffset.UtcNow };
                using var conflictPost = new HttpRequestMessage(HttpMethod.Post, url + "records")
                {
                    Content = new ByteArrayContent(CompressGzip(JsonSerializer.SerializeToUtf8Bytes(conflictingRow, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRow)))
                };
                conflictPost.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                conflictPost.Content.Headers.ContentEncoding.Add("gzip");
                conflictPost.Headers.Add("Idempotency-Key", "insert-777");
                using var conflictResponse = await client.SendAsync(conflictPost, stop.Token);
                Assert.That(conflictResponse.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That(Volatile.Read(ref inserts), Is.EqualTo(1));

                // OutputCache tag invalidation forces fresh DB read containing the exact new row.
                var afterBytes = await client.GetByteArrayAsync(url + "records", stop.Token);
                var afterRows = JsonSerializer.Deserialize(afterBytes, Http1DatabaseRelayJsonContext.Default.DatabaseRelayRowArray)
                    ?? Array.Empty<DatabaseRelayRow>();
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(2));
                var inserted = afterRows.Single(r => r.Id == 777);
                Http1DataIntegrityTest.AssertRowsBitExact([newRow], [inserted]);
            }

            finally
            {
                stop.Cancel();
                await running.WaitAsync(Deadline);
            }
        }

        private static async Task WriteHashedAsync(Stream output, IncrementalHash hasher, byte[] bytes, CancellationToken token)
        {
            hasher.AppendData(bytes);
            await output.WriteAsync(bytes, 0, bytes.Length, token);
        }

        private static SnapshotRecord ReadRecord(DbDataReader reader) =>
            new()
            {
                Generation = reader.GetInt64(0),
                Row = new DatabaseRelayRow
                {
                    Id = reader.GetInt64(1),
                    CorrelationId = reader.GetGuid(2),
                    Name = reader.IsDBNull(3) ? null : reader.GetString(3),
                    Amount = reader.GetDecimal(4),
                    CreatedUtc = reader.GetDateTime(5),
                    UpdatedOffset = (DateTimeOffset)reader.GetValue(6),
                    Blob = reader.IsDBNull(7) ? null : (byte[])reader.GetValue(7),
                    Note = reader.IsDBNull(8) ? null : reader.GetString(8)
                }
            };

        private static List<SnapshotRecord> ParseSnapshotRecords(byte[] bodyBytes, bool ndjson)
        {
            if (!ndjson)
                return JsonSerializer.Deserialize(bodyBytes, Http1DatabaseRelayJsonContext.Default.ListSnapshotRecord)
                    ?? throw new AssertionException("Missing snapshot array.");

            var text = WebServer.Utf8NoBomEncoding.GetString(bodyBytes);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var records = new List<SnapshotRecord>(lines.Length);

            foreach (var line in lines)
            {
                var item = JsonSerializer.Deserialize(line, Http1DatabaseRelayJsonContext.Default.SnapshotRecord)
                    ?? throw new AssertionException("Missing NDJSON record.");
                records.Add(item);
            }

            return records;
        }

        private static byte[] CompressGzip(byte[] payload)
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(payload, 0, payload.Length);
            return buffer.ToArray();
        }

        private sealed class InMemoryRelayDatabase
        {
            private readonly object _sync = new();
            private readonly Dictionary<long, IReadOnlyList<SnapshotRecord>> _history = new();
            private List<VersionedRow> _rows;
            private long _generation = 1;
            private int _openConnections;
            private int _openTransactions;
            private int _openReaders;

            internal InMemoryRelayDatabase(IEnumerable<DatabaseRelayRow> seed)
            {
                _rows = seed.Select(r => new VersionedRow(CloneRow(r), 1)).ToList();
                _history[_generation] = MaterializeSnapshot(_generation, _rows);
            }

            internal int OpenConnections => Volatile.Read(ref _openConnections);
            internal int OpenTransactions => Volatile.Read(ref _openTransactions);
            internal int OpenReaders => Volatile.Read(ref _openReaders);

            internal DbConnection OpenConnection()
            {
                Interlocked.Increment(ref _openConnections);
                return new RelayConnection(this);
            }

            internal void CommitAtomicGenerationBump()
            {
                lock (_sync)
                {
                    _generation++;

                    for (var i = 0; i < _rows.Count; i++)
                    {
                        var clone = CloneRow(_rows[i].Row);
                        clone.Note = "gen-" + _generation.ToString(CultureInfo.InvariantCulture);
                        _rows[i] = new VersionedRow(clone, _rows[i].Version + 1);
                    }

                    _history[_generation] = MaterializeSnapshot(_generation, _rows);
                }
            }

            internal IReadOnlyList<SnapshotRecord> CaptureSnapshot()
            {
                lock (_sync) return _history[_generation];
            }

            internal IReadOnlyList<SnapshotRecord> GetHistoricalSnapshot(long generation)
            {
                lock (_sync) return _history[generation];
            }

            internal (long Generation, DatabaseRelayRow[] Rows) CapturePage(long afterId, int limit)
            {
                lock (_sync)
                {
                    var rows = _rows
                        .Where(r => r.Row.Id > afterId)
                        .OrderBy(r => r.Row.Id)
                        .Take(limit)
                        .Select(r => CloneRow(r.Row))
                        .ToArray();
                    return (_generation, rows);
                }
            }

            internal VersionedRow? GetRowWithVersion(long id)
            {
                lock (_sync)
                {
                    var found = _rows.FirstOrDefault(r => r.Row.Id == id);
                    return found == null ? null : new VersionedRow(CloneRow(found.Row), found.Version);
                }
            }

            internal long UpdateRow(long id, DatabaseRelayRow updated)
            {
                lock (_sync)
                {
                    var index = _rows.FindIndex(r => r.Row.Id == id);
                    if (index < 0) throw new InvalidOperationException("Row not found.");
                    var nextVersion = _rows[index].Version + 1;
                    _rows[index] = new VersionedRow(CloneRow(updated), nextVersion);
                    _generation++;
                    _history[_generation] = MaterializeSnapshot(_generation, _rows);
                    return nextVersion;
                }
            }

            internal void InsertRow(DatabaseRelayRow row)
            {
                lock (_sync)
                {
                    _rows.Add(new VersionedRow(CloneRow(row), 1));
                    _generation++;
                    _history[_generation] = MaterializeSnapshot(_generation, _rows);
                }
            }

            private static IReadOnlyList<SnapshotRecord> MaterializeSnapshot(long generation, List<VersionedRow> rows) =>
                rows.Select(r => new SnapshotRecord { Generation = generation, Row = CloneRow(r.Row) }).ToArray();

            private static DatabaseRelayRow CloneRow(DatabaseRelayRow row) =>
                new()
                {
                    Id = row.Id,
                    CorrelationId = row.CorrelationId,
                    Name = row.Name,
                    Amount = row.Amount,
                    CreatedUtc = row.CreatedUtc,
                    UpdatedOffset = row.UpdatedOffset,
                    Blob = row.Blob == null ? null : (byte[])row.Blob.Clone(),
                    Note = row.Note
                };

            internal sealed record VersionedRow(DatabaseRelayRow Row, long Version);

            private sealed class RelayConnection(InMemoryRelayDatabase owner) : DbConnection
            {
                private ConnectionState _state = ConnectionState.Open;
                private string _connectionString = "InMemoryRelay";
                private int _disposed;

                [AllowNull]
                public override string ConnectionString
                {
                    get => _connectionString;
                    set => _connectionString = value ?? string.Empty;
                }
                public override string Database => "Relay";
                public override string DataSource => "InMemory";
                public override string ServerVersion => "1.0";
                public override ConnectionState State => _state;

                public override void ChangeDatabase(string databaseName) { }
                public override void Close() => _state = ConnectionState.Closed;
                public override void Open() => _state = ConnectionState.Open;

                protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
                {
                    Interlocked.Increment(ref owner._openTransactions);
                    return new RelayTransaction(owner, this, isolationLevel, owner.CaptureSnapshot());
                }

                protected override DbCommand CreateDbCommand() => new RelayCommand(owner, this);

                protected override void Dispose(bool disposing)
                {
                    if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                    {
                        _state = ConnectionState.Closed;
                        Interlocked.Decrement(ref owner._openConnections);
                    }

                    base.Dispose(disposing);
                }
            }

            private sealed class RelayTransaction(
                InMemoryRelayDatabase owner,
                RelayConnection connection,
                IsolationLevel isolationLevel,
                IReadOnlyList<SnapshotRecord> snapshot
            ) : DbTransaction
            {
                private int _disposed;

                internal IReadOnlyList<SnapshotRecord> Snapshot => snapshot;
                public override IsolationLevel IsolationLevel => isolationLevel;
                protected override DbConnection DbConnection => connection;

                public override void Commit() { }
                public override void Rollback() { }

                protected override void Dispose(bool disposing)
                {
                    if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                        Interlocked.Decrement(ref owner._openTransactions);

                    base.Dispose(disposing);
                }
            }

            private sealed class RelayCommand(InMemoryRelayDatabase owner, RelayConnection connection) : DbCommand
            {
                private readonly DbParameterCollection _parameters = new EmptyParameterCollection();
                private RelayTransaction? _transaction;
                private string _commandText = string.Empty;

                [AllowNull]
                public override string CommandText
                {
                    get => _commandText;
                    set => _commandText = value ?? string.Empty;
                }
                public override int CommandTimeout { get; set; } = 30;
                public override CommandType CommandType { get; set; } = CommandType.Text;
                public override bool DesignTimeVisible { get; set; }
                public override UpdateRowSource UpdatedRowSource { get; set; }
                protected override DbConnection? DbConnection { get => connection; set { } }
                protected override DbParameterCollection DbParameterCollection => _parameters;

                protected override DbTransaction? DbTransaction
                {
                    get => _transaction;
                    set => _transaction = value as RelayTransaction;
                }

                public override void Cancel() { }
                public override int ExecuteNonQuery() => 0;
                public override object? ExecuteScalar() => null;
                public override void Prepare() { }
                protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

                protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
                {
                    var snapshot = _transaction?.Snapshot ?? owner.CaptureSnapshot();
                    Interlocked.Increment(ref owner._openReaders);
                    return new RelayDataReader(owner, snapshot);
                }
            }

            private sealed class RelayDataReader(InMemoryRelayDatabase owner, IReadOnlyList<SnapshotRecord> rows) : DbDataReader
            {
                private int _index = -1;
                private int _disposed;

                public override int FieldCount => 9;
                public override bool HasRows => rows.Count > 0;
                public override bool IsClosed => Volatile.Read(ref _disposed) != 0;
                public override int RecordsAffected => 0;
                public override int Depth => 0;
                public override object this[int ordinal] => GetValue(ordinal);
                public override object this[string name] => GetValue(GetOrdinal(name));

                public override bool Read() => ++_index < rows.Count;
                public override bool NextResult() => false;

                public override object GetValue(int ordinal)
                {
                    var record = rows[_index];
                    return ordinal switch
                    {
                        0 => record.Generation,
                        1 => record.Row.Id,
                        2 => record.Row.CorrelationId,
                        3 => (object?)record.Row.Name ?? DBNull.Value,
                        4 => record.Row.Amount,
                        5 => record.Row.CreatedUtc,
                        6 => record.Row.UpdatedOffset,
                        7 => (object?)record.Row.Blob ?? DBNull.Value,
                        8 => (object?)record.Row.Note ?? DBNull.Value,
                        _ => throw new ArgumentOutOfRangeException(nameof(ordinal))
                    };
                }

                public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;
                public override long GetInt64(int ordinal) => (long)GetValue(ordinal);
                public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
                public override string GetString(int ordinal) => (string)GetValue(ordinal);
                public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);
                public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);
                public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
                public override byte GetByte(int ordinal) => throw new NotSupportedException();
                public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
                public override char GetChar(int ordinal) => throw new NotSupportedException();
                public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
                public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
                public override double GetDouble(int ordinal) => throw new NotSupportedException();
                public override IEnumerator GetEnumerator() => throw new NotSupportedException();
                public override Type GetFieldType(int ordinal) => GetValue(ordinal).GetType();
                public override float GetFloat(int ordinal) => throw new NotSupportedException();
                public override short GetInt16(int ordinal) => throw new NotSupportedException();
                public override int GetInt32(int ordinal) => throw new NotSupportedException();
                public override string GetName(int ordinal) => ordinal.ToString(CultureInfo.InvariantCulture);
                public override int GetOrdinal(string name) => int.Parse(name, CultureInfo.InvariantCulture);
                public override int GetValues(object[] values) => throw new NotSupportedException();

                protected override void Dispose(bool disposing)
                {
                    if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                        Interlocked.Decrement(ref owner._openReaders);

                    base.Dispose(disposing);
                }
            }

            private sealed class EmptyParameterCollection : DbParameterCollection
            {
                public override int Count => 0;
                public override object SyncRoot => this;
                public override int Add(object value) => throw new NotSupportedException();
                public override void AddRange(Array values) => throw new NotSupportedException();
                public override void Clear() { }
                public override bool Contains(object value) => false;
                public override bool Contains(string value) => false;
                public override void CopyTo(Array array, int index) { }
                public override IEnumerator GetEnumerator() => Array.Empty<DbParameter>().GetEnumerator();
                public override int IndexOf(object value) => -1;
                public override int IndexOf(string parameterName) => -1;
                public override void Insert(int index, object value) => throw new NotSupportedException();
                public override void Remove(object value) { }
                public override void RemoveAt(int index) { }
                public override void RemoveAt(string parameterName) { }
                protected override DbParameter GetParameter(int index) => throw new ArgumentOutOfRangeException(nameof(index));
                protected override DbParameter GetParameter(string parameterName) => throw new KeyNotFoundException(parameterName);
                protected override void SetParameter(int index, DbParameter value) => throw new NotSupportedException();
                protected override void SetParameter(string parameterName, DbParameter value) => throw new NotSupportedException();
            }
        }
    }

    public sealed class SnapshotRecord
    {
        public long Generation { get; set; }
        public DatabaseRelayRow Row { get; set; } = new();
    }

    // Metadata mode uses ByteArrayConverter so nullable byte[]? preserves null distinct from empty byte[0].
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(DatabaseRelayRow))]
    [JsonSerializable(typeof(DatabaseRelayRow[]))]
    [JsonSerializable(typeof(SnapshotRecord))]
    [JsonSerializable(typeof(List<SnapshotRecord>))]
    internal sealed partial class Http1DatabaseRelayJsonContext : JsonSerializerContext { }
}
