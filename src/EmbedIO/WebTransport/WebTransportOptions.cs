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
        /// Gets or sets how long an unreliable datagram may wait in its connection's send queue before
        /// the connection drops it unsent. The default is <see langword="null"/>: datagrams wait until
        /// they can be sent.
        /// </summary>
        /// <remarks>
        /// <para>Datagrams share the connection's congestion control with its streams. After loss the
        /// congestion window shrinks and a queue of datagrams can build up, so real-time media arrives
        /// later and later. With a maximum age the connection sends only datagrams that are still
        /// current; a datagram older than this is dropped as if the network had lost it.</para>
        /// <para>The age counts from when the connection queues the datagram for sending. It applies to
        /// every connection of the HTTP/3 listener that uses these options.</para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">This property is being set, and the options are locked.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The value is not positive or is greater than one minute.</exception>
        public TimeSpan? DatagramMaximumAge
        {
            get => _datagramMaximumAge;
            set
            {
                EnsureConfigurationNotLocked();

                if (value is { } age && (age <= TimeSpan.Zero || age > TimeSpan.FromMinutes(1)))
                    throw new ArgumentOutOfRangeException(nameof(value));

                _datagramMaximumAge = value;
            }
        }

        /// <summary>
        /// Gets or sets how many bytes may be in flight on a connection while it still sends a datagram that
        /// its congestion window would hold back. The default is <see langword="null"/>: datagrams obey the
        /// congestion controller alone, as RFC 9221 requires.
        /// </summary>
        /// <remarks>
        /// <para>Each loss halves the congestion window, down to two packets. On a path with random loss,
        /// such as Wi-Fi or mobile, the window then stays small although the path is not congested, and
        /// a real-time flow of datagrams falls behind. With a floor, a datagram still goes out while the
        /// bytes in flight, its own packet included, stay within the floor. Stream data never uses it.</para>
        /// <para>The floor applies only while the smoothed round-trip time exceeds the minimum by at most a
        /// quarter of it, or 5 ms. A filling bottleneck queue raises the round-trip time, and datagrams then
        /// obey the window alone; random loss does not. Bytes in flight never exceed the larger of the window
        /// and the floor. A datagram queued behind stream data that the window holds back still waits.</para>
        /// <para>This departs from RFC 9221 section 5.4, which subjects datagrams to the connection's
        /// congestion control. Use it only for low-rate flows such as audio, together with
        /// <see cref="DatagramMaximumAge"/>, and keep it small: a few packets suffice.</para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">This property is being set, and the options are locked.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The value is less than 1,200 or greater than 65,536.</exception>
        public int? DatagramCongestionFloor
        {
            get => _datagramCongestionFloor;
            set
            {
                EnsureConfigurationNotLocked();

                if (value is { } floor && (floor < 1200 || floor > 65536))
                    throw new ArgumentOutOfRangeException(nameof(value));

                _datagramCongestionFloor = value;
            }
        }

        internal void Lock() => LockConfiguration();
    }
}
