namespace EmbedIO.Quic
{
    // Opt-in datagram congestion floor (QuicConnectionLimits.DatagramCongestionFloor) and RTT queueing gate.
    internal static class DatagramCongestionFloorTests
    {
        private static readonly byte[] Original = [1, 2, 3, 4, 5, 6, 7, 8];
        private static readonly byte[] Client = [9, 10, 11, 12, 13, 14, 15, 16];

        internal static void Run()
        {
            Action[] cases =
            [
                () => WithoutFloorBytesInFlightStayWithinCongestionWindow(false),
                () => WithoutFloorBytesInFlightStayWithinCongestionWindow(true),
                () => WithFloorDatagramsBypassCollapsedWindowUpToFloor(false),
                () => WithFloorDatagramsBypassCollapsedWindowUpToFloor(true),
                SharedPacketFloorRespectsExactFloorCapAndBlocksReliableHitchhike,
                () => ReliableStreamFramesIgnoreFloor(false),
                () => ReliableStreamFramesIgnoreFloor(true),
                () => DatagramQueuedBehindHeldStreamFrameStillWaits(false),
                () => DatagramQueuedBehindHeldStreamFrameStillWaits(true),
                AntiAmplificationStillAppliesWithFloorConfigured,
                QueueingDelayLowTracksBaselineQueueGrowthDrainAndAckDelay,
                LimitsValidationRejectsNegativeFloorAndAcceptsZeroOrPositive,
                QueueApplicationFrameMarksOnlyUnreliableFramesAsDatagram
            ];

            foreach (var test in cases) test();

            Console.WriteLine("Datagram-congestion-floor cases passed: " + cases.Length);
        }

