using System.Buffers.Binary;
using System.Globalization;

namespace EmbedIO.Quic
{
    // Deterministic multi-seed path simulation comparing standard RFC 9221 datagram congestion
    // control (floor = 0) against an opt-in 8,192-byte floor with the RTT queueing gate across:
    //   1. Random loss (2% and 5%) on a 10 Mbit/s path (no bottleneck queue)
    //   2. Shared 1 Mbit/s bottleneck with a real bulk STREAM connection (1% random loss),
    //      measuring unique delivered application bytes with MAX_DATA / MAX_STREAM_DATA flow control
    //   3. Overloaded 200 kbit/s link with 16 KiB and 4 KiB drop-tail buffers (pure congestion)
    internal static class DatagramPathSimulationTests
    {
        private static readonly int[] Seeds = [1729, 2718, 3141, 4669, 6174];
        private const int AudioPayloadBytes = 644;
        private const double AudioIntervalMs = 20.0;
        private const double DatagramMaxAgeMs = 60.0;
        private const int ConfiguredFloorBytes = 8192;
        private const double OneWayPropagationMs = 25.0;
        private const double DelayedAckMs = 20.0;
        private const double SimulationDurationMs = 10000.0;
        private const double WarmupEndMs = 300.0;
        private const double ServerTickMs = 5.0;

        internal static void Run()
        {
            var loss2Off = RunAcrossSeeds(seed => RunAudioScenario(seed, 10_000_000, 65536, 0.02, 0));
            var loss2On = RunAcrossSeeds(seed => RunAudioScenario(seed, 10_000_000, 65536, 0.02, ConfiguredFloorBytes));
            Check(loss2On.AudioP95Ms < loss2Off.AudioP95Ms, "random-loss-2pct-lower-p95");

            var loss5Off = RunAcrossSeeds(seed => RunAudioScenario(seed, 10_000_000, 65536, 0.05, 0));
            var loss5On = RunAcrossSeeds(seed => RunAudioScenario(seed, 10_000_000, 65536, 0.05, ConfiguredFloorBytes));
            Check(loss5On.AudioP95Ms < loss5Off.AudioP95Ms, "random-loss-5pct-lower-p95");

            var sharedOff = RunAcrossSeeds(seed => RunSharedBottleneckScenario(seed, 0));
            var sharedOn = RunAcrossSeeds(seed => RunSharedBottleneckScenario(seed, ConfiguredFloorBytes));
            Check(sharedOff.BulkGoodputKbps > 200.0, "shared-bottleneck-bulk-active");
            Check(sharedOn.BulkGoodputKbps >= sharedOff.BulkGoodputKbps * 0.95, "shared-bottleneck-bulk-fairness-95pct");

            var overload16Off = RunAcrossSeeds(seed => RunAudioScenario(seed, 200_000, 16384, 0.0, 0));
            var overload16On = RunAcrossSeeds(seed => RunAudioScenario(seed, 200_000, 16384, 0.0, ConfiguredFloorBytes));
            Check(overload16Off.QueueDrops > 0, "overload-16k-triggered-drops");
            Check(overload16On.MeanBacklogBytes <= overload16Off.MeanBacklogBytes * 1.05 + 1200, "overload-16k-backlog");
            Check(overload16On.QueueDrops <= overload16Off.QueueDrops * 1.10 + 1, "overload-16k-drops");

            var overload4Off = RunAcrossSeeds(seed => RunAudioScenario(seed, 200_000, 4096, 0.0, 0));
            var overload4On = RunAcrossSeeds(seed => RunAudioScenario(seed, 200_000, 4096, 0.0, ConfiguredFloorBytes));
            Check(overload4Off.QueueDrops > 0, "overload-4k-triggered-drops");
            Check(overload4On.MeanBacklogBytes <= overload4Off.MeanBacklogBytes * 1.05 + 1200, "overload-4k-backlog");
            Check(overload4On.QueueDrops <= overload4Off.QueueDrops * 1.10 + 1, "overload-4k-drops");

            Console.WriteLine(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Datagram-path-simulation passed (5 seeds): loss2 p95 {0:F1}->{1:F1}ms; loss5 p95 {2:F1}->{3:F1}ms; shared1M bulk {4:F1}->{5:F1}kbit/s (audio p95 {6:F1}->{7:F1}ms); overload200k-16k drops {8:F1}->{9:F1} backlog {10:F0}->{11:F0}B; overload200k-4k drops {12:F1}->{13:F1} backlog {14:F0}->{15:F0}B",
                    loss2Off.AudioP95Ms,
                    loss2On.AudioP95Ms,
                    loss5Off.AudioP95Ms,
                    loss5On.AudioP95Ms,
                    sharedOff.BulkGoodputKbps,
                    sharedOn.BulkGoodputKbps,
                    sharedOff.AudioP95Ms,
                    sharedOn.AudioP95Ms,
                    overload16Off.QueueDrops,
                    overload16On.QueueDrops,
                    overload16Off.MeanBacklogBytes,
                    overload16On.MeanBacklogBytes,
                    overload4Off.QueueDrops,
                    overload4On.QueueDrops,
                    overload4Off.MeanBacklogBytes,
                    overload4On.MeanBacklogBytes
                )
            );
        }

