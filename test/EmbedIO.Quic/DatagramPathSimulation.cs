using System.Buffers.Binary;

namespace EmbedIO.Quic
{
    // Reproducible measurements for QuicConnectionLimits.DatagramCongestionFloor. Real server
    // connections send through a simulated path: one bottleneck with a drop-tail buffer, a
    // propagation delay and random loss on the way to the client, the same delay and loss on
    // the way back. A model client unprotects each packet, notes the audio datagrams it carries
    // and acknowledges every second packet, or 25 ms after the first one it has not, the
    // default maximum ACK delay that Chromium also uses. An audio connection queues a 644-byte
    // datagram every 20 ms, 20 ms of 16 kHz 16-bit PCM and a sequence number, with a 60 ms
    // maximum age, with and without a floor of 8,192 bytes.
    //
    // random-loss: a fast path with 5 % random loss; the floor should keep the audio current.
    // shared-bottleneck: a 1 Mbit/s bottleneck with 1 % loss, shared with a second connection
    //   sending bulk stream data; the floor should not take its bandwidth.
    // overloaded-bottleneck: a 200 kbit/s bottleneck below the audio's own rate; the floor
    //   should not fill the bottleneck's buffer further.
    internal static class DatagramPathSimulation
    {
        private const double Start = 201;
        private const double Duration = 20000;
        private const int FrameInterval = 20;
        private const double MaximumAge = 60;
        private const double PlayoutDeadline = 150;
        private const int Floor = 8192;
        private const int AudioPayload = 644;
        private const double MaximumAckDelay = 25;
        private static readonly byte[] Marker = [0xa5, 0x5a, 0xc3, 0x3c];

        internal static void Run()
        {
            foreach (var loss in (double[])[0.02, 0.05])
            {
                var randomLoss = Compare("random-loss-" + loss * 100 + "%", new PathModel(1250, 1 << 20, 25, loss), false);
                Check(randomLoss.Floor.LatencyP95 < randomLoss.Plain.LatencyP95, "random-loss-p95");
            }

            var shared = Compare("shared-bottleneck", new PathModel(125, 32768, 25, 0.01), true);
            Check(shared.Floor.BulkKilobitsPerSecond >= shared.Plain.BulkKilobitsPerSecond * 0.95, "shared-bulk-goodput");

            var overloaded = Compare("overloaded-bottleneck", new PathModel(25, 16384, 25, 0), false);
            Check(overloaded.Floor.MaximumBacklog <= Math.Max(overloaded.Plain.MaximumBacklog, Floor + 1500), "overloaded-backlog");

            var shallow = Compare("overloaded-shallow-bottleneck", new PathModel(25, 4096, 25, 0), false);
            Check(shallow.Floor.QueueDrops <= shallow.Plain.QueueDrops * 1.1, "shallow-queue-drops");
        }

        // Five seeds each, without and with the floor; the seeds are the same for both.
        private static (Summary Plain, Summary Floor) Compare(string name, PathModel path, bool bulk)
        {
            var seeds = Enumerable.Range(0, 5).Select(static index => 1729 + 1000 * index).ToArray();
            var plain = new Summary(seeds.Select(seed => Simulate(path, 0, bulk, seed)).ToArray());
            var floor = new Summary(seeds.Select(seed => Simulate(path, Floor, bulk, seed)).ToArray());
            Console.WriteLine(FormattableString.Invariant($"{name} without floor: {plain}"));
            Console.WriteLine(FormattableString.Invariant($"{name} with floor {Floor}: {floor}"));
            return (plain, floor);
        }

