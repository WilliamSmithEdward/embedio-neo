#if NET10_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using EmbedIO.Diagnostics;
using EmbedIO.Internal;

namespace EmbedIO.Net.Internal.Http3
{
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    internal sealed class Http3Listener : IHttpListener, IGracefulHttpListener, IDispatchingHttpListener
    {
        private readonly object _sync = new();
        private readonly ServerCertificateSource _certificates;
        private readonly Func<IPEndPoint, ServerCertificateSource, ServerTlsPolicy?, Http3ListenerBinding> _bind;
        private readonly RequestPolicyResolver? _bodyPolicy;
        private readonly List<string> _prefixes = [];
        private Session? _session;
        private bool _disposed;
        private bool _stopping;
        private Func<IHttpContextImpl, Task>? _dispatcher;

        internal Http3Listener(X509Certificate2? certificate) : this(certificate, null) { }

        internal Http3Listener(X509Certificate2? certificate, RequestPolicyResolver? bodyPolicy)
            : this(FixedSource(certificate), bodyPolicy)
        { }

        internal Http3Listener(ServerCertificateSource certificates, RequestPolicyResolver? bodyPolicy)
        {
            _bind = (endpoint, source, policy) => Http3ListenerBinding.Bind(
                endpoint,
                source,
                policy,
                ValidateAddresses,
                WebTransport?.DatagramMaximumAge,
                WebTransport?.DatagramCongestionFloor
            );
            _certificates = certificates ?? throw new ArgumentNullException(nameof(certificates));
            _bodyPolicy = bodyPolicy;
        }

        internal Http3Listener(
            ServerCertificateSource certificates,
            RequestPolicyResolver? bodyPolicy,
            Func<IPEndPoint, ServerCertificateSource, ServerTlsPolicy?, Http3ListenerBinding> bind
        )
        {
            _bind = bind ?? throw new ArgumentNullException(nameof(bind));
            _certificates = certificates ?? throw new ArgumentNullException(nameof(certificates));
            _bodyPolicy = bodyPolicy;
        }

        private static ServerCertificateSource FixedSource(X509Certificate2? certificate) =>
            certificate != null && certificate.HasPrivateKey
                ? ServerCertificateSource.Fixed(certificate)
                : throw new ArgumentException(
                    "HTTP/3 requires a certificate with its private key.",
                    nameof(certificate)
                );

        public bool IgnoreWriteExceptions { get; set; } = true;

        // Set by a server with body policies: 100 Continue waits for the first body read.
        internal bool DeferContinue { get; set; }

        // TLS settings for QUIC handshakes. Set before Start.
        internal ServerTlsPolicy? TlsPolicy { get; set; }

        // Records QUIC connections. Set before Start.
        internal EmbedIO.Internal.ServerTelemetry? Telemetry { get; set; }

        // WebTransport settings, or null to serve none. Set before Start.
        internal WebTransportOptions? WebTransport { get; set; }

        // How long each stream a client opens may take to complete its header; null applies
        // the default RequestHeadersTimeout of 30 seconds. Set before Start.
        internal TimeSpan? RequestHeadersTimeout { get; set; }

        // Answers new connections with Retry until they prove their address. Set before Start.
        internal bool ValidateAddresses { get; set; }

        // Set by combined hosting: responses advertise this HTTP/3 endpoint with Alt-Svc. Set before Start.
        internal bool AdvertiseHttp3 { get; set; }

        public bool IsListening
        {
            get
            {
                lock (_sync) return _session?.IsRunning ?? false;
            }
        }

        public string Name => "EmbedIO HTTP/3 listener";

        public List<string> Prefixes
        {
            get
            {
                lock (_sync) return [.. _prefixes];
            }
        }

        public void AddPrefix(string urlPrefix)
        {
            ListenerPrefix.CheckUri(urlPrefix);
            var prefix = new ListenerPrefix(urlPrefix);

            if (
                !prefix.Secure
                || !prefix.IsValid()
                || prefix.Path.Contains('?', StringComparison.Ordinal)
                || prefix.Path.Contains('#', StringComparison.Ordinal)
            )
                throw new ArgumentException("HTTP/3 requires an HTTPS prefix with a valid path.", nameof(urlPrefix));

            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(Http3Listener));

                if (_session != null)
                    throw new InvalidOperationException("Stop the HTTP/3 listener before changing its prefixes.");

                if (_prefixes.Contains(urlPrefix))
                    throw new ArgumentException("The prefix is already registered.", nameof(urlPrefix));

                _prefixes.Add(urlPrefix);
            }
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(Http3Listener));

                if (_session != null) return;

                if (_stopping) throw new InvalidOperationException("The previous HTTP/3 listener is still stopping.");

                if (_prefixes.Count == 0) throw new InvalidOperationException("At least one HTTPS prefix is required.");

                _session = Session.Start(
                    [.. _prefixes.Select(value => new ListenerPrefix(value))],
                    _certificates,
                    TlsPolicy,
                    DeferContinue,
                    Telemetry,
                    WebTransport,
                    RequestHeadersTimeout,
                    AdvertiseHttp3,
                    _bodyPolicy,
                    _dispatcher,
                    _bind
                );
            }
        }

        public void Stop()
        {
            Session? session;

            lock (_sync)
            {
                session = _session;
                _session = null;

                if (session == null) return;

                _stopping = true;
            }

            try
            {
                session.Dispose();
            }

            finally
            {
                lock (_sync) _stopping = false;
            }
        }

        public Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            Session session;

            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(Http3Listener));

                if (_session == null) return Task.CompletedTask;

                session = _session;
                _stopping = true;
            }

            return DrainSessionAsync(session, timeout, cancellationToken);
        }

        private async Task DrainSessionAsync(Session session, TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                await session
                    .DrainAsync(timeout, cancellationToken)
                    .ConfigureAwait(false);
            }

            finally
            {
                try
                {
                    session.Dispose();
                }

                finally
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_session, session))
                        {
                            _session = null;
                            _stopping = false;
                        }
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;

                _disposed = true;
            }

            Stop();
        }

        // The server installs its dispatcher once, before it serves. A session
        // started later begins with it, and a running one switches at once; a
        // request admitted before the install stays queued for GetContextAsync.
        void IDispatchingHttpListener.SetDispatcher(Func<IHttpContextImpl, Task> dispatcher)
        {
            lock (_sync)
            {
                _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
                _session?.SetDispatcher(dispatcher);
            }
        }

        public async Task<IHttpContextImpl> GetContextAsync(CancellationToken cancellationToken)
        {
            Session session;

            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(Http3Listener));

                session = _session ?? throw new HttpListenerException(995, "The listener is not accepting requests.");
            }

            try
            {
                while (true)
                {
                    var context = await session.Contexts.Reader
                        .ReadAsync(cancellationToken)
                        .ConfigureAwait(false);

                    if (!context.CancellationToken.IsCancellationRequested) return context;
                }
            }

            catch (ChannelClosedException)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (session.IsDraining) throw new ListenerDrainedException();

                throw new HttpListenerException(995, "The listener stopped accepting requests.");
            }
        }

        private sealed class Session : IDisposable
        {
            internal readonly Channel<MultiplexedContext> Contexts = Channel.CreateBounded<MultiplexedContext>(
                new BoundedChannelOptions(256)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false
                }
            );
            private readonly CancellationTokenSource _stop = new();
            private readonly CancellationTokenSource _acceptStop = new();
            private readonly CancellationTokenSource _drain = new();
            private Task? _shutdown;
            private int _disposed;

            internal bool IsDraining { get; private set; }
            internal bool IsRunning => !_stop.IsCancellationRequested;

            private readonly Dictionary<Http3ListenerBinding, ListenerPrefix[]> _listeners = [];
            private readonly List<Task> _accepts = [];
            private readonly object _gate = new();
            private readonly Dictionary<long, Task> _connections = [];
            private long _next;
            private int _pendingHandshakes;
            private int _activeConnections;
            private bool _deferContinue;
            private RequestPolicyResolver? _bodyPolicy;
            private EmbedIO.Internal.ServerTelemetry? _telemetry;
            private WebTransportOptions? _webTransport;
            private TimeSpan? _requestHeadersTimeout;
            private bool _advertiseHttp3;
            private Func<IHttpContextImpl, Task>? _dispatcher;

            private Session() { }

            internal void SetDispatcher(Func<IHttpContextImpl, Task> dispatcher) =>
                Volatile.Write(ref _dispatcher, dispatcher);

            internal static Session Start(
                ListenerPrefix[] prefixes,
                ServerCertificateSource certificates,
                ServerTlsPolicy? policy,
                bool deferContinue,
                EmbedIO.Internal.ServerTelemetry? telemetry,
                WebTransportOptions? webTransport,
                TimeSpan? requestHeadersTimeout,
                bool advertiseHttp3,
                RequestPolicyResolver? bodyPolicy,
                Func<IHttpContextImpl, Task>? dispatcher,
                Func<IPEndPoint, ServerCertificateSource, ServerTlsPolicy?, Http3ListenerBinding> bind
            )
            {
                var session = new Session
                {
                    _deferContinue = deferContinue,
                    _telemetry = telemetry,
                    _webTransport = webTransport,
                    _requestHeadersTimeout = requestHeadersTimeout,
                    _advertiseHttp3 = advertiseHttp3,
                    _bodyPolicy = bodyPolicy,
                    _dispatcher = dispatcher
                };

                try
                {
                    var endpoints = new Dictionary<IPEndPoint, List<ListenerPrefix>>();

                    foreach (var prefix in prefixes)
                    {
                        foreach (var address in Resolve(prefix.Host))
                        {
                            var endpoint = new IPEndPoint(address, prefix.Port);

                            if (!endpoints.TryGetValue(endpoint, out var routes))
                            {
                                routes = [];
                                endpoints.Add(endpoint, routes);
                            }

                            routes.Add(prefix);
                        }
                    }

                    foreach (var binding in endpoints)
                    {
                        var listener = bind(binding.Key, certificates, policy);
                        session._listeners.Add(listener, [.. binding.Value]);
                        listener.LimitAdmission(session.Saturated);
                    }

                    // Publish accept loops only after all bindings succeeded.
                    foreach (var listener in session._listeners)
                        session._accepts.Add(Task.Run(() => session.AcceptAsync(listener.Key, listener.Value)));

                    return session;
                }

                catch
                {
                    session.Dispose();
                    throw;
                }
            }

            private static IEnumerable<IPAddress> Resolve(string host)
            {
                if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    yield return IPAddress.Loopback;

                    if (EndPointManager.UseIpv6 && Socket.OSSupportsIPv6) yield return IPAddress.IPv6Loopback;
                }

                else if (host is "*" or "+" or "0.0.0.0")
                    yield return EndPointManager.UseIpv6 && Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;

                else if (IPAddress.TryParse(host, out var address)) yield return address;

                else
                {
                    var addresses = Dns.GetHostAddresses(host);

                    if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);

                    yield return addresses[0];
                }
            }

            private async Task AcceptAsync(Http3ListenerBinding listener, ListenerPrefix[] prefixes)
            {
                try
                {
                    while (true)
                    {
                        // The binding hands over connections before their handshake
                        // completes; a failed handshake ends only that connection.
                        var connection = await listener
                            .AcceptAsync(_acceptStop.Token)
                            .ConfigureAwait(false);
                        var rejected = false;
                        var pending = connection.HandshakePending;

                        lock (_gate)
                        {
                            if (
                                (pending ? _pendingHandshakes >= 512 : _activeConnections >= 256)
                                || _acceptStop.IsCancellationRequested
                            ) rejected = true;

                            else
                            {
                                var id = ++_next;

                                if (pending) _pendingHandshakes++;

                                else _activeConnections++;

                                _connections.Add(
                                    id,
                                    Task.Run(() => RunConnectionAsync(id, connection, prefixes, pending))
                                );
                            }
                        }

                        if (rejected)
                        {
                            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                            try
                            {
                                await connection
                                    .RejectAsync(deadline.Token)
                                    .ConfigureAwait(false);
                            }

                            catch (Exception error) when (
                                Http3TransportFailure.IsTransport(error) || error is OperationCanceledException
                            )
                            { }

                            finally
                            {
                                await connection
                                    .DisposeAsync()
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                }

                catch (OperationCanceledException) when (_acceptStop.IsCancellationRequested) { }

                catch (ObjectDisposedException) when (_acceptStop.IsCancellationRequested) { }

                catch (ChannelClosedException) when (_acceptStop.IsCancellationRequested) { }

                catch (Exception error) when (ExceptionPolicy.IsRecoverable(error))
                {
                    error.Log(NameForLog, "HTTP/3 accept loop failed.");
                    Contexts.Writer.TryComplete(error);
                    _stop.Cancel();
                    _acceptStop.Cancel();
                }
            }

            private const string NameForLog = "HTTP/3 listener";

            // A handshake that completes while no established slot is free is closed with
            // H3_EXCESSIVE_LOAD, and the handshakes already running claim the free slots
            // first. Once established and handshaking connections, with those the binding has
            // admitted but this session has not accepted yet, fill the 256 slots, the binding
            // refuses a new connection before its handshake instead. An established connection
            // holds its slot until it can serve no more requests and none still runs, not
            // through its transport's closing or draining period. Read without the lock; a
            // stale count only moves the refusal by a connection or two.
            private bool Saturated(int queued) =>
                Volatile.Read(ref _activeConnections) + Volatile.Read(ref _pendingHandshakes) + queued >= 256;

            private async Task RunConnectionAsync(
                long id,
                Http3AcceptedConnection connection,
                ListenerPrefix[] prefixes,
                bool pending
            )
            {
                var active = !pending;
                ServerTelemetry.LifetimeTelemetry? counted = null;

                try
                {
                    await connection
                        .WaitReadyAsync(_stop.Token)
                        .ConfigureAwait(false);

                    if (pending)
                    {
                        lock (_gate)
                        {
                            _pendingHandshakes--;
                            pending = false;

                            if (
                                _activeConnections < 256
                                && !_stop.IsCancellationRequested
                                && !_drain.IsCancellationRequested
                            )
                            {
                                _activeConnections++;
                                active = true;
                            }
                        }

                        if (!active)
                        {
                            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            await connection
                                .RejectAsync(deadline.Token)
                                .ConfigureAwait(false);
                            return;
                        }
                    }

                    // Only handshaken connections the session admitted are counted.
                    if (prefixes.Length != 0) counted = _telemetry?.ConnectionStarted("quic", prefixes[0].Port);

                    var clientCertificate = connection.ClientCertificate;
                    await connection
                        .RunAsync(
                            (exchange, local, remote) => DispatchAsync(
                                exchange,
                                local,
                                remote,
                                prefixes,
                                clientCertificate
                            ),
                            _stop.Token,
                            _drain.Token,
                            _webTransport,
                            _requestHeadersTimeout,
                            Release
                        )
                        .ConfigureAwait(false);
                }

                catch (Exception error) when (ExceptionPolicy.IsRecoverable(error))
                {
                    if (!_stop.IsCancellationRequested) error.Log(NameForLog, "HTTP/3 connection ended with an error.");
                }

                finally
                {
                    try
                    {
                        await connection
                            .DisposeAsync()
                            .ConfigureAwait(false);
                    }

                    finally
                    {
                        counted?.Stop("3");

                        lock (_gate)
                        {
                            if (pending) _pendingHandshakes--;

                            if (active) _activeConnections--;

                            _connections.Remove(id);
                        }
                    }
                }

                // A connection that can serve no more requests gives its slot to a new one while
                // its transport finishes closing or draining, which the endpoint still counts
                // within its own 768 connections.
                void Release()
                {
                    lock (_gate)
                    {
                        if (!active) return;

                        active = false;
                        _activeConnections--;
                    }
                }
            }

            private static bool Matches(Uri uri, IPEndPoint local, ListenerPrefix[] prefixes)
            {
                if (uri.Scheme != Uri.UriSchemeHttps) return false;

                var path = WebUtility.UrlDecode(uri.AbsolutePath);
                var slash = path.EndsWith('/') ? path : path + "/";
                // As the TCP listener's routes do, a wildcard prefix accepts any authority on its
                // socket's port: behind port translation the authority names the public port.
                return prefixes.Any(
                    prefix => prefix.Port == local.Port
                        && (prefix.Host is "*"
                            or "+"
                            || prefix.Port == uri.Port
                            && string.Equals(prefix.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
                        && (path.StartsWith(prefix.Path, StringComparison.Ordinal)
                            || slash.StartsWith(prefix.Path, StringComparison.Ordinal))
                );
            }

            private async Task DispatchAsync(
                Http3QuicExchange exchange,
                IPEndPoint local,
                IPEndPoint remote,
                ListenerPrefix[] prefixes,
                X509Certificate2? clientCertificate
            )
            {
                var context = new MultiplexedContext(exchange, local, remote, true, clientCertificate);

                if (_advertiseHttp3)
                    ((MultiplexedResponse)context.Response).AlternativeService = HttpResponseFieldSections.Http3Alternative(
                        local.Port
                    );

                try
                {
                    if (!Matches(context.Request.Url, local, prefixes))
                    {
                        context.Response.StatusCode = 404;
                        return;
                    }

                    // Generic extended CONNECT is authorized by the application.
                    // Preserve the dedicated WebSocket version negotiation here.
                    if (exchange.Request.Protocol == "websocket")
                    {
                        if (context.Request.Headers[HttpHeaderNames.SecWebSocketVersion] != "13")
                        {
                            context.Response.StatusCode = 400;
                            context.Response.Headers[HttpHeaderNames.SecWebSocketVersion] = "13";
                            return;
                        }
                    }

                    _bodyPolicy?.Apply(context);
                    await context
                        .SendContinueAsync(_deferContinue || RequestBodyPolicy.KnownRefusal(context.Request) != null)
                        .ConfigureAwait(false);
                    // With the server's dispatcher installed the handler starts here, on
                    // the request stream's own task; its task belongs to the server,
                    // which observes a fault it leaves uncaught, and is null on the pull
                    // path, where the context queues for GetContextAsync instead. The
                    // exchange waits for the response, not for the handler.
                    var handling =
                        exchange.Handler = Volatile
                            .Read(ref _dispatcher)
                            ?.Invoke(context);

                    if (handling == null)
                        await Contexts.Writer
                            .WriteAsync(context, exchange.CancellationToken)
                            .ConfigureAwait(false);

                    await context.Completion
                        .WaitAsync(exchange.CancellationToken)
                        .ConfigureAwait(false);
                }

                finally
                {
                    try
                    {
                        await context
                            .CloseAsync()
                            .ConfigureAwait(false);
                    }

                    catch (Exception error) when (
                        exchange.CancellationToken.IsCancellationRequested && ExceptionPolicy.IsRecoverable(error)
                    )
                    { }

                    if (context.Completion.IsFaulted) _ = context.Completion.Exception;
                }
            }

            internal async Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken)
            {
                using var registration = cancellationToken.Register(Abort);
                await Shutdown(true, timeout).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            private void Abort()
            {
                try
                {
                    _stop.Cancel();
                }

                catch (ObjectDisposedException) { }
            }

            private Task Shutdown(bool graceful, TimeSpan timeout)
            {
                lock (_gate)
                {
                    if (_shutdown != null) return _shutdown;

                    IsDraining = graceful;
                    _shutdown = Task.Run(() => ShutdownAsync(graceful, timeout));
                    return _shutdown;
                }
            }

            private async Task ShutdownAsync(bool graceful, TimeSpan timeout)
            {
                var failures = new List<Exception>();

                try
                {
                    if (graceful)
                    {
                        _stop.CancelAfter(timeout);
                        Cancel(_drain);
                    }

                    else Cancel(_stop);

                    Cancel(_acceptStop);

                    foreach (var listener in _listeners)
                    {
                        try
                        {
                            await listener.Key
                                .StopAcceptingAsync()
                                .ConfigureAwait(false);
                        }

                        catch (Exception error) when (ExceptionPolicy.IsRecoverable(error))
                        {
                            Record(error);
                            Cancel(_stop);
                        }
                    }

                    await ObserveAsync(Task.WhenAll(_accepts)).ConfigureAwait(false);
                    Task[] connections;

                    lock (_gate) connections = [.. _connections.Values];

                    await ObserveAsync(Task.WhenAll(connections)).ConfigureAwait(false);
                }

                finally
                {
                    try
                    {
                        Cancel(_stop);

                        foreach (var listener in _listeners)
                        {
                            try
                            {
                                await listener.Key
                                    .DisposeAsync()
                                    .ConfigureAwait(false);
                            }

                            catch (Exception error) when (ExceptionPolicy.IsRecoverable(error))
                            {
                                Record(error);
                            }
                        }
                    }

                    finally
                    {
                        Contexts.Writer.TryComplete();

                        while (Contexts.Reader.TryRead(out _)) { }
                    }
                }

                if (failures.Count == 1)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo
                        .Capture(failures[0])
                        .Throw();

                if (failures.Count != 0) throw new AggregateException("HTTP/3 listener shutdown failed.", failures);

                void Cancel(CancellationTokenSource source)
                {
                    try
                    {
                        source.Cancel();
                    }

                    catch (Exception error) when (ExceptionPolicy.IsRecoverable(error))
                    {
                        Record(error);
                    }
                }

                void Record(Exception error)
                {
                    if (error is AggregateException aggregate)
                        foreach (var failure in aggregate.Flatten().InnerExceptions)
                            if (!ExceptionPolicy.IsRecoverable(failure))
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo
                                    .Capture(failure)
                                    .Throw();

                    failures.Add(error);
                }

                async Task ObserveAsync(Task task)
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                    }

                    catch (Exception error) when (ExceptionPolicy.IsRecoverable(error))
                    {
                        Record(task.Exception is { InnerExceptions.Count: > 1 } aggregate ? aggregate : error);
                    }
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

                try
                {
                    Shutdown(false, TimeSpan.Zero)
                        .GetAwaiter()
                        .GetResult();
                }

                finally
                {
                    _acceptStop.Dispose();
                    _drain.Dispose();
                    _stop.Dispose();
                }
            }
        }
    }
}
#endif
