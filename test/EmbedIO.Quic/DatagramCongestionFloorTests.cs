using System.Buffers.Binary;

namespace EmbedIO.Quic
{
    // QuicConnectionLimits.DatagramCongestionFloor: while the bytes in flight stay within the
    // floor, a DATAGRAM frame goes out even when the congestion window is full. Stream frames
    // never use it, and in flight never exceeds the larger of the window and the floor.
    internal static class DatagramCongestionFloorTests
    {
        private const int Floor = 16000;

        internal static void Run()
        {
            Action[] cases =
            [
                DatagramsStayWithinWindowWithoutFloor,
                DatagramsPassWindowUpToFloor,
                StreamFramesIgnoreFloor,
                DatagramBehindHeldStreamFrameWaits,
                QueueingDelayFollowsRtt,
                NegativeFloorRefused
            ];

            foreach (var test in cases) test();

            Console.WriteLine("Datagram-congestion-floor cases passed: " + cases.Length);
        }

        // Far more datagrams than the rest of a nearly full window holds: without a floor, those
        // that do not fit wait and the bytes in flight stay within the window.
        private static void DatagramsStayWithinWindowWithoutFloor()
        {
            var (sent, waiting, inFlight, window) = OfferDatagrams(0);
            Check(waiting != 0, "no-floor-some-wait");
            Check(inFlight <= window, "no-floor-within-window");
            Check(sent < 10, "no-floor-few-sent");
        }

        // With a floor the datagrams pass the full window, and the bytes in flight still never
        // pass the floor: the rest wait.
        private static void DatagramsPassWindowUpToFloor()
        {
            var (sent, waiting, inFlight, window) = OfferDatagrams(Floor);
            Check(inFlight > window, "floor-beyond-window");
            Check(inFlight <= Floor, "floor-bound");
            Check(waiting != 0, "floor-rest-wait");
            Check(sent > 10, "floor-many-sent");
        }

        // Queues 60 datagrams on a connection whose stream frames nearly fill its window, then
        // sends for five milliseconds, checking after each turn that in flight stays within the
        // larger of the window and the floor.
        private static (int Sent, int Waiting, long InFlight, double Window) OfferDatagrams(int floor)
        {
            var (connection, now) = Filled(floor);

            using (connection)
            {
                var datagrams = Enumerable
                    .Range(0, 60)
                    .Select(number => connection.QueueApplicationFrame(Datagram(number), false))
                    .ToList();

                for (var turn = 1; turn <= 5; turn++)
                {
                    connection.Tick(now + turn);
                    Check(connection.BytesInFlight <= Math.Max(connection.CongestionWindow, floor), "bound-" + floor + "-" + turn);
                }

                return (
                    datagrams.Count(static datagram => datagram.Transmissions == 1),
                    datagrams.Count(static datagram => datagram.Transmissions == 0),
                    connection.BytesInFlight,
                    connection.CongestionWindow
                );
            }
        }

        private static void StreamFramesIgnoreFloor()
        {
            var (connection, now) = Filled(65536);

            using (connection)
            {
                var stream = connection.QueueApplicationFrame(StreamFrame(), true);
                connection.Tick(now + 1);
                Check(stream.Transmissions == 0, "stream-ignores-floor");
            }
        }

        // The pending queue is sent in order: a datagram behind a stream frame that the window
        // holds back waits with it, so stream data keeps its place.
        private static void DatagramBehindHeldStreamFrameWaits()
        {
            var (connection, now) = Filled(65536);

            using (connection)
            {
                var stream = connection.QueueApplicationFrame(StreamFrame(), true);
                var datagram = connection.QueueApplicationFrame(Datagram(1), false);
                connection.Tick(now + 1);
                Check(stream.Transmissions == 0 && datagram.Transmissions == 0, "held-stream-first");
            }
        }

        // The floor applies only while the smoothed RTT stays near the minimum: queueing at a
        // bottleneck raises it, and the floor stops until the queue drains.
        private static void QueueingDelayFollowsRtt()
        {
            var recovery = new Recovery(static (_, _) => { }) { HandshakeConfirmed = true };
            ulong number = 0;
            var now = 0.0;

            void Sample(double rtt)
            {
                recovery.SentPacket(2, number, 1000, now, new Delivery(2, Wire.Frame(1)), false);
                now += rtt;
                recovery.Acknowledge(2, [(number, number)], 0, now);
                number++;
            }

            Check(!recovery.QueueingDelayLow, "queueing-unknown-before-sample");
            Sample(50);
            Check(recovery.QueueingDelayLow, "queueing-low-at-minimum");

            for (var index = 0; index < 4; index++) Sample(150);

            Check(!recovery.QueueingDelayLow, "queueing-high-after-queue");

            for (var index = 0; index < 40; index++) Sample(50);

            Check(recovery.QueueingDelayLow, "queueing-low-after-drain");
        }

        private static void NegativeFloorRefused()
        {
            try
            {
                new QuicConnectionLimits { DatagramCongestionFloor = -1 }.Validate();
            }

            catch (ArgumentOutOfRangeException)
            {
                return;
            }

            Check(false, "negative-refused");
        }

        // An established connection whose stream frames fill the congestion window, with nothing
        // left queued and nothing acknowledged.
        private static (QuicConnection Connection, double Now) Filled(int floor)
        {
            var (connection, now) = DatagramExpiryTests.Create(0, floor);

            for (var turn = 0; turn < 50 && connection.BytesInFlight + 1300 <= connection.CongestionWindow; turn++)
            {
                var stream = connection.QueueApplicationFrame(StreamFrame(), true);
                connection.Tick(++now);
                Check(stream.Transmissions == 1, "fill-sent");
            }

            Check(connection.BytesInFlight + 1300 > connection.CongestionWindow, "fill-window");
            return (connection, now);
        }

        internal static byte[] Datagram(int number)
        {
            var payload = new byte[160];
            BinaryPrimitives.WriteInt32BigEndian(payload, number);
            return [.. Wire.Frame(0x31, (ulong)payload.Length), .. payload];
        }

        internal static byte[] StreamFrame() => [.. Wire.Frame(0x0a, 3, 1000), .. new byte[1000]];

        private static void Check(bool condition, string name) =>
            QuicFuzzChecks.Require(condition, "datagram-congestion-floor-" + name);
    }
}