        private static Outcome Simulate(PathModel path, int floor, bool bulk, int seed)
        {
            var random = new Random(seed);
            var arrivals = new PriorityQueue<Arrival, (double Time, long Order)>();
            var order = 0L;
            var linkFree = Start;
            var outcome = new Outcome();
            var queuedAt = new List<double>();
            var arrivedAt = new Dictionary<int, double>();
            var audio = new Flow(DatagramExpiryTests.Create(MaximumAge, floor).Connection, true);
            var flows = new List<Flow> { audio };
            var bulkFrames = new List<Delivery>();

            if (bulk) flows.Add(new Flow(DatagramExpiryTests.Create(0).Connection, false));

            void Down(Flow flow, List<byte[]> packets, double now)
            {
                foreach (var packet in packets)
                {
                    outcome.Packets++;

                    if (random.NextDouble() < path.Loss)
                    {
                        outcome.RandomDrops++;
                        continue;
                    }

                    var backlog = Math.Max(0, linkFree - now) * path.BytesPerMillisecond;

                    if (backlog + packet.Length > path.BufferBytes)
                    {
                        outcome.QueueDrops++;
                        continue;
                    }

                    outcome.MaximumBacklog = Math.Max(outcome.MaximumBacklog, backlog + packet.Length);
                    linkFree = Math.Max(linkFree, now) + packet.Length / path.BytesPerMillisecond;
                    arrivals.Enqueue(new Arrival(flow, packet, true), (linkFree + path.DelayMilliseconds, order++));
                }
            }

            void Acknowledge(Flow flow, double now)
            {
                var packet = ConnectionCoreTests.ApplicationPacket(flow.Connection.ServerId, flow.Acknowledgment(now), flow.NextNumber++);
                flow.Unacknowledged = 0;

                if (random.NextDouble() < path.Loss) return;

                arrivals.Enqueue(new Arrival(flow, packet, false), (now + path.DelayMilliseconds, order++));
            }

            for (var now = Start; now < Start + Duration; now++)
            {
                while (arrivals.TryPeek(out var arrival, out var at) && at.Time <= now)
                {
                    arrivals.Dequeue();
                    var flow = arrival.Flow;

                    if (!arrival.ToClient)
                    {
                        Down(flow, flow.Connection.Receive(arrival.Packet, at.Time), at.Time);
                        continue;
                    }

                    var payload = flow.Receive(arrival.Packet, at.Time);

                    if (flow.Audio)
                        foreach (var number in Datagrams(payload))
                            arrivedAt.TryAdd(number, at.Time);

                    if (flow.Unacknowledged++ == 0) flow.FirstUnacknowledged = at.Time;

                    if (flow.Unacknowledged >= 2) Acknowledge(flow, at.Time);
                }

                if ((now - Start) % FrameInterval == 0)
                {
                    audio.Connection.QueueApplicationFrame(Datagram(queuedAt.Count), false);
                    queuedAt.Add(now);
                }

                if (bulk)
                {
                    bulkFrames.RemoveAll(static frame => frame.Transmissions != 0);

                    while (bulkFrames.Count < 8)
                    {
                        var frame = flows[1].Connection.QueueApplicationFrame(DatagramCongestionFloorTests.StreamFrame(), true);
                        bulkFrames.Add(frame);
                        outcome.BulkFrames.Add(frame);
                    }
                }

                foreach (var flow in flows)
                {
                    Down(flow, flow.Connection.Tick(now), now);

                    if (flow.Unacknowledged != 0 && now - flow.FirstUnacknowledged >= MaximumAckDelay) Acknowledge(flow, now);
                }
            }

            foreach (var flow in flows) Check(flow.Connection.Phase == ConnectionPhase.Active, "connection-active");

            var latencies = arrivedAt
                .Select(pair => pair.Value - queuedAt[pair.Key])
                .Order()
                .ToArray();
            outcome.Frames = queuedAt.Count;
            outcome.Arrived = latencies.Length;
            outcome.OnTime = latencies.Count(static latency => latency <= PlayoutDeadline);
            outcome.LatencyP50 = Percentile(latencies, 0.5);
            outcome.LatencyP95 = Percentile(latencies, 0.95);

            foreach (var flow in flows) flow.Dispose();

            return outcome;
        }

        private static double Percentile(double[] sorted, double fraction) =>
            sorted.Length == 0 ? double.NaN : sorted[(int)Math.Min(sorted.Length - 1, Math.Floor(fraction * sorted.Length))];

        private static byte[] Datagram(int number)
        {
            var payload = new byte[AudioPayload];
            Marker.CopyTo(payload, 0);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(Marker.Length), number);
            return [.. Wire.Frame(0x31, (ulong)payload.Length), .. payload];
        }