        private readonly record struct ScenarioMetrics(
            double AudioP95Ms,
            double AudioMedianMs,
            double DeliveredFraction,
            double BulkGoodputKbps,
            double QueueDrops,
            double MeanBacklogBytes
        );

        private static ScenarioMetrics RunAcrossSeeds(Func<int, ScenarioMetrics> run)
        {
            double p95 = 0;
            double median = 0;
            double delivered = 0;
            double bulk = 0;
            double drops = 0;
            double backlog = 0;

            foreach (var seed in Seeds)
            {
                var result = run(seed);
                p95 += result.AudioP95Ms;
                median += result.AudioMedianMs;
                delivered += result.DeliveredFraction;
                bulk += result.BulkGoodputKbps;
                drops += result.QueueDrops;
                backlog += result.MeanBacklogBytes;
            }

            var count = Seeds.Length;
            return new ScenarioMetrics(
                p95 / count,
                median / count,
                delivered / count,
                bulk / count,
                drops / count,
                backlog / count
            );
        }

        private static ScenarioMetrics RunAudioScenario(
            int seed,
            double bitsPerSecond,
            int bufferBytes,
            double randomLoss,
            int floorBytes
        )
        {
            var simulator = new Simulator(seed, bitsPerSecond, bufferBytes, randomLoss);
            using var audio = new SimulatedEndpoint(
                simulator,
                idSeed: 1,
                floorBytes: floorBytes,
                datagramMaxAgeMs: DatagramMaxAgeMs,
                isBulk: false
            );
            simulator.Run(audio, bulk: null);
            return simulator.Metrics(audio, bulk: null);
        }

        private static ScenarioMetrics RunSharedBottleneckScenario(int seed, int floorBytes)
        {
            var simulator = new Simulator(seed, bitsPerSecond: 1_000_000, bufferBytes: 32768, randomLoss: 0.01);
            using var audio = new SimulatedEndpoint(
                simulator,
                idSeed: 1,
                floorBytes: floorBytes,
                datagramMaxAgeMs: DatagramMaxAgeMs,
                isBulk: false
            );
            using var bulk = new SimulatedEndpoint(
                simulator,
                idSeed: 2,
                floorBytes: 0,
                datagramMaxAgeMs: 0,
                isBulk: true
            );
            simulator.Run(audio, bulk);
            return simulator.Metrics(audio, bulk);
        }

        private sealed class BulkSenderApplication(StreamOperations operations) : StreamApplication
        {
            private static readonly byte[] Chunk = CreateChunk();
            private ulong? _streamId;

