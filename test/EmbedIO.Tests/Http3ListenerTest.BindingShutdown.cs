using System;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;

namespace EmbedIO.Tests
{
    public partial class Http3ListenerTest
    {
        // Disposal can cancel the first UDP receive while .NET is still starting it. On
        // Windows that receive then completes at once with OperationAborted rather than as
        // canceled; shutdown must treat it as the stop it is and not report a failure.
        [Test]
        public async Task ListenerBindingDisposedAtOnceStopsCleanly()
        {
            var assembly = typeof(WebServer).Assembly;
            var bindingType = assembly.GetType("EmbedIO.Net.Internal.Http3.EmbedIOQuicListenerBinding")
                ?? throw new AssertionException("Missing EmbedIO.Quic listener binding.");
            var sessionType = assembly.GetType("EmbedIO.Quic.TlsSession")
                ?? throw new AssertionException("Missing TLS session type.");
            // No datagram arrives, so the binding never asks for a TLS session.
            var parameter = Expression.Parameter(typeof(byte[]));
            var unused = Expression
                .Lambda(
                    typeof(Func<,>).MakeGenericType(typeof(byte[]), sessionType),
                    Expression.Throw(Expression.New(typeof(InvalidOperationException)), sessionType),
                    parameter
                )
                .Compile();

            // Concurrent cycles vary when each first receive starts relative to its disposal.
            await Task.WhenAll(
                Enumerable
                    .Range(0, Math.Clamp(Environment.ProcessorCount, 2, 8))
                    .Select(_ => Task.Run(Cycles))
            );

            async Task Cycles()
            {
                for (var iteration = 0; iteration < 150; iteration++)
                {
                    var binding = Activator.CreateInstance(
                        bindingType,
                        BindingFlags.Instance | BindingFlags.NonPublic,
                        null,
                        [
                            new IPEndPoint(IPAddress.Loopback, 0),
                            unused
                        ],
                        null
                    ) as IAsyncDisposable
                        ?? throw new AssertionException("The binding is not asynchronously disposable.");

                    await binding
                        .DisposeAsync()
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }

        [TestCase(0)]
        [TestCase(-1)]
        [TestCase(60001)]
        public void ListenerBindingRejectsOutOfRangeDatagramMaximumAge(int milliseconds)
        {
            var assembly = typeof(WebServer).Assembly;
            var bindingType = assembly.GetType("EmbedIO.Net.Internal.Http3.EmbedIOQuicListenerBinding")
                ?? throw new AssertionException("Missing EmbedIO.Quic listener binding.");
            var sessionType = assembly.GetType("EmbedIO.Quic.TlsSession")
                ?? throw new AssertionException("Missing TLS session type.");
            var parameter = Expression.Parameter(typeof(byte[]));
            var unused = Expression
                .Lambda(
                    typeof(Func<,>).MakeGenericType(typeof(byte[]), sessionType),
                    Expression.Throw(Expression.New(typeof(InvalidOperationException)), sessionType),
                    parameter
                )
                .Compile();

            var failure = Assert.Throws<TargetInvocationException>(
                () => Activator.CreateInstance(
                    bindingType,
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    [
                        new IPEndPoint(IPAddress.Loopback, 0),
                        unused,
                        false,
                        (TimeSpan?)TimeSpan.FromMilliseconds(milliseconds)
                    ],
                    null
                )
            );
            Assert.That(failure?.InnerException, Is.InstanceOf<ArgumentOutOfRangeException>());
        }

        [TestCase(null)]
        [TestCase(1)]
        [TestCase(60000)]
        public async Task ListenerBindingAcceptsValidDatagramMaximumAge(int? milliseconds)
        {
            var assembly = typeof(WebServer).Assembly;
            var bindingType = assembly.GetType("EmbedIO.Net.Internal.Http3.EmbedIOQuicListenerBinding")
                ?? throw new AssertionException("Missing EmbedIO.Quic listener binding.");
            var sessionType = assembly.GetType("EmbedIO.Quic.TlsSession")
                ?? throw new AssertionException("Missing TLS session type.");
            var parameter = Expression.Parameter(typeof(byte[]));
            var unused = Expression
                .Lambda(
                    typeof(Func<,>).MakeGenericType(typeof(byte[]), sessionType),
                    Expression.Throw(Expression.New(typeof(InvalidOperationException)), sessionType),
                    parameter
                )
                .Compile();
            TimeSpan? age = milliseconds.HasValue ? TimeSpan.FromMilliseconds(milliseconds.Value) : null;

            var binding = Activator.CreateInstance(
                bindingType,
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                [
                    new IPEndPoint(IPAddress.Loopback, 0),
                    unused,
                    false,
                    age
                ],
                null
            ) as IAsyncDisposable
                ?? throw new AssertionException("The binding is not asynchronously disposable.");

            var field = bindingType.GetField("_datagramMaximumAgeMilliseconds", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new AssertionException("Missing _datagramMaximumAgeMilliseconds field.");
            var expected = age?.TotalMilliseconds ?? 0.0;
            Assert.That(field.GetValue(binding), Is.EqualTo(expected));

            await binding
                .DisposeAsync()
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
        }

        [TestCase(0)]
        [TestCase(1199)]
        [TestCase(65537)]
        public void ListenerBindingRejectsOutOfRangeDatagramCongestionFloor(int floor)
        {
            var assembly = typeof(WebServer).Assembly;
            var bindingType = assembly.GetType("EmbedIO.Net.Internal.Http3.EmbedIOQuicListenerBinding")
                ?? throw new AssertionException("Missing EmbedIO.Quic listener binding.");
            var sessionType = assembly.GetType("EmbedIO.Quic.TlsSession")
                ?? throw new AssertionException("Missing TLS session type.");
            var parameter = Expression.Parameter(typeof(byte[]));
            var unused = Expression
                .Lambda(
                    typeof(Func<,>).MakeGenericType(typeof(byte[]), sessionType),
                    Expression.Throw(Expression.New(typeof(InvalidOperationException)), sessionType),
                    parameter
                )
                .Compile();

            var failure = Assert.Throws<TargetInvocationException>(
                () => Activator.CreateInstance(
                    bindingType,
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    [
                        new IPEndPoint(IPAddress.Loopback, 0),
                        unused,
                        false,
                        null,
                        (int?)floor
                    ],
                    null
                )
            );
            Assert.That(failure?.InnerException, Is.InstanceOf<ArgumentOutOfRangeException>());
        }

        [TestCase(null)]
        [TestCase(1200)]
        [TestCase(65536)]
        public async Task ListenerBindingAcceptsValidDatagramCongestionFloor(int? floor)
        {
            var assembly = typeof(WebServer).Assembly;
            var bindingType = assembly.GetType("EmbedIO.Net.Internal.Http3.EmbedIOQuicListenerBinding")
                ?? throw new AssertionException("Missing EmbedIO.Quic listener binding.");
            var sessionType = assembly.GetType("EmbedIO.Quic.TlsSession")
                ?? throw new AssertionException("Missing TLS session type.");
            var parameter = Expression.Parameter(typeof(byte[]));
            var unused = Expression
                .Lambda(
                    typeof(Func<,>).MakeGenericType(typeof(byte[]), sessionType),
                    Expression.Throw(Expression.New(typeof(InvalidOperationException)), sessionType),
                    parameter
                )
                .Compile();

            var binding = Activator.CreateInstance(
                bindingType,
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                [
                    new IPEndPoint(IPAddress.Loopback, 0),
                    unused,
                    false,
                    null,
                    floor
                ],
                null
            ) as IAsyncDisposable
                ?? throw new AssertionException("The binding is not asynchronously disposable.");

            var field = bindingType.GetField("_datagramCongestionFloor", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new AssertionException("Missing _datagramCongestionFloor field.");
            Assert.That(field.GetValue(binding), Is.EqualTo(floor ?? 0));

            await binding
                .DisposeAsync()
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
