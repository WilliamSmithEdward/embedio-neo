namespace EmbedIO.Quic
{
    // Optional maximum age for queued outbound unreliable datagrams (QuicConnectionLimits.DatagramMaximumAgeMilliseconds).
    internal static class DatagramExpiryTests
    {
        private static readonly byte[] Original = [1, 2, 3, 4, 5, 6, 7, 8];
        private static readonly byte[] Client = [9, 10, 11, 12, 13, 14, 15, 16];

        internal static void Run()
        {
            Action[] cases =
            [
                ExpiredDatagramIsDroppedUnsent,
                ExactDeadlineDatagramIsDroppedUnsent,
                NonExpiredDatagramIsSentNormally,
                DatagramWithoutExpiryIsSentAfterLongDelay,
                ExpiredDatagramBehindStreamFrameOmittedFromSharedPacket,
                () => ExpiredDatagramBehindFullCongestionWindowDroppedWhenWindowReopens(false),
                () => ExpiredDatagramBehindFullCongestionWindowDroppedWhenWindowReopens(true),
                ExpiredDatagramInDeferredQueueDroppedDuringPromoteDeferred,
                LimitsValidationRejectsInvalidAgesAndAcceptsZeroOrFinitePositive,
                QueueApplicationFrameStampsExpiresOnlyOnUnreliableDatagramsWhenConfigured,
                AlreadyTransmittedDatagramIsUnaffectedAfterExpiry
            ];

            foreach (var test in cases) test();

            Console.WriteLine("Datagram-expiry cases passed: " + cases.Length);
        }

        private static (QuicConnection Connection, double Now, ulong LargestSent) Create(
            bool share,
            double datagramMaximumAgeMilliseconds = 0
        )
        {
            using var keys = PacketKeys.Initial(Original, false);
            var initial = NativeFuzz.Initial(keys, Original, Client, 0, [1]);
            var connection = new QuicConnection(
                initial,
                static _ => new ConnectionCoreTests.ModelTls(true),
                static (port, _) => new StreamEchoApplication(port),
                limits: new QuicConnectionLimits
                {
                    SharePackets = share,
                    DatagramMaximumAgeMilliseconds = datagramMaximumAgeMilliseconds
                },
                retry: new QuicRetry(Original)
            );
            var warm = connection.Receive(initial, 0);
            warm.AddRange(connection.Tick(100));
            warm.AddRange(connection.Tick(200));
            var largest = Largest(warm);
            connection.Receive(Packet(connection, Wire.Frame(2, largest, 0, 0, largest), 0), 201);
            Check(connection.Phase == ConnectionPhase.Active && connection.Established, "fixture");
            return (connection, 201, largest);
        }

        private static byte[] Packet(QuicConnection connection, ReadOnlySpan<byte> frame, uint number) =>
            ConnectionCoreTests.ApplicationPacket(connection.ServerId, frame, number);

        private static byte[] DatagramFrame(ReadOnlySpan<byte> payload)
        {
            var frame = new byte[1 + Wire.IntegerLength((ulong)payload.Length) + payload.Length];
            frame[0] = 0x31;
            var offset = 1 + Wire.Integer(frame.AsSpan(1), (ulong)payload.Length);
            payload.CopyTo(frame.AsSpan(offset));
            return frame;
        }

        private static byte[] StreamFrame(ulong id, ulong offset, ReadOnlySpan<byte> data, bool fin = false)
        {
            var frame = new byte[1
                + Wire.IntegerLength(id)
                + Wire.IntegerLength(offset)
                + Wire.IntegerLength((ulong)data.Length)
                + data.Length];
            frame[0] = fin ? (byte)0x0f : (byte)0x0e;
            var position = 1 + Wire.Integer(frame.AsSpan(1), id);
            position += Wire.Integer(frame.AsSpan(position), offset);
            position += Wire.Integer(frame.AsSpan(position), (ulong)data.Length);
            data.CopyTo(frame.AsSpan(position));
            return frame;
        }

        private static ulong Largest(IEnumerable<byte[]> output, ulong start = 0)
        {
            var largest = start;

            foreach (var packet in output.Where(static packet => packet[0] < 128))
            {
                using var keys = new PacketKeys(new byte[32]);
                keys.Unprotect(packet, 1 + Client.Length, 0, out var number);
                largest = Math.Max(largest, number);
            }

            return largest;
        }

        private readonly record struct ParsedFrame(ulong Type, byte[] Payload);

        private static List<List<ParsedFrame>> ReadPackets(IEnumerable<byte[]> output)
        {
            var packets = new List<List<ParsedFrame>>();

            foreach (var packet in output.Where(static packet => packet[0] < 128))
            {
                using var keys = new PacketKeys(new byte[32]);
                var plain = keys.Unprotect(packet, 1 + Client.Length, 0, out _);
                packets.Add(ReadFrames(plain));
            }

            return packets;
        }

        private static List<ParsedFrame> ReadFrames(ReadOnlySpan<byte> plain)
        {
            var frames = new List<ParsedFrame>();
            var reader = new WireReader(plain);

            while (reader.Remaining != 0)
            {
                var type = reader.Integer();

                if (type == 0) continue;

                if (type is 1 or 0x1e)
                {
                    frames.Add(new ParsedFrame(type, []));
                }

                else if (type == 2)
                {
                    reader.Integer();
                    reader.Integer();
                    var ranges = reader.Integer();
                    reader.Integer();

                    for (ulong index = 0; index < ranges; index++)
                    {
                        reader.Integer();
                        reader.Integer();
                    }

                    frames.Add(new ParsedFrame(2, []));
                }

                else if (type is >= 8 and <= 15)
                {
                    reader.Integer();

                    if ((type & 4) != 0) reader.Integer();

                    var length = (type & 2) != 0 ? (int)reader.Integer() : reader.Remaining;
                    frames.Add(new ParsedFrame(type, reader.Take(length).ToArray()));
                }

                else if (type is 0x30 or 0x31)
                {
                    var length = type == 0x31 ? (int)reader.Integer() : reader.Remaining;
                    frames.Add(new ParsedFrame(type, reader.Take(length).ToArray()));
                }

                else throw new QuicFuzzFailure("datagram-expiry-unexpected-frame-" + type);
            }

            return frames;
        }

        private static void ExpiredDatagramIsDroppedUnsent()
        {
            var (connection, now, _) = Create(false);

            using (connection)
            {
                var delivery = new Delivery(2, DatagramFrame("stale"u8), reliable: false) { Expires = now + 50 };
                connection.QueueRepeat(delivery, false);
                Check(delivery.Queued, "expired-queued");

                var output = connection.Tick(now + 60);
                Check(output.Count == 0, "expired-no-packet");
                Check(delivery.Transmissions == 0 && !delivery.Queued, "expired-unqueued-unsent");
                Check(connection.ExpiredDatagrams == 1, "expired-counter");
            }
        }

        private static void ExactDeadlineDatagramIsDroppedUnsent()
        {
            var (connection, now, _) = Create(false);

            using (connection)
            {
                var delivery = new Delivery(2, DatagramFrame("boundary"u8), reliable: false) { Expires = now + 50 };
                connection.QueueRepeat(delivery, false);

                var output = connection.Tick(now + 50);
                Check(output.Count == 0, "exact-deadline-no-packet");
                Check(delivery.Transmissions == 0 && !delivery.Queued, "exact-deadline-unsent");
                Check(connection.ExpiredDatagrams == 1, "exact-deadline-counter");
            }
        }

        private static void NonExpiredDatagramIsSentNormally()
        {
            var (connection, now, _) = Create(false);

            using (connection)
            {
                var delivery = new Delivery(2, DatagramFrame("fresh"u8), reliable: false) { Expires = now + 50 };
                connection.QueueRepeat(delivery, false);

                var output = connection.Tick(now + 49);
                Check(output.Count == 1, "non-expired-packet-count");
                Check(delivery.Transmissions == 1 && !delivery.Queued, "non-expired-sent");
                Check(connection.ExpiredDatagrams == 0, "non-expired-counter");

                var packets = ReadPackets(output);
                Check(
                    packets.Count == 1
                        && packets[0].Count == 1
                        && packets[0][0].Type == 0x31
                        && packets[0][0].Payload.AsSpan().SequenceEqual("fresh"u8),
                    "non-expired-payload"
                );
            }
        }

        private static void DatagramWithoutExpiryIsSentAfterLongDelay()
        {
            var (connection, now, _) = Create(false);

            using (connection)
            {
                var delivery = new Delivery(2, DatagramFrame("unbounded"u8), reliable: false);
                connection.QueueRepeat(delivery, false);

                var output = connection.PumpApplications(now + 5000);
                Check(output.Count == 1, "unbounded-packet-count");
                Check(delivery.Transmissions == 1 && !delivery.Queued, "unbounded-sent");
                Check(connection.ExpiredDatagrams == 0, "unbounded-counter");
            }
        }

        private static void ExpiredDatagramBehindStreamFrameOmittedFromSharedPacket()
        {
            var (connection, now, _) = Create(true);

            using (connection)
            {
                // Case 1: stream frame followed solely by an expired datagram.
                var streamOnly = new Delivery(2, StreamFrame(1, 0, "stream-a"u8), reliable: true);
                var expiredOnly = new Delivery(2, DatagramFrame("stale-a"u8), reliable: false) { Expires = now + 20 };
                connection.QueueRepeat(streamOnly, false);
                connection.QueueRepeat(expiredOnly, false);

                var firstOutput = connection.PumpApplications(now + 50);
                var firstPackets = ReadPackets(firstOutput);
                Check(firstPackets.Count == 1, "shared-stream-only-single-packet");
                Check(
                    firstPackets[0].Count == 1
                        && firstPackets[0][0].Type == 0x0e
                        && firstPackets[0][0].Payload.AsSpan().SequenceEqual("stream-a"u8),
                    "shared-stream-sent-without-expired-datagram"
                );
                Check(streamOnly.Transmissions == 1 && !streamOnly.Queued, "shared-stream-state");
                Check(expiredOnly.Transmissions == 0 && !expiredOnly.Queued, "shared-expired-state");
                Check(connection.ExpiredDatagrams == 1, "shared-expired-count-1");

                // Case 2: stream frame, expired datagram, then fresh datagram -> stream and fresh share one packet.
                var streamWithFresh = new Delivery(2, StreamFrame(1, 8, "stream-b"u8), reliable: true);
                var expiredMiddle = new Delivery(2, DatagramFrame("stale-b"u8), reliable: false) { Expires = now + 60 };
                var freshAfter = new Delivery(2, DatagramFrame("fresh-b"u8), reliable: false) { Expires = now + 300 };
                connection.QueueRepeat(streamWithFresh, false);
                connection.QueueRepeat(expiredMiddle, false);
                connection.QueueRepeat(freshAfter, false);

                var secondOutput = connection.PumpApplications(now + 100);
                var secondPackets = ReadPackets(secondOutput);
                Check(secondPackets.Count == 1, "shared-stream-and-fresh-single-packet");
                Check(
                    secondPackets[0].Any(static f => f.Type == 0x0e && f.Payload.AsSpan().SequenceEqual("stream-b"u8))
                        && secondPackets[0].Any(static f => f.Type == 0x31 && f.Payload.AsSpan().SequenceEqual("fresh-b"u8))
                        && !secondPackets[0].Any(static f => f.Type == 0x31 && f.Payload.AsSpan().SequenceEqual("stale-b"u8)),
                    "shared-packet-omits-expired-and-keeps-fresh"
                );
                Check(expiredMiddle.Transmissions == 0 && !expiredMiddle.Queued, "shared-middle-expired-state");
                Check(freshAfter.Transmissions == 1 && !freshAfter.Queued, "shared-fresh-sent");
                Check(connection.ExpiredDatagrams == 2, "shared-expired-count-2");
            }
        }

        private static void ExpiredDatagramBehindFullCongestionWindowDroppedWhenWindowReopens(bool share)
        {
            var (connection, now, largest) = Create(share);

            using (connection)
            {
                // Fill the congestion window with reliable 1000-byte frames until the first frame is blocked.
                var fillerBytes = new byte[1000];
                Array.Fill(fillerBytes, (byte)'x');
                Delivery? blocker = null;

                for (var index = 0; index < 32; index++)
                {
                    var frame = StreamFrame(1, (ulong)(index * fillerBytes.Length), fillerBytes);
                    var delivery = new Delivery(2, frame, reliable: true);
                    connection.QueueRepeat(delivery, false);
                    var sent = connection.PumpApplications(now + 1);
                    largest = Largest(sent, largest);

                    if (delivery.Transmissions == 0)
                    {
                        blocker = delivery;
                        break;
                    }
                }

                Check(blocker != null && blocker.Queued && connection.BytesInFlight >= 10000, "cwnd-full");

                // Queue an expiring datagram behind the congestion-blocked reliable frames.
                var expired = new Delivery(2, DatagramFrame("cwnd-stale"u8), reliable: false) { Expires = now + 50 };
                connection.QueueRepeat(expired, false);
                Check(expired.Queued && expired.Transmissions == 0, "cwnd-expired-queued-behind-window");

                // While still blocked past its expiry, the datagram must not be sent.
                var blockedTick = connection.Tick(now + 80);
                Check(blockedTick.Count == 0 && expired.Transmissions == 0, "cwnd-still-blocked");

                // Queue a fresh datagram after the expired one, then acknowledge all in-flight packets to reopen CWND.
                var fresh = new Delivery(2, DatagramFrame("cwnd-fresh"u8), reliable: false) { Expires = now + 300 };
                connection.QueueRepeat(fresh, false);

                var reopened = connection.Receive(Packet(connection, Wire.Frame(2, largest, 0, 0, largest), 1), now + 100);
                var reopenedPackets = ReadPackets(reopened);

                Check(expired.Transmissions == 0 && !expired.Queued, "cwnd-expired-dropped-on-reopen");
                Check(fresh.Transmissions == 1 && !fresh.Queued, "cwnd-fresh-sent-on-reopen");
                Check(connection.ExpiredDatagrams == 1, "cwnd-expired-counter");
                Check(
                    reopenedPackets.SelectMany(static p => p).Any(
                        static f => f.Type == 0x31 && f.Payload.AsSpan().SequenceEqual("cwnd-fresh"u8)
                    ),
                    "cwnd-fresh-wire-frame"
                );
                Check(
                    !reopenedPackets.SelectMany(static p => p).Any(
                        static f => f.Type == 0x31 && f.Payload.AsSpan().SequenceEqual("cwnd-stale"u8)
                    ),
                    "cwnd-stale-omitted-from-wire"
                );
            }
        }

        private static void ExpiredDatagramInDeferredQueueDroppedDuringPromoteDeferred()
        {
            var (connection, now, _) = Create(false);

            using (connection)
            {
                // Fill the 512-entry ready queue so subsequent frames spill into _deferred.
                var fillers = new Delivery[512];

                for (var index = 0; index < fillers.Length; index++)
                {
                    fillers[index] = new Delivery(2, Wire.Frame(1), reliable: true);
                    connection.QueueRepeat(fillers[index], false);
                }

                var expired = new Delivery(2, DatagramFrame("deferred-stale"u8), reliable: false)
                {
                    Expires = now + 50
                };
                var fresh = new Delivery(2, DatagramFrame("deferred-fresh"u8), reliable: false)
                {
                    Expires = now + 500
                };
                connection.QueueRepeat(expired, false);
                connection.QueueRepeat(fresh, false);
                Check(connection.DeferredDeliveries == 2, "deferred-count-2");

                // Leave fillers[0] live and acknowledge fillers[1..511] so Drain's main loop empties
                // _pending and PromoteDeferred at the end of Drain inspects the deferred queue.
                for (var index = 1; index < fillers.Length; index++) fillers[index].Acknowledged = true;

                var firstDrain = connection.PumpApplications(now + 100);
                Check(firstDrain.Count == 1 && fillers[0].Transmissions == 1, "deferred-head-sent");
                Check(connection.DeferredDeliveries == 0, "deferred-emptied-by-promote");
                Check(expired.Transmissions == 0 && !expired.Queued, "deferred-expired-dropped");
                Check(connection.ExpiredDatagrams == 1, "deferred-expired-counter");
                Check(fresh.Queued && fresh.Transmissions == 0, "deferred-fresh-promoted");

                // A subsequent drain sends the promoted fresh datagram.
                var secondDrain = connection.PumpApplications(now + 101);
                var packets = ReadPackets(secondDrain);
                Check(
                    packets.Count == 1
                        && packets[0].Count == 1
                        && packets[0][0].Type == 0x31
                        && packets[0][0].Payload.AsSpan().SequenceEqual("deferred-fresh"u8),
                    "deferred-fresh-sent"
                );
                Check(fresh.Transmissions == 1 && !fresh.Queued, "deferred-fresh-state");
            }
        }

        private static void LimitsValidationRejectsInvalidAgesAndAcceptsZeroOrFinitePositive()
        {
            foreach (var invalid in new[] { -1.0, -0.001, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                var limits = new QuicConnectionLimits { DatagramMaximumAgeMilliseconds = invalid };
                var threw = false;

                try
                {
                    limits.Validate();
                }

                catch (ArgumentOutOfRangeException)
                {
                    threw = true;
                }

                Check(threw, "limits-validate-rejects-" + invalid);

                using var keys = PacketKeys.Initial(Original, false);
                var initial = NativeFuzz.Initial(keys, Original, Client, 0, [1]);
                var tlsCalled = false;
                var ctorThrew = false;

                try
                {
                    using var _ = new QuicConnection(
                        initial,
                        _ =>
                        {
                            tlsCalled = true;
                            return new ConnectionCoreTests.ModelTls(true);
                        },
                        static (port, _) => new StreamEchoApplication(port),
                        limits: limits
                    );
                }

                catch (ArgumentOutOfRangeException)
                {
                    ctorThrew = true;
                }

                Check(ctorThrew && !tlsCalled, "connection-ctor-rejects-before-tls-" + invalid);
            }

            foreach (var valid in new[] { 0.0, 0.5, 60.0, 60000.0, 120000.0 })
            {
                var limits = new QuicConnectionLimits { DatagramMaximumAgeMilliseconds = valid };
                limits.Validate();
            }
        }

        private static void QueueApplicationFrameStampsExpiresOnlyOnUnreliableDatagramsWhenConfigured()
        {
            var (configured, now, _) = Create(false, datagramMaximumAgeMilliseconds: 60);

            using (configured)
            {
                var datagram = configured.QueueApplicationFrame(DatagramFrame("d"u8), reliable: false);
                var reliable = configured.QueueApplicationFrame(Wire.Frame(1), reliable: true);
                Check(datagram.Expires == now + 60, "configured-stamps-unreliable-datagram");
                Check(reliable.Expires == null, "configured-never-stamps-reliable");
            }

            var (disabled, _, _) = Create(false, datagramMaximumAgeMilliseconds: 0);

            using (disabled)
            {
                var datagram = disabled.QueueApplicationFrame(DatagramFrame("d"u8), reliable: false);
                var reliable = disabled.QueueApplicationFrame(Wire.Frame(1), reliable: true);
                Check(datagram.Expires == null, "disabled-leaves-datagram-unbounded");
                Check(reliable.Expires == null, "disabled-leaves-reliable-unbounded");
            }
        }

        private static void AlreadyTransmittedDatagramIsUnaffectedAfterExpiry()
        {
            var (connection, now, _) = Create(false);

            using (connection)
            {
                var delivery = new Delivery(2, DatagramFrame("sent"u8), reliable: false) { Expires = now + 50 };
                connection.QueueRepeat(delivery, false);

                var output = connection.Tick(now + 10);
                Check(output.Count == 1 && delivery.Transmissions == 1, "already-transmitted-sent");

                // Never acknowledged: advance past expiry and PTO; unreliable datagrams are never retransmitted or expired.
                _ = connection.Tick(now + 2000);
                _ = connection.Tick(now + 6000);
                Check(delivery.Transmissions == 1 && !delivery.Queued, "already-transmitted-never-retransmitted");
                Check(connection.ExpiredDatagrams == 0, "already-transmitted-not-expired");
            }
        }

        private static void Check(bool condition, string name) =>
            QuicFuzzChecks.Require(condition, "datagram-expiry-" + name);
    }
}