            private static byte[] CreateChunk()
            {
                var bytes = new byte[4096];
                Array.Fill(bytes, (byte)'B');
                return bytes;
            }

            internal void Pump()
            {
                _streamId ??= operations.Open(true);

                if (_streamId is not { } id) return;

                while (operations.TryWrite(id, Chunk, false)) { }
            }

            internal override void Stream(ulong id, byte[] bytes, bool fin) { }

            internal override void Reset(ulong id, ulong error, ulong reliableSize) { }

            internal override void ReceiveDatagram(byte[] bytes) { }

            internal override bool CanRetire(ulong id) => true;

            internal override void Retire(ulong id) { }

            public override void Dispose() { }
        }

        private sealed class UniqueStreamReceiver
        {
            private readonly List<(ulong Start, ulong End)> _outOfOrder = [];

            internal ulong ContiguousDelivered { get; private set; }
            internal ulong UniqueBytesReceived { get; private set; }

            internal void Add(ulong offset, int length)
            {
                if (length <= 0) return;

                var start = offset;
                var end = offset + (ulong)length;

                if (end <= ContiguousDelivered) return;

                if (start < ContiguousDelivered) start = ContiguousDelivered;

                // Subtract overlap against existing out-of-order ranges and merge.
                var insertAt = 0;

                while (insertAt < _outOfOrder.Count && _outOfOrder[insertAt].End < start) insertAt++;

                var cursor = start;
                var mergedStart = start;
                var mergedEnd = end;
                var removeCount = 0;

                for (var index = insertAt; index < _outOfOrder.Count; index++)
                {
                    var range = _outOfOrder[index];

                    if (range.Start > end) break;

                    if (range.Start > cursor) UniqueBytesReceived += range.Start - cursor;

                    if (range.End > cursor) cursor = range.End;

                    if (range.Start < mergedStart) mergedStart = range.Start;

                    if (range.End > mergedEnd) mergedEnd = range.End;

                    removeCount++;
                }

                if (end > cursor) UniqueBytesReceived += end - cursor;

                if (removeCount > 0) _outOfOrder.RemoveRange(insertAt, removeCount);

                _outOfOrder.Insert(insertAt, (mergedStart, mergedEnd));

                while (_outOfOrder.Count != 0 && _outOfOrder[0].Start <= ContiguousDelivered)
                {
                    if (_outOfOrder[0].End > ContiguousDelivered) ContiguousDelivered = _outOfOrder[0].End;

                    _outOfOrder.RemoveAt(0);
                }
            }
        }

        private sealed class SimulatedEndpoint : IDisposable
        {
            private const ulong InitialConnWindow = 1048576;
            private const ulong InitialStreamWindow = 65536;
            private const ulong RefillThreshold = 32768;

            private readonly Simulator _simulator;
            private readonly byte[] _clientId;
            private readonly PacketNumberWindow _received = new();
            private readonly UniqueStreamReceiver _streamReceiver = new();
            private readonly bool _isBulk;
            private readonly BulkSenderApplication? _bulkApp;

            private uint _clientPacketNumber;
            private ulong _largestSeen;
            private bool _hasLargest;
            private double _largestReceivedAt;
            private int _unackedEliciting;
            private int _ackTimerGeneration;
            private bool _ackTimerScheduled;
            private ulong _grantedConnData = InitialConnWindow;
            private ulong _grantedStreamData = InitialStreamWindow;
            private ulong _bulkStreamId = 3;
            private ulong _bulkBytesAtWarmup;
            private int _audioSent;
            private readonly List<double> _audioLatencies = [];

            internal QuicConnection Connection { get; }
            internal int AudioSent => _audioSent;
            internal IReadOnlyList<double> AudioLatencies => _audioLatencies;
            internal ulong MeasuredBulkBytes => _streamReceiver.UniqueBytesReceived - _bulkBytesAtWarmup;

