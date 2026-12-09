namespace EmbedIO.Quic
{
    // QuicConnectionLimits.DatagramMaximumAgeMilliseconds: an unreliable datagram that is still
    // queued when it expires is dropped unsent, alone or behind a frame whose packet it would share.
    internal static class DatagramExpiryTests
    {
        private static readonly byte[] Original = [1, 2, 3, 4, 5, 6, 7, 8];
        internal static readonly byte[] Client = [9, 10, 11, 12, 13, 14, 15, 16];

        internal static void Run()
        {
            Action[] cases =
            [
                ExpiredDatagramDropped,
                CurrentDatagramSent,
                DatagramWithoutAgeSent,
                ExpiredDatagramLeftOutOfSharedPacket,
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
                Check(datagram.Transmissions == 0 && !datagram.Queued, "expired-dropped");
            }
        }

        private static void CurrentDatagramSent()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var datagram = Datagram(now + 50);
                connection.QueueRepeat(datagram, false);
                Check(connection.Tick(now + 20).Count != 0 && datagram.Transmissions == 1, "current-sent");
            }
        }

        private static void DatagramWithoutAgeSent()
        {
            var (connection, now) = Create(0);

            using (connection)
            {
                var datagram = Datagram(null);
                connection.QueueRepeat(datagram, false);
                Check(connection.Tick(now + 5000).Count != 0 && datagram.Transmissions == 1, "unlimited-sent");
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
                Check(datagram.Transmissions == 0 && !datagram.Queued, "shared-expired-dropped");
            }
        }

        // The connection stamps the configured age on every datagram of its stream layer, never on
        // a reliable frame, and no age when none is configured.
        private static void AgeStampedOnDatagrams(double age)
        {
            var (connection, now) = Create(age);

            using (connection)
            {
                var datagram = connection.QueueApplicationFrame([.. Wire.Frame(0x31, 1), 7], false);
                var stream = connection.QueueApplicationFrame(Wire.Frame(1), true);
                Check(datagram.Expires == (age == 0 ? null : now + age), "stamp-datagram-" + age);
                Check(stream.Expires == null, "stamp-reliable-" + age);
            }
        }

        private static Delivery Datagram(double? expires) =>
            new(2, [.. Wire.Frame(0x31, 3), 1, 2, 3], false) { Expires = expires };

        internal static (QuicConnection Connection, double Now) Create(double age, int floor = 0)
        {
            using var keys = PacketKeys.Initial(Original, false);
            var initial = NativeFuzz.Initial(keys, Original, Client, 0, [1]);
            var tls = new ConnectionCoreTests.ModelTls(false);
            var connection = new QuicConnection(
                initial,
                _ => tls,
                static (port, _) => new StreamEchoApplication(port),
                limits: new QuicConnectionLimits
                {
                    SharePackets = true,
                    DatagramMaximumAgeMilliseconds = age,
                    DatagramCongestionFloor = floor
                }
            );
            var warm = connection.Receive(initial, 0);
            // As in a real handshake, the connection is established by the client's Handshake
            // packet, which also validates its address: the anti-amplification limit no longer
            // holds the server back.
            tls.ReadKeys[1] = new PacketKeys(new byte[32]);
            tls.WriteKeys[1] = new PacketKeys(new byte[32]);
            tls.AllowEstablishment = true;
            warm.AddRange(connection.Receive(ConnectionCoreTests.HandshakePacket(connection.ServerId, Client), 1));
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
