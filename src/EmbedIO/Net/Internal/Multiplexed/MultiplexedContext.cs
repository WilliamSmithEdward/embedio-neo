using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO.Authentication;
using EmbedIO.Diagnostics;
using EmbedIO.Internal;
using EmbedIO.Net.Internal.Http2;
using EmbedIO.Routing;
using EmbedIO.Sessions;
using EmbedIO.Utilities;
using EmbedIO.WebSockets;
using EmbedIO.WebSockets.Internal;

namespace EmbedIO.Net.Internal
{
    internal sealed class MultiplexedContext :
        IHttpContextImpl,
        IHttpTunnelContext,
        IWebTransportContext,
        IDisposable,
        EmbedIO.Internal.ITelemetryContext,
        ILazyItems,
        IHttpRequestAbortFeature,
        IRequestAbortState
    {
        private readonly object _sync = new();
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly IMultiplexedExchange _exchange;
        private Dictionary<object, object>? _items;

        // Created by the first OnClose registration, under _sync.
        private Stack<Action<IHttpContext>>? _callbacks;
        private HttpTunnel? _acceptedTunnel;
        private IWebTransportPendingSession? _acceptedWebTransport;
        private IReadOnlyList<string>? _tunnelProtocols;
        private readonly TaskCompletionSource<bool> _completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private CancellationTokenSource? _linked;
        private CancellationToken _cancellation;
        private CancellationToken _serverCancellation;

        // Links replaced by a later server token, each with the server token it follows.
        // The server reads the context token before it installs a request deadline and
        // restores that token afterwards, so a replaced link must keep conveying shutdown
        // to tokens already handed out. It is released when the context closes.
        private List<(CancellationTokenSource Link, CancellationToken Server)>? _replaced;
        private bool _closed;
        private int _webSocketAccepted;

        internal MultiplexedContext(IMultiplexedExchange exchange, IPEndPoint local, IPEndPoint remote, bool secure)
            : this(exchange, local, remote, secure, null)
        { }

        internal MultiplexedContext(
            IMultiplexedExchange exchange,
            IPEndPoint local,
            IPEndPoint remote,
            bool secure,
            System.Security.Cryptography.X509Certificates.X509Certificate2? clientCertificate
        )
        {
            _exchange = exchange;
            _cancellation = exchange.CancellationToken;
            Request = new MultiplexedRequest(exchange, local, remote, secure, clientCertificate);
            Response = new MultiplexedResponse(exchange);
        }

        public CancellationToken GetRequestAbortedToken(bool cancelOnHttp1InputEnd = false)
        {
            lock (_sync)
            {
                var scope = RequestAbortRegistry.Find(_exchange);

                if (scope?.TryGet(false, out var retained) == true) return retained;

                if (_closed || _exchange.Ended || _acceptedTunnel != null || _webSocketAccepted != 0)
                    throw new InvalidOperationException(
                        "The HTTP request has already completed or handed off its protocol."
                    );

                return RequestAbortRegistry
                    .Get(_exchange)
                    .Get(false, CancellationToken);
            }
        }

        bool IRequestAbortState.IsRequestAborted => RequestAbortRegistry.Find(_exchange)?.IsAborted == true;
        public string Id { get; } = UniqueIdGenerator.GetNext();

        public CancellationToken CancellationToken
        {
            get => _cancellation;
            set
            {
                lock (_sync)
                {
                    // A peer reset can close a dequeued context before WebServer
                    // assigns its shutdown token. Keep that request canceled without
                    // throwing into the server-wide accept loop or allocating a link.
                    if (_closed)
                    {
                        _cancellation = new CancellationToken(true);
                        return;
                    }

                    if (_linked != null) (_replaced ??= [with(2)]).Add((_linked, _serverCancellation));

                    _serverCancellation = value;
                    _linked = CancellationTokenSource.CreateLinkedTokenSource(value, _exchange.CancellationToken);
                    _cancellation = _linked.Token;
                }
            }
        }

        public long Age => (long)((Stopwatch.GetTimestamp() - _started) * MillisecondsPerTimestamp);
        public IPEndPoint LocalEndPoint => Request.LocalEndPoint;
        public IPEndPoint RemoteEndPoint => Request.RemoteEndPoint;
        public IHttpRequest Request { get; }
        public IHttpResponse Response { get; }
        public RouteMatch Route { get; set; } = RouteMatch.None;
        public EmbedIO.Internal.RequestTelemetry? Telemetry { get; set; }
        public string RequestedPath => Route.SubPath ?? string.Empty;
        public IPrincipal User { get; set; } = Auth.NoUser;
        public ISessionProxy Session { get; set; } = SessionProxy.None;
        public bool SupportCompressedRequests { get; set; }

        public IDictionary<object, object> Items
        {
            get
            {
                var items = Volatile.Read(ref _items);

                if (items != null) return items;

                var created = new Dictionary<object, object>();
                return Interlocked.CompareExchange(ref _items, created, null) ?? created;
            }
        }

        bool ILazyItems.HasItems => Volatile.Read(ref _items) != null;
        public bool IsHandled { get; private set; }
        public MimeTypeProviderStack MimeTypeProviders { get; } = new();
        internal Task Completion => _completion.Task;

        private static readonly HpackField[] ContinueFields = [new(":status", "100")];
        private static readonly double MillisecondsPerTimestamp = 1000.0 / Stopwatch.Frequency;

        internal Task SendContinueAsync(bool defer = false)
        {
            if (
                Request.HttpMethod == "CONNECT"
                || !Request.HasEntityBody
                || Request.ContentLength64 == 0
                || !HttpExpectations.ContainsContinue(Request.Headers["Expect"])
            )
                return Task.CompletedTask;

            // A server with body policies invites the upload only when a handler reads it.
            if (!defer) return _exchange.SendHeadersAsync(ContinueFields, false, _exchange.CancellationToken);

            ((MultiplexedRequest)Request).DeferContinue(SendDeferredContinueAsync);
            return Task.CompletedTask;
        }

        // Sends a deferred 100 Continue unless a final response has already started.
        private async Task SendDeferredContinueAsync(CancellationToken cancellationToken)
        {
            if (ResponseHeadersSent) return;

            try
            {
                await ((MultiplexedResponse)Response)
                    .SendInformationalAsync(100, [], cancellationToken)
                    .ConfigureAwait(false);
            }

            catch (InvalidOperationException) when (ResponseHeadersSent) { }
        }

        public void SetHandled() => IsHandled = true;

        public string? GetMimeType(string extension) => MimeTypeProviders.GetMimeType(extension);

        public bool TryDetermineCompression(string mimeType, out bool preferCompression) =>
            MimeTypeProviders.TryDetermineCompression(mimeType, out preferCompression);

        public void OnClose(Action<IHttpContext> callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));

