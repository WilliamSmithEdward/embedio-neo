using System;
using EmbedIO.Configuration;

namespace EmbedIO
{
    /// <summary>
    /// <para>Settings of opt-in WebTransport over HTTP/3. A handler accepts a session through
    /// <see cref="IWebTransportContext"/>.</para>
    /// <para>The options are locked when the server that uses them is created.</para>
    /// </summary>
    /// <remarks>
    /// <para>WebTransport is served only by the HTTP/3 listener of the .NET 10 asset, in
    /// <see cref="HttpListenerMode.EmbedIOHttp3"/> and <see cref="HttpListenerMode.EmbedIOCombined"/> mode.</para>
    /// <para>The server speaks draft-ietf-webtrans-http3-16 (<c>:protocol webtransport-h3</c>). When
    /// <see cref="AcceptBrowserDraft02"/> is set it also speaks the draft-02 dialect Chromium-based browsers
    /// use, and when <see cref="AcceptBrowserDraft14"/> is set the draft-14 dialect Safari uses; both send
    /// <c>:protocol webtransport</c>, and the client's SETTINGS tell them apart. None of these drafts is a
    /// published RFC.</para>
    /// </remarks>
    public sealed class WebTransportOptions : ConfiguredObject
    {
        internal static readonly TimeSpan MaximumDatagramAge = TimeSpan.FromMinutes(1);
        internal const int MinimumDatagramCongestionFloor = 1200;
        internal const int MaximumDatagramCongestionFloor = 65536;
        private int _maximumSessionsPerConnection = 1;
        private int _maximumIncomingStreamsPerSession = 100;
        private bool _acceptBrowserDraft02 = true;
        private bool _acceptBrowserDraft14 = true;
        private TimeSpan? _datagramMaximumAge;
        private int? _datagramCongestionFloor;

        /// <summary>
        /// Gets or sets how many sessions one HTTP/3 connection may hold at once. The default is 1.
        /// </summary>
        /// <remarks>
        /// More than one session needs session flow control, which draft-16 peers negotiate by both
        /// declaring initial limits; without it a connection holds one session. A request beyond the limit
        /// is answered with 429 before it reaches a handler.
        /// </remarks>
        /// <exception cref="InvalidOperationException">This property is being set, and the options are locked.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 or greater than 64.</exception>
        public int MaximumSessionsPerConnection
        {
            get => _maximumSessionsPerConnection;
            set
            {
                EnsureConfigurationNotLocked();

                if (value < 1 || value > 64) throw new ArgumentOutOfRangeException(nameof(value));

                _maximumSessionsPerConnection = value;
            }
        }

        /// <summary>
        /// Gets or sets how many streams the peer may open in one session, in each direction, before it
        /// must wait for earlier streams to finish. The default is 100.
        /// </summary>
        /// <remarks>
        /// With session flow control the server advertises this limit; otherwise it resets streams beyond it.
        /// QUIC stream limits of the connection still apply.
        /// </remarks>
        /// <exception cref="InvalidOperationException">This property is being set, and the options are locked.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 or greater than 1024.</exception>
        public int MaximumIncomingStreamsPerSession
        {
            get => _maximumIncomingStreamsPerSession;
            set
            {
                EnsureConfigurationNotLocked();

                if (value < 1 || value > 1024) throw new ArgumentOutOfRangeException(nameof(value));

                _maximumIncomingStreamsPerSession = value;
            }
        }

        /// <summary>
        /// Gets or sets whether the server also accepts the draft-02 dialect that current browsers send.
        /// The default is <see langword="true"/>.
        /// </summary>
        /// <remarks>
        /// Draft-02 has no session flow control and no reliable stream reset: a reset stream may lose
        /// the bytes that name its session, so the peer can discard it unannounced.
        /// </remarks>
        /// <exception cref="InvalidOperationException">This property is being set, and the options are locked.</exception>
        public bool AcceptBrowserDraft02
        {
            get => _acceptBrowserDraft02;
            set
            {
                EnsureConfigurationNotLocked();
                _acceptBrowserDraft02 = value;
            }
        }