            internal SimulatedEndpoint(
                Simulator simulator,
                byte idSeed,
                int floorBytes,
                double datagramMaxAgeMs,
                bool isBulk
            )
            {
                _simulator = simulator;
                _isBulk = isBulk;
                var original = new byte[] { idSeed, 2, 3, 4, 5, 6, 7, 8 };
                _clientId = [9, 10, 11, 12, 13, 14, 15, 16];

                using var extra = new MemoryStream();
                Wire.Parameter(extra, 0x20, 1200);
                var extraBytes = extra.ToArray();

                using var initialKeys = PacketKeys.Initial(original, false);
                var initial = NativeFuzz.Initial(initialKeys, original, _clientId, 0, [1]);
                BulkSenderApplication? createdBulk = null;
                Connection = new QuicConnection(
                    initial,
                    _ => new ConnectionCoreTests.ModelTls(true) { ExtraParameters = extraBytes },
                    (port, _) =>
                    {
                        if (!isBulk) return new StreamEchoApplication(port);

                        createdBulk = new BulkSenderApplication(port);
                        return createdBulk;
                    },
                    limits: new QuicConnectionLimits
                    {
                        SharePackets = true,
                        DatagramMaximumAgeMilliseconds = datagramMaxAgeMs,
                        DatagramCongestionFloor = floorBytes
                    },
                    retry: new QuicRetry(original)
                );

                // Clean handshake and baseline 50 ms RTT sample before measurement starts.
                var warm = Connection.Receive(initial, 0);
                _bulkApp = createdBulk;

                foreach (var packet in warm.Where(static p => p[0] < 128))
                {
                    using var keys = new PacketKeys(new byte[32]);
                    keys.Unprotect(packet, 1 + _clientId.Length, 0, out var number);
                    _received.Add(number);
                    _largestSeen = Math.Max(_largestSeen, number);
                    _hasLargest = true;
                }

                // Deliver an initial ACK for both Initial packet 0 and 1-RTT HANDSHAKE_DONE at 50 ms
                // (50 ms baseline RTT, 0 ms ACK delay) so BytesInFlight returns cleanly to 0.
                _ = Connection.Receive(NativeFuzz.Initial(initialKeys, original, _clientId, 1, Wire.Frame(2, 0, 0, 0, 0)), 50);
                var ack = _received.AckFrame(0);
                var ackOut = Connection.Receive(ClientPacket(ack), 50);

                foreach (var packet in ackOut.Where(static p => p[0] < 128))
                {
                    using var keys = new PacketKeys(new byte[32]);
                    keys.Unprotect(packet, 1 + _clientId.Length, 0, out var number);
                    _received.Add(number);
                    _largestSeen = Math.Max(_largestSeen, number);
                }

                // Follow with a clean 1-RTT probe exchange at t = 100..150 ms so the server's
                // baseline RTT and QueueingDelayLow reflect the 50 ms propagation delay.
                var probeOut = Connection.QueueApplicationFrame(DatagramFrame(new byte[64]), reliable: false);
                var probePackets = Connection.PumpApplications(100);

                foreach (var packet in probePackets.Where(static p => p[0] < 128))
                {
                    using var keys = new PacketKeys(new byte[32]);
                    keys.Unprotect(packet, 1 + _clientId.Length, 0, out var number);
                    _received.Add(number);
                    _largestSeen = Math.Max(_largestSeen, number);
                }

                _ = Connection.Receive(ClientPacket(_received.AckFrame(0)), 150);
                Check(
                    probeOut.Acknowledged && Connection.Phase == ConnectionPhase.Active && Connection.QueueingDelayLow,
                    "sim-endpoint-warm"
                );
            }

            internal void SnapshotWarmup() => _bulkBytesAtWarmup = _streamReceiver.UniqueBytesReceived;