        // The audio datagrams a decrypted payload carries, found by their marker.
        private static IEnumerable<int> Datagrams(byte[] payload)
        {
            for (var index = 0; index + Marker.Length + 4 <= payload.Length; index++)
                if (payload.AsSpan(index, Marker.Length).SequenceEqual(Marker))
                    yield return BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(index + Marker.Length));
        }

        private static void Check(bool condition, string name) =>
            QuicFuzzChecks.Require(condition, "datagram-path-" + name);

        // A bottleneck of BytesPerMillisecond with a drop-tail buffer of BufferBytes, then
        // DelayMilliseconds of propagation; Loss drops packets at random before the bottleneck and
        // acknowledgments on their way back.
        private sealed record PathModel(double BytesPerMillisecond, int BufferBytes, double DelayMilliseconds, double Loss);

        private sealed record Arrival(Flow Flow, byte[] Packet, bool ToClient);

        private sealed class Outcome
        {
            internal int Frames { get; set; }
            internal int Arrived { get; set; }
            internal int OnTime { get; set; }
            internal double LatencyP50 { get; set; }
            internal double LatencyP95 { get; set; }
            internal int Packets { get; set; }
            internal int RandomDrops { get; set; }
            internal int QueueDrops { get; set; }
            internal double MaximumBacklog { get; set; }
            internal List<Delivery> BulkFrames { get; } = [];

            internal double BulkKilobitsPerSecond =>
                BulkFrames.Count(static frame => frame.Acknowledged) * 1000 * 8 / Duration;

            public override string ToString() =>
                FormattableString.Invariant(
                    $"audio on time {OnTime}/{Frames} ({100.0 * OnTime / Frames:F1} %), arrived {Arrived}, latency p50 {LatencyP50:F0} ms p95 {LatencyP95:F0} ms; bulk {BulkKilobitsPerSecond:F0} kbit/s; packets {Packets}, random drops {RandomDrops}, queue drops {QueueDrops}, largest backlog {MaximumBacklog:F0} B"
                );
        }

        // The mean of each measure over the seeds, and the largest backlog of any.
        private sealed class Summary(Outcome[] outcomes)
        {
            internal double OnTimePercent { get; } = outcomes.Average(static outcome => 100.0 * outcome.OnTime / outcome.Frames);
            internal double LatencyP50 { get; } = outcomes.Average(static outcome => outcome.LatencyP50);
            internal double LatencyP95 { get; } = outcomes.Average(static outcome => outcome.LatencyP95);
            internal double BulkKilobitsPerSecond { get; } = outcomes.Average(static outcome => outcome.BulkKilobitsPerSecond);
            internal double QueueDrops { get; } = outcomes.Average(static outcome => outcome.QueueDrops);
            internal double MaximumBacklog { get; } = outcomes.Max(static outcome => outcome.MaximumBacklog);

            public override string ToString() =>
                FormattableString.Invariant(
                    $"audio on time {OnTimePercent:F1} %, latency p50 {LatencyP50:F0} ms p95 {LatencyP95:F0} ms; bulk {BulkKilobitsPerSecond:F0} kbit/s; queue drops {QueueDrops:F1}, largest backlog {MaximumBacklog:F0} B"
                );
        }

        // One server connection and the model client that receives and acknowledges its packets.
        private sealed class Flow(QuicConnection connection, bool audio) : IDisposable
        {
            private readonly PacketKeys _keys = new(new byte[32]);
            private readonly SortedSet<ulong> _received = [];
            private double _largestReceivedAt;

            internal QuicConnection Connection { get; } = connection;
            internal bool Audio { get; } = audio;
            internal uint NextNumber { get; set; } = 1;
            internal int Unacknowledged { get; set; }
            internal double FirstUnacknowledged { get; set; }

            internal byte[] Receive(byte[] packet, double now)
            {
                var payload = _keys.Unprotect(packet, 1 + DatagramExpiryTests.Client.Length, _received.Count == 0 ? 0 : _received.Max, out var number);
                if (_received.Count == 0 || number > _received.Max) _largestReceivedAt = now;

                _received.Add(number);

                while (_received.Count > 4096) _received.Remove(_received.Min);

                return payload;
            }

            // An ACK frame for the latest 32 ranges of received packet numbers. Its ACK Delay, in
            // units of 8 microseconds (the default exponent of 3), is the time since the largest
            // arrived, as a real client reports it.
            internal byte[] Acknowledgment(double now)
            {
                var ranges = new List<(ulong High, ulong Low)>();

                foreach (var number in _received.Reverse())
                {
                    if (ranges.Count != 0 && ranges[^1].Low == number + 1)
                        ranges[^1] = (ranges[^1].High, number);

                    else if (ranges.Count == 32)
                        break;

                    else
                        ranges.Add((number, number));
                }

                var delay = (ulong)((now - _largestReceivedAt) * 1000 / 8);
                var values = new List<ulong> { 2, ranges[0].High, delay, (ulong)(ranges.Count - 1), ranges[0].High - ranges[0].Low };

                for (var index = 1; index < ranges.Count; index++)
                {
                    values.Add(ranges[index - 1].Low - ranges[index].High - 2);
                    values.Add(ranges[index].High - ranges[index].Low);
                }

                return Wire.Frame([.. values]);
            }

            public void Dispose()
            {
                _keys.Dispose();
                Connection.Dispose();
            }
        }
    }
}
