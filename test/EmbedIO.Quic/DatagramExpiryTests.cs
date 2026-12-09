namespace EmbedIO.Quic
{
    // QuicConnectionLimits.DatagramMaximumAgeMilliseconds: an unreliable datagram that is still
    // queued when it expires is dropped unsent, alone or behind a frame whose packet it would share.
    internal static class DatagramExpiryTests
    {
        private static readonly byte[] Original = [1, 2, 3, 4, 5, 6, 7, 8];
        private static readonly byte[] Client = [9, 10, 11, 12, 13, 14, 15, 16];

        internal static void Run()
        {
            Action[] cases =
            [
                ExpiredDatagramDropped,
                ExpiredAtExactDeadlineDropped,
                CurrentDatagramSent,
                DatagramWithoutAgeSent,
                ExpiredDatagramLeftOutOfSharedPacket,
                ExpiredUnderCongestionWindowDroppedWhileCurrentSent,
                ExpiredDeferredDatagramDroppedOnPromotion,
                LimitsRejectInvalidDatagramMaximumAge,
                () => AgeStampedOnDatagrams(50),
                () => AgeStampedOnDatagrams(0)
            ];

            foreach (var test in cases) test();

            Console.WriteLine("Datagram-expiry cases passed: " + cases.Length);
        }

        private static void ExpiredDatagramDropped()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var datagram = Datagram(now + 10);
                connection.QueueRepeat(datagram, false);
                connection.Tick(now + 20);
                Check(
                    datagram.Transmissions == 0 && !datagram.Queued && connection.ExpiredDatagrams == 1,
                    "expired-dropped"
                );
            }
        }

        private static void ExpiredAtExactDeadlineDropped()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var datagram = Datagram(now + 10);
                connection.QueueRepeat(datagram, false);
                connection.Tick(now + 10);
                Check(
                    datagram.Transmissions == 0 && !datagram.Queued && connection.ExpiredDatagrams == 1,
                    "exact-deadline-dropped"
                );
            }
        }

        private static void CurrentDatagramSent()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var datagram = Datagram(now + 50);
                connection.QueueRepeat(datagram, false);
                Check(
                    connection.Tick(now + 20).Count != 0
                        && datagram.Transmissions == 1
                        && connection.ExpiredDatagrams == 0,
                    "current-sent"
                );
            }
        }

        private static void DatagramWithoutAgeSent()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var datagram = Datagram(null);
                connection.QueueRepeat(datagram, false);
                Check(
                    connection.Tick(now + 5000).Count != 0
                        && datagram.Transmissions == 1
                        && connection.ExpiredDatagrams == 0,
                    "unlimited-sent"
                );
            }
        }

        private static void ExpiredDatagramLeftOutOfSharedPacket()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var stream = new Delivery(2, Wire.Frame(1));
                var datagram = Datagram(now + 10);
                connection.QueueRepeat(stream, false);
                connection.QueueRepeat(datagram, false);
                connection.Tick(now + 20);
                Check(stream.Transmissions == 1, "shared-stream-sent");
                Check(
                    datagram.Transmissions == 0 && !datagram.Queued && connection.ExpiredDatagrams == 1,
                    "shared-expired-dropped"
                );
            }
        }

        private static void ExpiredUnderCongestionWindowDroppedWhileCurrentSent()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var nextPacket = 1U;
                byte[] padding = new byte[1100];

                for (var index = 0; index < 8; index++)
                    connection.Receive(
                        ConnectionCoreTests.ApplicationPacket(connection.ServerId, padding, nextPacket++),
                        now
                    );

                byte[] filler =
                [
                    1,
                    .. new byte[1000]
                ];

                for (var index = 0; index < 12; index++) connection.QueueRepeat(new Delivery(2, filler), false);

                var sent = connection.Tick(now + 1);
                Check(connection.BytesInFlight >= 10000, "cwnd-filled");
                var stale = Datagram(now + 15);
                connection.QueueRepeat(stale, false);
                sent.AddRange(connection.Tick(now + 2));
                Check(stale.Transmissions == 0 && stale.Queued, "cwnd-blocked");

                var fresh = Datagram(now + 300);
                connection.QueueRepeat(fresh, false);
                var time = now + 50;
                ulong largest = 0;

                for (var round = 0; round < 6 && fresh.Transmissions == 0; round++)
                {
                    largest = Math.Max(largest, LargestApplicationNumber(sent));
                    sent = connection.Receive(
                        ConnectionCoreTests.ApplicationPacket(
                            connection.ServerId,
                            Wire.Frame(2, largest, 0, 0, largest),
                            nextPacket++
                        ),
                        time
                    );
                    time += 40;
                }

                Check(
                    stale.Transmissions == 0 && !stale.Queued && connection.ExpiredDatagrams == 1,
                    "cwnd-stale-dropped"
                );
                Check(fresh.Transmissions == 1 && !fresh.Queued, "cwnd-fresh-sent");
            }
        }

        private static void ExpiredDeferredDatagramDroppedOnPromotion()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var fillers = new Delivery[512];

                for (var index = 0; index < fillers.Length; index++)
                {
                    fillers[index] = new Delivery(2, Wire.Frame(1));
                    connection.QueueRepeat(fillers[index], false);
                }

                var deferred = Datagram(now + 10);
                connection.QueueRepeat(deferred, false);

                foreach (var filler in fillers) filler.Acknowledged = true;

                connection.Tick(now + 20);
                Check(
                    deferred.Transmissions == 0 && !deferred.Queued && connection.ExpiredDatagrams == 1,
                    "deferred-expired-dropped"
                );
            }
        }

        private static void LimitsRejectInvalidDatagramMaximumAge()
        {
            foreach (var value in new[]
            {
                -1d,
                -0.001,
                double.NaN,
                double.PositiveInfinity,
                double.NegativeInfinity
            })
            {
                var rejected = false;

                try
                {
                    new QuicConnectionLimits { DatagramMaximumAgeMilliseconds = value }.Validate();
                }

                catch (ArgumentOutOfRangeException)
                {
                    rejected = true;
                }

                Check(rejected, "limits-invalid-" + value);
            }

            foreach (var value in new[] { 0d, 1d, 60000d })
                new QuicConnectionLimits { DatagramMaximumAgeMilliseconds = value }.Validate();
        }

        private static ulong LargestApplicationNumber(IEnumerable<byte[]> packets)
        {
            ulong largest = 0;

            foreach (var packet in packets.Where(static packet => packet[0] < 128))
            {
                using var peer = new PacketKeys(new byte[32]);
                peer.Unprotect(packet, 1 + Client.Length, 0, out var number);
                largest = Math.Max(largest, number);
            }

            return largest;
        }

        // The connection stamps the configured age on every datagram of its stream layer, never on
        // a reliable frame, and no age when none is configured.
        private static void AgeStampedOnDatagrams(double age)
        {
            var (connection, now) = Create(age);

            using (connection)
            {
                var datagram = connection.QueueApplicationFrame(
                    [
                        .. Wire.Frame(0x31, 1),
                        7
                    ],
                    false
                );
                var stream = connection.QueueApplicationFrame(Wire.Frame(1), true);
                Check(datagram.Expires == (age == 0 ? null : now + age), "stamp-datagram-" + age);
                Check(stream.Expires == null, "stamp-reliable-" + age);
            }
        }

        private static Delivery Datagram(double? expires) => new(
            2,
            [
                .. Wire.Frame(0x31, 3),
                1,
                2,
                3
            ],
            false
        ) { Expires = expires };

        private static (QuicConnection Connection, double Now) Create(double age)
        {
            using var keys = PacketKeys.Initial(Original, false);
            var initial = NativeFuzz.Initial(keys, Original, Client, 0, [1]);
            var connection = new QuicConnection(
                initial,
                static _ => new ConnectionCoreTests.ModelTls(true),
                static (port, _) => new StreamEchoApplication(port),
                limits: new QuicConnectionLimits
                {
                    SharePackets = true,
                    DatagramMaximumAgeMilliseconds = age
                }
            );
            var warm = connection.Receive(initial, 0);
            warm.AddRange(connection.Tick(100));
            warm.AddRange(connection.Tick(200));
            ulong largest = 0;

            foreach (var packet in warm.Where(static packet => packet[0] < 128))
            {
                using var peer = new PacketKeys(new byte[32]);
                peer.Unprotect(packet, 1 + Client.Length, 0, out var number);
                largest = Math.Max(largest, number);
            }

            connection.Receive(
                ConnectionCoreTests.ApplicationPacket(connection.ServerId, Wire.Frame(2, largest, 0, 0, largest), 0),
                201
            );
            Check(connection.Phase == ConnectionPhase.Active, "fixture");
            return (connection, 201);
        }

        private static void Check(bool condition, string name) =>
            QuicFuzzChecks.Require(condition, "datagram-expiry-" + name);
    }
}