            internal void ProduceAudio(double now)
            {
                if (_isBulk) return;

                var payload = new byte[AudioPayloadBytes];
                BinaryPrimitives.WriteDoubleLittleEndian(payload, now);
                Connection.QueueApplicationFrame(DatagramFrame(payload), reliable: false);

                if (now >= WarmupEndMs) _audioSent++;

                Transmit(Connection.PumpApplications(now), now);
            }

            internal void PumpBulk(double now)
            {
                if (!_isBulk || _bulkApp == null) return;

                _bulkApp.Pump();
                Transmit(Connection.PumpApplications(now), now);
            }

            internal void TickServer(double now)
            {
                if (_isBulk) _bulkApp?.Pump();

                Transmit(Connection.Tick(now), now);
            }

            internal void OnServerPacketArrivedAtPeer(byte[] packet, double now)
            {
                if (packet[0] >= 128) return;

                using var keys = new PacketKeys(new byte[32]);
                var plain = keys.Unprotect(packet, 1 + _clientId.Length, 0, out var number);
                var expected = _hasLargest ? _largestSeen + 1 : 0;
                var added = _received.Add(number);
                var outOfOrder = _hasLargest && number != expected;

                if (!_hasLargest || number > _largestSeen)
                {
                    _hasLargest = true;
                    _largestSeen = number;
                    _largestReceivedAt = now;
                }

                var eliciting = ParsePeerFrames(plain, now);

                if (!added || !eliciting) return;

                _unackedEliciting++;

                if (_unackedEliciting >= 2 || outOfOrder)
                {
                    SendPeerAck(now);
                }

                else if (!_ackTimerScheduled)
                {
                    _ackTimerScheduled = true;
                    var generation = ++_ackTimerGeneration;
                    _simulator.Schedule(
                        now + DelayedAckMs,
                        () =>
                        {
                            if (_ackTimerScheduled && _ackTimerGeneration == generation) SendPeerAck(_simulator.Now);
                        }
                    );
                }
            }

            internal void OnClientPacketArrivedAtServer(byte[] packet, double now)
            {
                if (_isBulk) _bulkApp?.Pump();

                var output = Connection.Receive(packet, now);

                if (_isBulk)
                {
                    _bulkApp?.Pump();
                    output.AddRange(Connection.PumpApplications(now));
                }

                Transmit(output, now);
            }

            private void SendPeerAck(double now)
            {
                _ackTimerScheduled = false;
                _ackTimerGeneration++;
                _unackedEliciting = 0;
                var delayUnits = (ulong)Math.Max(0, (now - _largestReceivedAt) * 1000.0) >> 3;
                using var payload = new MemoryStream();
                payload.Write(_received.AckFrame(delayUnits));

                if (_isBulk)
                {
                    var delivered = _streamReceiver.ContiguousDelivered;

                    if (delivered + InitialConnWindow >= _grantedConnData + RefillThreshold)
                    {
                        _grantedConnData = delivered + InitialConnWindow;
                        payload.Write(Wire.Frame(0x10, _grantedConnData));
                    }

                    if (delivered + InitialStreamWindow >= _grantedStreamData + RefillThreshold)
                    {
                        _grantedStreamData = delivered + InitialStreamWindow;
                        payload.Write(Wire.Frame(0x11, _bulkStreamId, _grantedStreamData));
                    }
                }

                _simulator.SendToServer(this, ClientPacket(payload.ToArray()), now);
            }