        private static (QuicConnection Connection, double Now, ulong LargestSent, uint ClientPacketNumber) Create(
            bool share,
            int datagramCongestionFloor = 0,
            bool validated = true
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
                    DatagramCongestionFloor = datagramCongestionFloor
                },
                retry: validated ? new QuicRetry(Original) : null
            );
            var warm = connection.Receive(initial, 0);
            var largest = Largest(warm);
            // Acknowledge Initial packet 0 so its 1200-byte padded ACK leaves BytesInFlight.
            connection.Receive(NativeFuzz.Initial(keys, Original, Client, 1, Wire.Frame(2, 0, 0, 0, 0)), 50);
            connection.Receive(Packet(connection, Wire.Frame(2, largest, 0, 0, largest), 0), 50);
            Check(
                connection.Phase == ConnectionPhase.Active && connection.Established && connection.BytesInFlight == 0,
                "fixture-active"
            );
            return (connection, 50, largest, 1);
        }

        // Collapses the connection's congestion window to 2 * MaximumPacket (2400 bytes) via
        // packet-threshold loss while keeping RTT at baseline (50 ms) so QueueingDelayLow is true.
        private static (double Now, ulong LargestSent, uint ClientPacketNumber) CollapseWindowAtLowRtt(
            QuicConnection connection,
            double now,
            ulong largest,
            uint clientPacketNumber
        )
        {
            var payload = new byte[400];
            Array.Fill(payload, (byte)'c');
            var streamOffset = 0UL;

            // Establish a clean 50 ms 1-RTT baseline sample first.
            var baseline = connection.QueueApplicationFrame(StreamFrame(1, streamOffset, payload), reliable: true);
            streamOffset += (ulong)payload.Length;
            var sentBase = connection.PumpApplications(now);
            largest = Largest(sentBase, largest);
            now += 50;
            connection.Receive(Packet(connection, Wire.Frame(2, largest, 0, 0, 0), clientPacketNumber++), now);
            Check(baseline.Acknowledged && connection.QueueingDelayLow, "collapse-baseline-low-rtt");

            // Halve the congestion window repeatedly until it hits the 2400-byte minimum.
            for (var round = 0; round < 6 && connection.CongestionWindow > 2400; round++)
            {
                var first = largest + 1;

                for (var packet = 0; packet < 4; packet++)
                {
                    connection.QueueApplicationFrame(StreamFrame(1, streamOffset, payload), reliable: true);
                    streamOffset += (ulong)payload.Length;
                    var outPackets = connection.PumpApplications(now);
                    largest = Largest(outPackets, largest);
                    now += 1;
                }

                // Acknowledge only the 4th packet (first + 3) at +50 ms so the first packet is
                // declared lost by packet threshold (number + 3 <= largest) and CWND halves.
                now += 50;
                var lossOut = connection.Receive(
                    Packet(connection, Wire.Frame(2, largest, 0, 0, 0), clientPacketNumber++),
                    now
                );
                largest = Largest(lossOut, largest);

                // Drain any remaining retransmissions and acknowledge everything so BytesInFlight returns to 0.
                var retransmit = connection.PumpApplications(now);
                largest = Largest(retransmit, largest);
                now += 50;
                connection.Receive(
                    Packet(connection, Wire.Frame(2, largest, 0, 0, largest - first), clientPacketNumber++),
                    now
                );
            }

            Check(
                connection.CongestionWindow <= 2400 && connection.BytesInFlight == 0 && connection.QueueingDelayLow,
                "collapse-reached-minimum-cwnd"
            );
            return (now, largest, clientPacketNumber);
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

        private static void WithoutFloorBytesInFlightStayWithinCongestionWindow(bool share)
        {
            var (connection, now, largest, clientPn) = Create(share, datagramCongestionFloor: 0);

            using (connection)
            {
                (now, largest, clientPn) = CollapseWindowAtLowRtt(connection, now, largest, clientPn);
                var cwnd = connection.CongestionWindow;
                var datagramPayload = new byte[644];
                Array.Fill(datagramPayload, (byte)'a');
                var deliveries = new List<Delivery>();

                for (var index = 0; index < 8; index++)
                {
                    deliveries.Add(connection.QueueApplicationFrame(DatagramFrame(datagramPayload), reliable: false));
                    _ = connection.PumpApplications(now);
                    Check(connection.BytesInFlight <= cwnd, "no-floor-within-cwnd-" + index);
                }

                Check(deliveries.Any(static d => d.Queued && d.Transmissions == 0), "no-floor-blocks-excess");
            }
        }

        private static void WithFloorDatagramsBypassCollapsedWindowUpToFloor(bool share)
        {
            const int floor = 4096;
            var (connection, now, largest, clientPn) = Create(share, datagramCongestionFloor: floor);

            using (connection)
            {
                (now, largest, clientPn) = CollapseWindowAtLowRtt(connection, now, largest, clientPn);
                var cwnd = connection.CongestionWindow;
                var datagramPayload = new byte[644];
                Array.Fill(datagramPayload, (byte)'f');
                var deliveries = new List<Delivery>();
                long peakInFlight = 0;

                for (var index = 0; index < 10; index++)
                {
                    deliveries.Add(connection.QueueApplicationFrame(DatagramFrame(datagramPayload), reliable: false));
                    var sent = connection.PumpApplications(now);
                    largest = Largest(sent, largest);
                    peakInFlight = Math.Max(peakInFlight, connection.BytesInFlight);
                    Check(connection.BytesInFlight <= floor, "floor-never-exceeded-" + index);
                }

                Check(peakInFlight > cwnd, "floor-bypassed-collapsed-cwnd");
                Check(peakInFlight <= floor, "floor-peak-bounded");
                Check(deliveries.Count(static d => d.Transmissions == 1) >= 5, "floor-sent-multiple-past-cwnd");
                Check(deliveries.Any(static d => d.Queued && d.Transmissions == 0), "floor-holds-beyond-cap");

                // Acknowledging outstanding packets lets the remaining queued datagrams drain.
                now += 50;
                var drained = connection.Receive(
                    Packet(connection, Wire.Frame(2, largest, 0, 0, largest), clientPn),
                    now
                );
                Check(drained.Count > 0 && connection.BytesInFlight <= floor, "floor-drains-after-ack");
            }
        }

        private static void SharedPacketFloorRespectsExactFloorCapAndBlocksReliableHitchhike()
        {
            const int floor = 3000;
            var (connection, now, largest, clientPn) = Create(share: true, datagramCongestionFloor: floor);

            using (connection)
            {
                (now, largest, clientPn) = CollapseWindowAtLowRtt(connection, now, largest, clientPn);

                // Fill CWND to ~2100 bytes with reliable frames (inside 2400 CWND).
                var filler = new byte[1000];
                Array.Fill(filler, (byte)'r');
                var f1 = connection.QueueApplicationFrame(StreamFrame(1, 50000, filler), reliable: true);
                _ = connection.PumpApplications(now);
                var f2 = connection.QueueApplicationFrame(StreamFrame(1, 51000, filler), reliable: true);
                _ = connection.PumpApplications(now);
                Check(
                    f1.Transmissions == 1
                        && f2.Transmissions == 1
                        && connection.BytesInFlight > 2000
                        && connection.BytesInFlight <= 2400,
                    "shared-floor-cwnd-nearly-full"
                );

                // Queue a 400-byte datagram followed by a 300-byte reliable stream frame.
                // CWND cannot fit either (~430 B pushes past 2400), while floor (3000) fits only the datagram.
                var d1 = connection.QueueApplicationFrame(DatagramFrame(new byte[400]), reliable: false);
                var s1 = connection.QueueApplicationFrame(StreamFrame(1, 52000, new byte[300]), reliable: true);
                var out1 = connection.PumpApplications(now);
                Check(out1.Count == 1, "shared-floor-sends-only-datagram-packet");
                Check(d1.Transmissions == 1 && !d1.Queued, "shared-floor-datagram-sent");
                Check(s1.Transmissions == 0 && s1.Queued, "shared-floor-reliable-did-not-hitchhike");
                Check(connection.BytesInFlight <= floor, "shared-floor-within-cap");

                // Also verify two small datagrams coalescing in Join never push BytesInFlight past floor.
                var (c2, n2, l2, pn2) = Create(share: true, datagramCongestionFloor: floor);

                using (c2)
                {
                    (n2, l2, pn2) = CollapseWindowAtLowRtt(c2, n2, l2, pn2);
                    c2.QueueApplicationFrame(StreamFrame(1, 50000, filler), reliable: true);
                    _ = c2.PumpApplications(n2);
                    c2.QueueApplicationFrame(StreamFrame(1, 51000, filler), reliable: true);
                    _ = c2.PumpApplications(n2);

                    // Remaining floor room is ~900 bytes. Queue two 500-byte datagrams at once.
                    var da = c2.QueueApplicationFrame(DatagramFrame(new byte[500]), reliable: false);
                    var db = c2.QueueApplicationFrame(DatagramFrame(new byte[500]), reliable: false);
                    _ = c2.PumpApplications(n2);
                    Check(da.Transmissions == 1 && !da.Queued, "shared-floor-first-datagram-sent");
                    Check(db.Transmissions == 0 && db.Queued, "shared-floor-second-datagram-held");
                    Check(c2.BytesInFlight <= floor, "shared-floor-coalesce-bounded");
                }
            }
        }

        private static void ReliableStreamFramesIgnoreFloor(bool share)
        {
            const int floor = 8192;
            var (connection, now, largest, clientPn) = Create(share, datagramCongestionFloor: floor);

            using (connection)
            {
                (now, largest, clientPn) = CollapseWindowAtLowRtt(connection, now, largest, clientPn);

                // Occupy CWND so another 1000-byte reliable frame cannot fit inside CWND (2400),
                // even though BytesInFlight (~2100) is far below floor (8192) and QueueingDelayLow is true.
                var chunk = new byte[1000];
                Array.Fill(chunk, (byte)'s');
                var s1 = connection.QueueApplicationFrame(StreamFrame(1, 60000, chunk), reliable: true);
                _ = connection.PumpApplications(now);
                var s2 = connection.QueueApplicationFrame(StreamFrame(1, 61000, chunk), reliable: true);
                _ = connection.PumpApplications(now);
                var s3 = connection.QueueApplicationFrame(StreamFrame(1, 62000, chunk), reliable: true);
                var out3 = connection.PumpApplications(now);

                Check(s1.Transmissions == 1 && s2.Transmissions == 1, "reliable-filled-cwnd");
                Check(out3.Count == 0 && s3.Transmissions == 0 && s3.Queued, "reliable-ignores-floor");
                Check(connection.BytesInFlight <= connection.CongestionWindow, "reliable-within-cwnd");
            }
        }

        private static void DatagramQueuedBehindHeldStreamFrameStillWaits(bool share)
        {
            const int floor = 8192;
            var (connection, now, largest, clientPn) = Create(share, datagramCongestionFloor: floor);

            using (connection)
            {
                (now, largest, clientPn) = CollapseWindowAtLowRtt(connection, now, largest, clientPn);

                var chunk = new byte[1000];
                connection.QueueApplicationFrame(StreamFrame(1, 70000, chunk), reliable: true);
                var o1 = connection.PumpApplications(now);
                largest = Largest(o1, largest);
                connection.QueueApplicationFrame(StreamFrame(1, 71000, chunk), reliable: true);
                var o2 = connection.PumpApplications(now);
                largest = Largest(o2, largest);

                // Queue a reliable STREAM frame (blocked by CWND), then a DATAGRAM behind it.
                var heldStream = connection.QueueApplicationFrame(StreamFrame(1, 72000, chunk), reliable: true);
                var trailingDatagram = connection.QueueApplicationFrame(DatagramFrame(new byte[300]), reliable: false);
                var blocked = connection.PumpApplications(now);

                Check(blocked.Count == 0, "hol-nothing-sent");
                Check(heldStream.Transmissions == 0 && heldStream.Queued, "hol-stream-held");
                Check(trailingDatagram.Transmissions == 0 && trailingDatagram.Queued, "hol-datagram-waits-behind-stream");

                // Once ACKs free the congestion window, both the stream frame and trailing datagram send.
                now += 50;
                var released = connection.Receive(
                    Packet(connection, Wire.Frame(2, largest, 0, 0, largest), clientPn),
                    now
                );
                Check(released.Count > 0, "hol-released-after-ack");
                Check(heldStream.Transmissions == 1 && trailingDatagram.Transmissions == 1, "hol-both-sent-after-ack");
            }
        }

        private static void AntiAmplificationStillAppliesWithFloorConfigured()
        {
            // Unvalidated address (retry: null): SentBytes cannot exceed 3 * ReceivedBytes.
            var (connection, now, largest, _) = Create(share: false, datagramCongestionFloor: 65536, validated: false);

            using (connection)
            {
                Check(connection.QueueingDelayLow, "anti-amp-low-rtt");
                var payload = new byte[644];
                Array.Fill(payload, (byte)'u');

                for (var index = 0; index < 16; index++)
                {
                    connection.QueueApplicationFrame(DatagramFrame(payload), reliable: false);
                    _ = connection.PumpApplications(now);
                    Check(
                        connection.SentBytes <= connection.ReceivedBytes * 3,
                        "anti-amp-bound-held-" + index
                    );
                }

                Check(
                    connection.BytesInFlight < 65536 && connection.SentBytes <= connection.ReceivedBytes * 3,
                    "anti-amp-stopped-before-floor"
                );
            }
        }

        private static void QueueingDelayLowTracksBaselineQueueGrowthDrainAndAckDelay()
        {
            // 1. Before any sample, QueueingDelayLow must be false.
            var recovery = new Recovery(static (_, _) => { }) { HandshakeConfirmed = true, MaximumAckDelay = 25 };
            Check(!recovery.QueueingDelayLow, "rtt-gate-false-before-sample");

            // 2. Baseline sample (50 ms, 0 ms ACK delay) -> true.
            ulong pn = 0;
            SendAndAck(recovery, ref pn, sentAt: 0, ackAt: 50, delay: 0);
            Check(recovery.QueueingDelayLow, "rtt-gate-true-at-baseline");

            // 3. Queueing raises RTT to 85 ms (threshold is 50 + max(50/4, 5) = 62.5 ms) -> becomes false.
            var t = 100.0;

            for (var i = 0; i < 15; i++)
            {
                SendAndAck(recovery, ref pn, sentAt: t, ackAt: t + 85, delay: 0);
                t += 100;
            }

            Check(!recovery.QueueingDelayLow, "rtt-gate-false-during-queueing");

            // 4. Queue drains back to 50 ms -> becomes true again.
            for (var i = 0; i < 20; i++)
            {
                SendAndAck(recovery, ref pn, sentAt: t, ackAt: t + 50, delay: 0);
                t += 100;
            }

            Check(recovery.QueueingDelayLow, "rtt-gate-true-after-drain");

            // 5. Nonzero-ACK-delay regression: 50 ms propagation + 25 ms ACK delay => 75 ms raw min.
            // Adding 30 ms real queueing => 105 ms raw, 80 ms ACK-delay-adjusted.
            // Must compare consistent RTT units and turn QueueingDelayLow FALSE (not mask queueing
            // behind the 75 ms raw minimum's 93.75 ms threshold).
            var delayed = new Recovery(static (_, _) => { }) { HandshakeConfirmed = true, MaximumAckDelay = 25 };
            ulong dpn = 0;
            SendAndAck(delayed, ref dpn, sentAt: 0, ackAt: 75, delay: 25);
            Check(delayed.QueueingDelayLow, "rtt-gate-delayed-ack-baseline-true");

            var dt = 100.0;

            for (var i = 0; i < 25; i++)
            {
                SendAndAck(delayed, ref dpn, sentAt: dt, ackAt: dt + 105, delay: 25);
                dt += 120;
            }

            Check(!delayed.QueueingDelayLow, "rtt-gate-delayed-ack-detects-30ms-queue");

            // Draining back to 50 ms propagation + 25 ms ACK delay restores QueueingDelayLow.
            for (var i = 0; i < 25; i++)
            {
                SendAndAck(delayed, ref dpn, sentAt: dt, ackAt: dt + 75, delay: 25);
                dt += 120;
            }

            Check(delayed.QueueingDelayLow, "rtt-gate-delayed-ack-restores-after-drain");

            // 6. Short RTT (4 ms) uses the 5 ms excess floor (threshold 9 ms).
            var lan = new Recovery(static (_, _) => { }) { HandshakeConfirmed = true, MaximumAckDelay = 25 };
            ulong lpn = 0;
            SendAndAck(lan, ref lpn, sentAt: 0, ackAt: 4, delay: 0);
            Check(lan.QueueingDelayLow, "rtt-gate-lan-baseline");

            for (var i = 0; i < 20; i++) SendAndAck(lan, ref lpn, sentAt: 10 + i * 20, ackAt: 17 + i * 20, delay: 0);

            Check(lan.QueueingDelayLow, "rtt-gate-lan-5ms-floor-allows-7ms");

            for (var i = 0; i < 25; i++) SendAndAck(lan, ref lpn, sentAt: 500 + i * 20, ackAt: 515 + i * 20, delay: 0);

            Check(!lan.QueueingDelayLow, "rtt-gate-lan-15ms-trips-gate");

            // 7. ChangePath resets the RTT gate to false until a new sample arrives.
            lan.ChangePath(2000);
            Check(!lan.QueueingDelayLow, "rtt-gate-reset-on-change-path");
            SendAndAck(lan, ref lpn, sentAt: 2010, ackAt: 2030, delay: 0);
            Check(lan.QueueingDelayLow, "rtt-gate-resumes-after-new-path-sample");

            // 8. Over-reported ack_delay >= elapsed does not poison the baseline or produce NaN.
            var bogus = new Recovery(static (_, _) => { }) { HandshakeConfirmed = true, MaximumAckDelay = 25 };
            ulong bpn = 0;
            SendAndAck(bogus, ref bpn, sentAt: 0, ackAt: 10, delay: 25);
            Check(bogus.QueueingDelayLow, "rtt-gate-overreported-delay-safe");
            SendAndAck(bogus, ref bpn, sentAt: 50, ackAt: 60, delay: 0);
            Check(bogus.QueueingDelayLow, "rtt-gate-overreported-delay-no-poison");
        }

        private static void SendAndAck(Recovery recovery, ref ulong number, double sentAt, double ackAt, double delay)
        {
            var packetNumber = number++;
            var delivery = new Delivery(2, DatagramFrame("rtt"u8), reliable: false);
            recovery.SentPacket(2, packetNumber, 200, sentAt, delivery, padded: false);
            recovery.Acknowledge(2, [(packetNumber, packetNumber)], delay, ackAt);
        }

        private static void LimitsValidationRejectsNegativeFloorAndAcceptsZeroOrPositive()
        {
            foreach (var invalid in new[] { -1, -1200, int.MinValue })
            {
                var limits = new QuicConnectionLimits { DatagramCongestionFloor = invalid };
                RejectOutOfRange(limits.Validate, "limits-validate-" + invalid);

                using var keys = PacketKeys.Initial(Original, false);
                var initial = NativeFuzz.Initial(keys, Original, Client, 0, [1]);
                var tlsCalled = false;
                RejectOutOfRange(
                    () => _ = new QuicConnection(
                        initial,
                        _ =>
                        {
                            tlsCalled = true;
                            return new ConnectionCoreTests.ModelTls(true);
                        },
                        static (port, _) => new StreamEchoApplication(port),
                        limits: limits
                    ),
                    "ctor-validate-" + invalid
                );
                Check(!tlsCalled, "ctor-validate-before-tls-" + invalid);
            }

            foreach (var valid in new[] { 0, 1200, 8192, 65536 })
            {
                var limits = new QuicConnectionLimits { DatagramCongestionFloor = valid };
                limits.Validate();
            }
        }

        private static void QueueApplicationFrameMarksOnlyUnreliableFramesAsDatagram()
        {
            var (connection, _, _, _) = Create(false, datagramCongestionFloor: 8192);

            using (connection)
            {
                var reliable = connection.QueueApplicationFrame(StreamFrame(1, 0, "stream"u8), reliable: true);
                var datagram = connection.QueueApplicationFrame(DatagramFrame("dgram"u8), reliable: false);
                Check(!reliable.Datagram && reliable.Reliable, "reliable-not-datagram");
                Check(datagram.Datagram && !datagram.Reliable, "unreliable-is-datagram");
            }
        }

        private static void RejectOutOfRange(Action action, string name)
        {
            try
            {
                action();
            }

            catch (ArgumentOutOfRangeException)
            {
                return;
            }

            throw new QuicFuzzFailure("datagram-floor-expected-out-of-range-" + name);
        }

        private static void Check(bool condition, string name) =>
            QuicFuzzChecks.Require(condition, "datagram-floor-" + name);
    }
}