            lock (_sync)
            {
                if (_closed) throw new InvalidOperationException("HTTP context has already been closed.");

                (_callbacks ??= new Stack<Action<IHttpContext>>()).Push(callback);
            }
        }

        public void Dispose() => Close();

        public void Close()
        {
            if (BeginClose())
                CloseCoreAsync(CancellationToken)
                    .GetAwaiter()
                    .GetResult();
        }

        internal Task CloseAsync() => BeginClose() ? CloseCoreAsync(CancellationToken) : _completion.Task;

        internal Task AbortAsync() => BeginClose() ? CloseCoreAsync(new CancellationToken(true)) : _completion.Task;

        private bool BeginClose()
        {
            lock (_sync)
            {
                if (_closed) return false;

                _closed = true;
                return true;
            }
        }

        private async Task CloseCoreAsync(CancellationToken token)
        {
            Exception? failure = null;

            try
            {
                PropagateCancellation();

                // A session still open when its handler returns is closed with code 0
                // before its tunnel finishes the stream.
                if (_acceptedWebTransport != null)
                    await _acceptedWebTransport
                        .CloseForContextAsync(token)
                        .ConfigureAwait(false);

                if (_acceptedTunnel != null)
                    await _acceptedTunnel
                        .DisposeOwnedStreamAsync(token)
                        .ConfigureAwait(false);

                else
                    await ((MultiplexedResponse)Response)
                        .CloseAsync(token)
                        .ConfigureAwait(false);
            }

            catch (Exception error)
            {
                failure = error;
                throw;
            }

            finally
            {
                if (failure != null)
                {
                    // Failed capsule validation must not emit a successful FIN, but
                    // the response still has to release its gate and output state.
                    try
                    {
                        await ((MultiplexedResponse)Response)
                            .CloseAsync(new CancellationToken(true))
                            .ConfigureAwait(false);
                    }

                    catch (Exception cleanup) when (ExceptionPolicy.IsRecoverable(cleanup))
                    {
                        if (!ReferenceEquals(cleanup, failure))
                            LogCleanupFailure(cleanup, "Exception thrown while releasing failed tunnel output.");
                    }
                }

                RequestAbortRegistry.Complete(_exchange);
                _acceptedTunnel?.Dispose();
                ((MultiplexedRequest)Request).RetireBodyLimit();
                PropagateCancellation();

                // BeginClose set _closed under _sync after the last registration.
                if (_callbacks != null)
                    foreach (var callback in _callbacks)
                        try
                        {
                            callback(this);
                        }

                        catch (Exception error) when (ExceptionPolicy.IsRecoverable(error))
                        {
                            LogCleanupFailure(error, "Exception thrown by a HTTP context close callback.");
                        }

                _linked?.Dispose();

                if (_replaced != null)
                    foreach (var (Link, _) in _replaced) Link.Dispose();

                if (failure == null) _completion.TrySetResult(true);

                else _completion.TrySetException(failure);
            }
        }

        private void PropagateCancellation()
        {
            // Parent callbacks run in reverse registration order. Closing from a later
            // callback must not dispose a link before it conveys cancellation to
            // application code, including tokens captured before this context closed.
            // Replaced links go first: the current link can follow one of their tokens.
            if (_replaced != null)
                foreach (var (Link, Server) in _replaced) PropagateCancellation(Link, Server);

            PropagateCancellation(_linked, _serverCancellation);
        }

        private void PropagateCancellation(CancellationTokenSource? link, CancellationToken server)
        {
            if (
                link == null
                || (!server.IsCancellationRequested && !_exchange.CancellationToken.IsCancellationRequested)
            ) return;

            try
            {
                link.Cancel();
            }

            catch (Exception error) when (ExceptionPolicy.IsRecoverable(error))
            {
                LogCleanupFailure(error, "Exception thrown by a HTTP context cancellation callback.");
            }
        }

        private void LogCleanupFailure(Exception error, string message)
        {
            // Diagnostic observers must not interrupt remaining cleanup or replace
            // the response failure reported through Completion.
            try
            {
                error.Log("HTTP context", $"[{Id}] {message}");
            }

            catch (Exception diagnostic) when (ExceptionPolicy.IsRecoverable(diagnostic)) { }
        }

        internal bool HasAcceptedTunnel => _acceptedTunnel != null;
        internal bool ResponseHeadersSent => ((MultiplexedResponse)Response).HeadersSent;
        internal long SentBodyBytes => ((MultiplexedResponse)Response).SentBodyBytes;

        internal Task AbortTunnelAsync(Exception cause) => AbortExchangeAsync(cause);

        // Resets the request stream so a committed, incomplete response cannot be
        // mistaken for a complete one. A stream that already ended is left alone.
        internal Task AbortExchangeAsync(Exception cause) =>
            _exchange.CancellationToken.IsCancellationRequested || _exchange.Ended
                ? Task.CompletedTask
                : (_exchange as IMultiplexedTunnelControl
                    ?? throw new NotSupportedException("Tunnel control is unavailable.")).AbortTunnelAsync(
                    cause,
                    false
                );

        public IReadOnlyList<string> RequestedTunnelProtocols =>
            _exchange.Request.Protocol is string protocol ? _tunnelProtocols ??= Array.AsReadOnly([protocol]) : [];

        private bool TunnelProtocolMatches(string? selected) =>
            _exchange.Request.Protocol is string requested
                ? selected != null && HttpUpgradeProtocols.Matches(requested, selected)
                : selected == null;

        public async Task<HttpTunnel> AcceptTunnelAsync(
            string? protocol,
            bool useCapsules = false,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_exchange.Request.Method != "CONNECT" || !TunnelProtocolMatches(protocol))
                throw new InvalidOperationException("Select the requested CONNECT protocol.");

            if (string.Equals(protocol, "websocket", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Use AcceptWebSocketAsync for WebSocket negotiation.");

            if (IsWebTransportRequest)
                throw new InvalidOperationException("Use AcceptWebTransportAsync for WebTransport sessions.");

            if (useCapsules && protocol == null)
                throw new InvalidOperationException("Capsules require a negotiated extension protocol.");

            if (Interlocked.Exchange(ref _webSocketAccepted, 1) != 0)
                throw new InvalidOperationException("A protocol handoff was already accepted.");

            return await AcceptTunnelCoreAsync(protocol, useCapsules, null, cancellationToken).ConfigureAwait(false);
        }

        public bool IsWebTransportRequest => _exchange is IMultiplexedWebTransportExchange { WebTransport: not null };

        public async Task<WebTransportSession> AcceptWebTransportAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = (_exchange as IMultiplexedWebTransportExchange)?.WebTransport
                ?? throw new InvalidOperationException("The request is not a negotiated WebTransport session request.");

            if (Interlocked.Exchange(ref _webSocketAccepted, 1) != 0)
                throw new InvalidOperationException("A protocol handoff was already accepted.");

            var tunnel = await AcceptTunnelCoreAsync(
                _exchange.Request.Protocol,
                false,
                pending,
                cancellationToken
            ).ConfigureAwait(false);
            var datagrams = tunnel.Datagrams
                ?? throw new InvalidOperationException("WebTransport requires negotiated HTTP datagrams.");
            return pending.Accept(tunnel, datagrams);
        }

        // Commits the 2xx response of an accepted tunnel and hands its stream over.
        // A WebTransport session is recorded with its tunnel, so closing the context
        // closes the session before the tunnel ends the stream.
        private async Task<HttpTunnel> AcceptTunnelCoreAsync(
            string? protocol,
            bool useCapsules,
            IWebTransportPendingSession? webTransport,
            CancellationToken cancellationToken
        )
        {
            lock (_sync) if (_closed) throw new ObjectDisposedException(nameof(MultiplexedContext));

            var control = _exchange as IMultiplexedTunnelControl
                ?? throw new NotSupportedException("Tunnel control is unavailable.");
            RequestAbortRegistry.Complete(_exchange);
            Response.StatusCode = 200;

            if (webTransport?.Draft02 == true)
                Response.Headers[Net.Internal.WebTransport.WebTransportProtocol.Draft02ResponseHeader] =
                    Net.Internal.WebTransport.WebTransportProtocol.Draft02ResponseValue;

            try
            {
                ((MultiplexedResponse)Response).BeginTunnel(useCapsules);
            }

            catch (System.IO.InvalidDataException error)
            {
                await control
                    .AbortTunnelAsync(error, true)
                    .ConfigureAwait(false);
                throw;
            }

            await Response.OutputStream
                .FlushAsync(cancellationToken)
                .ConfigureAwait(false);
            var stream = new Http2DuplexStream(_exchange.InputStream, Response.OutputStream);
            var tunnel = new HttpTunnel(
                stream,
                ((MultiplexedResponse)Response).CloseAsync,
                protocol,
                useCapsules,
                error => control.AbortTunnelAsync(error, true)
            );
            tunnel.AttachDatagrams((_exchange as IMultiplexedDatagramExchange)?.CreateDatagramChannel());

            lock (_sync)
            {
                if (_closed)
                {
                    tunnel.Dispose();
                    throw new ObjectDisposedException(nameof(MultiplexedContext));
                }

                _acceptedTunnel = tunnel;
                _acceptedWebTransport = webTransport;
            }

            return tunnel;
        }

        public async Task<IWebSocketContext> AcceptWebSocketAsync(
            IEnumerable<string> requestedProtocols,
            string acceptedProtocol,
            int receiveBufferSize,
            TimeSpan keepAliveInterval,
            CancellationToken cancellationToken
        )
        {
            if (!Request.IsWebSocketRequest || Request.Headers[HttpHeaderNames.SecWebSocketVersion] != "13")
                throw new InvalidOperationException("A WebSocket tunnel requires extended CONNECT and version 13.");

            if (Interlocked.Exchange(ref _webSocketAccepted, 1) != 0)
                throw new InvalidOperationException("WebSocket already accepted.");

            RequestAbortRegistry.Complete(_exchange);
            Response.StatusCode = 200;

            if (!string.IsNullOrEmpty(acceptedProtocol))
                Response.Headers[HttpHeaderNames.SecWebSocketProtocol] = acceptedProtocol;

            // RFC 8441 / RFC 9220 replace the key/accept exchange with :protocol. Headers
            // and cookies still flow through the ordinary response serializer.
            Response.Headers.Remove(HttpHeaderNames.SecWebSocketAccept);
            ((MultiplexedResponse)Response).BeginWebSocket();
            var transport = new Http2DuplexStream(_exchange.InputStream, Response.OutputStream);

            try
            {
                await Response.OutputStream
                    .FlushAsync(cancellationToken)
                    .ConfigureAwait(false);
                var socket = WebSockets.Internal.WebSocket.FromStream(
                    transport,
                    () =>
                    {
                        transport.Dispose();
                        // WebServer still flushes and completes this context after the module returns.
                    }
                );
                socket.StartKeepAlive(keepAliveInterval);
                return new WebSocketContext(
                    this,
                    "13",
                    requestedProtocols,
                    acceptedProtocol,
                    socket,
                    cancellationToken
                );
            }

            catch
            {
                transport.Dispose();
                throw;
            }
        }
    }
}