            private bool ParsePeerFrames(ReadOnlySpan<byte> plain, double now)
            {
                var reader = new WireReader(plain);
                var eliciting = false;

                while (reader.Remaining != 0)
                {
                    var type = reader.Integer();

                    if (type == 0) continue;

                    if (type == 1 || type == 0x1e)
                    {
                        eliciting = true;
                    }

                    else if (type == 2)
                    {
                        reader.Integer();
                        reader.Integer();
                        var count = reader.Integer();
                        reader.Integer();

                        for (ulong i = 0; i < count; i++)
                        {
                            reader.Integer();
                            reader.Integer();
                        }
                    }

                    else if (type is >= 8 and <= 15)
                    {
                        eliciting = true;
                        var streamId = reader.Integer();
                        var offset = (type & 4) != 0 ? reader.Integer() : 0;
                        var length = (type & 2) != 0 ? (int)reader.Integer() : reader.Remaining;
                        _ = reader.Take(length);

                        if (_isBulk)
                        {
                            _bulkStreamId = streamId;
                            _streamReceiver.Add(offset, length);
                        }
                    }

                    else if (type is 0x30 or 0x31)
                    {
                        eliciting = true;
                        var length = type == 0x31 ? (int)reader.Integer() : reader.Remaining;
                        var bytes = reader.Take(length);

                        if (!_isBulk && bytes.Length >= 8)
                        {
                            var created = BinaryPrimitives.ReadDoubleLittleEndian(bytes);

                            if (created >= WarmupEndMs) _audioLatencies.Add(now - created);
                        }
                    }

                    else if (type == 0x10 || type == 0x12 || type == 0x13 || type == 0x14)
                    {
                        eliciting = true;
                        reader.Integer();
                    }

                    else if (type == 0x11 || type == 0x15)
                    {
                        eliciting = true;
                        reader.Integer();
                        reader.Integer();
                    }

                    else if (type == 0x18)
                    {
                        eliciting = true;
                        reader.Integer();
                        reader.Integer();
                        var cidLen = reader.Byte();
                        reader.Take(cidLen);
                        reader.Take(16);
                    }

                    else
                    {
                        throw new QuicFuzzFailure(
                            "sim-unexpected-frame-" + type.ToString(CultureInfo.InvariantCulture)
                        );
                    }
                }

                return eliciting;
            }

            private void Transmit(List<byte[]> packets, double now)
            {
                foreach (var packet in packets) _simulator.SendThroughBottleneck(this, packet, now);
            }

            private byte[] ClientPacket(ReadOnlySpan<byte> frame) =>
                ConnectionCoreTests.ApplicationPacket(Connection.ServerId, frame, _clientPacketNumber++);

            private static byte[] DatagramFrame(ReadOnlySpan<byte> payload)
            {
                var frame = new byte[1 + Wire.IntegerLength((ulong)payload.Length) + payload.Length];
                frame[0] = 0x31;
                var offset = 1 + Wire.Integer(frame.AsSpan(1), (ulong)payload.Length);
                payload.CopyTo(frame.AsSpan(offset));
                return frame;
            }

            public void Dispose() => Connection.Dispose();
        }

        private sealed class Simulator(int seed, double bitsPerSecond, int bufferBytes, double randomLoss)
        {
            private readonly Random _random = new(seed);
            private readonly double _bytesPerMs = bitsPerSecond / 8000.0;
            private readonly PriorityQueue<Action, (double Time, long Order)> _events = new();
            private readonly Queue<(double Finish, int Size)> _queue = new();
            private long _order;
            private double _linkBusyUntil;
            private int _queuedBytes;
            private double _lastSampleTime = WarmupEndMs;
            private double _backlogArea;
            private int _queueDrops;

            internal double Now { get; private set; }

            internal void Schedule(double time, Action action) => _events.Enqueue(action, (time, _order++));

            private void DrainQueue(double now)
            {
                if (now > _lastSampleTime)
                {
                    var from = Math.Max(_lastSampleTime, WarmupEndMs);

                    if (now > from)
                    {
                        // Integrate queue occupancy over [from, now].
                        var cursor = from;

                        while (_queue.Count != 0 && _queue.Peek().Finish <= now)
                        {
                            var head = _queue.Dequeue();

                            if (head.Finish > cursor)
                            {
                                _backlogArea += _queuedBytes * (head.Finish - cursor);
                                cursor = head.Finish;
                            }

                            _queuedBytes -= head.Size;
                        }

                        if (now > cursor) _backlogArea += _queuedBytes * (now - cursor);
                    }

                    _lastSampleTime = Math.Max(_lastSampleTime, now);
                }

                else
                {
                    while (_queue.Count != 0 && _queue.Peek().Finish <= now) _queuedBytes -= _queue.Dequeue().Size;
                }
            }

