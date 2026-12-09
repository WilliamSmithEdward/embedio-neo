using System;

namespace EmbedIO.Quic
{
    internal sealed record QuicConnectionLimits
    {
        internal int InboundBidirectionalStreams { get; init; } = 16;
        internal int InboundUnidirectionalStreams { get; init; } = 16;
        internal int IdleTimeoutMilliseconds { get; init; } = 10000;

        // Frames share packets, 1-RTT acknowledgments wait briefly for a packet to share, and
        // stream credit goes out with other frames. The listener binding turns this on. Off, as
        // the engine's packet-level tests expect, every frame has its own packet and is sent as
        // soon as it is queued.
        internal bool SharePackets { get; init; }

        // Zero keeps an unreliable datagram queued until it can be sent. A positive age drops it
        // unsent once it has waited longer, since real-time payloads expire.
        internal double DatagramMaximumAgeMilliseconds { get; init; }

        // Zero leaves datagrams to the congestion controller alone. A positive floor also lets a
        // datagram out while no more than this many bytes are in flight, so a low-rate real-time
        // flow keeps going after random loss collapses the window, as long as the RTT shows no
        // queue. It departs from RFC 9221 section 5.4 and is therefore opt-in.
        internal int DatagramCongestionFloor { get; init; }

        internal void Validate()
        {
            ArgumentOutOfRangeException.ThrowIfNegative(DatagramMaximumAgeMilliseconds);
            ArgumentOutOfRangeException.ThrowIfNegative(DatagramCongestionFloor);
            ArgumentOutOfRangeException.ThrowIfLessThan(InboundBidirectionalStreams, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(InboundBidirectionalStreams, 1024);
            ArgumentOutOfRangeException.ThrowIfLessThan(InboundUnidirectionalStreams, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(InboundUnidirectionalStreams, 1024);
            ArgumentOutOfRangeException.ThrowIfLessThan(IdleTimeoutMilliseconds, 1);
        }
    }
}