        /// <summary>
        /// Gets or sets whether the server also accepts the draft-14 dialect that Safari sends.
        /// The default is <see langword="true"/>.
        /// </summary>
        /// <remarks>
        /// Draft-14 sessions work as draft-16 sessions do, with session flow control and reliable stream
        /// reset. The server then advertises <c>SETTINGS_WT_MAX_SESSIONS</c> with
        /// <see cref="MaximumSessionsPerConnection"/>, and a client that sends it, without the draft-16
        /// setting, negotiates this dialect.
        /// </remarks>
        /// <exception cref="InvalidOperationException">This property is being set, and the options are locked.</exception>
        public bool AcceptBrowserDraft14
        {
            get => _acceptBrowserDraft14;
            set
            {
                EnsureConfigurationNotLocked();
                _acceptBrowserDraft14 = value;
            }
        }

        /// <summary>
        /// Gets or sets how long an outbound WebTransport datagram may wait in the QUIC connection's send queue
        /// before it is dropped unsent. The default is <see langword="null"/>, which queues datagrams without
        /// a time limit until they can be sent.
        /// </summary>
        /// <remarks>
        /// Setting a finite maximum age bounds send-queue latency under packet loss and congestion for
        /// real-time traffic such as media frames. Already-transmitted datagrams are unaffected, and reliable
        /// stream and control frames never expire. Setting this property to <see langword="null"/> restores
        /// unlimited queueing.
        /// </remarks>
        /// <exception cref="InvalidOperationException">This property is being set, and the options are locked.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// A non-null value is less than or equal to <see cref="TimeSpan.Zero"/> or greater than one minute.
        /// </exception>
        public TimeSpan? DatagramMaximumAge
        {
            get => _datagramMaximumAge;
            set
            {
                EnsureConfigurationNotLocked();

                if (value is { } age && (age <= TimeSpan.Zero || age > MaximumDatagramAge))
                    throw new ArgumentOutOfRangeException(nameof(value));

                _datagramMaximumAge = value;
            }
        }

        /// <summary>
        /// Gets or sets an opt-in bytes-in-flight floor, in bytes, that lets outbound WebTransport datagrams
        /// continue sending when loss has collapsed the QUIC congestion window and round-trip time shows no
        /// growing bottleneck queue. The default is <see langword="null"/>, which applies standard RFC 9221
        /// congestion control to datagrams.
        /// </summary>
        /// <remarks>
        /// <para>Enabling a floor departs from RFC 9221 section 5.4 and is intended only for low-rate real-time
        /// media flows paired with <see cref="DatagramMaximumAge"/>. Reliable stream and control frames never
        /// use the floor, anti-amplification limits still apply, and bytes in flight never exceed the greater
        /// of the congestion window and this floor.</para>
        /// <para>The floor stays inactive until at least one RTT sample is recorded and turns off automatically
        /// whenever ACK-delay-adjusted smoothed RTT exceeds the baseline minimum by more than the greater of
        /// one quarter of the baseline minimum or 5 ms. A datagram queued behind held stream data still waits,
        /// and a bottleneck queue that already stood during the very first RTT sample cannot be distinguished
        /// from the baseline.</para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">This property is being set, and the options are locked.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// A non-null value is less than 1200 or greater than 65536.
        /// </exception>
        public int? DatagramCongestionFloor
        {
            get => _datagramCongestionFloor;
            set
            {
                EnsureConfigurationNotLocked();

                if (
                    value is { } floor
                    && (floor < MinimumDatagramCongestionFloor || floor > MaximumDatagramCongestionFloor)
                )
                    throw new ArgumentOutOfRangeException(nameof(value));

                _datagramCongestionFloor = value;
            }
        }

        internal void Lock() => LockConfiguration();
    }
}