            internal void SendThroughBottleneck(SimulatedEndpoint endpoint, byte[] packet, double now)
            {
                DrainQueue(now);

                if (_queuedBytes + packet.Length > bufferBytes)
                {
                    if (now >= WarmupEndMs) _queueDrops++;

                    return;
                }

                var start = Math.Max(now, _linkBusyUntil);
                var finish = start + packet.Length / _bytesPerMs;
                _linkBusyUntil = finish;
                _queue.Enqueue((finish, packet.Length));
                _queuedBytes += packet.Length;

                if (now >= WarmupEndMs && randomLoss > 0 && _random.NextDouble() < randomLoss) return;

                Schedule(finish + OneWayPropagationMs, () => endpoint.OnServerPacketArrivedAtPeer(packet, Now));
            }

            internal void SendToServer(SimulatedEndpoint endpoint, byte[] packet, double now)
            {
                if (now >= WarmupEndMs && randomLoss > 0 && _random.NextDouble() < randomLoss) return;

                Schedule(now + OneWayPropagationMs, () => endpoint.OnClientPacketArrivedAtServer(packet, Now));
            }

            internal void Run(SimulatedEndpoint audio, SimulatedEndpoint? bulk)
            {
                var end = WarmupEndMs + SimulationDurationMs;

                Schedule(
                    WarmupEndMs,
                    () =>
                    {
                        audio.SnapshotWarmup();
                        bulk?.SnapshotWarmup();
                    }
                );

                // Schedule audio datagrams every 20 ms across warmup + measurement window.
                for (var t = WarmupEndMs; t < end; t += AudioIntervalMs)
                {
                    var sendAt = t;
                    Schedule(sendAt, () => audio.ProduceAudio(Now));
                }

                if (bulk != null) Schedule(WarmupEndMs, () => bulk.PumpBulk(Now));

                // Server timer ticks every 5 ms for loss/PTO detection and bulk pumping.
                for (var t = WarmupEndMs + ServerTickMs; t <= end + 200; t += ServerTickMs)
                    Schedule(
                        t,
                        () =>
                        {
                            audio.TickServer(Now);
                            bulk?.TickServer(Now);
                        }
                    );

                while (_events.TryDequeue(out var action, out var key))
                {
                    if (key.Time > end + 200) break;

                    Now = key.Time;
                    action();
                }

                DrainQueue(end);
            }

            internal ScenarioMetrics Metrics(SimulatedEndpoint audio, SimulatedEndpoint? bulk)
            {
                var latencies = audio.AudioLatencies.ToArray();
                Array.Sort(latencies);
                Check(latencies.Length > 0, "sim-delivered-audio-datagrams");
                var median = Percentile(latencies, 0.50);
                var p95 = Percentile(latencies, 0.95);
                var deliveredFraction = audio.AudioSent == 0 ? 0 : (double)latencies.Length / audio.AudioSent;
                var bulkKbps = bulk == null ? 0 : bulk.MeasuredBulkBytes * 8.0 / SimulationDurationMs;
                var meanBacklog = _backlogArea / SimulationDurationMs;
                return new ScenarioMetrics(p95, median, deliveredFraction, bulkKbps, _queueDrops, meanBacklog);
            }

            private static double Percentile(double[] sorted, double p)
            {
                var index = (int)Math.Ceiling(p * sorted.Length) - 1;
                return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
            }
        }

        private static void Check(bool condition, string name) =>
            QuicFuzzChecks.Require(condition, "datagram-path-sim-" + name);
    }
}
