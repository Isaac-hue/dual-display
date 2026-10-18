using System.Net;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;
using Xunit;

namespace DualDisplay.Core.Tests;

public class MirrorSessionTests
{
    private sealed class FakeCapture : IScreenCapture
    {
        public event Action<CapturedFrame>? FrameArrived;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Emit(int count)
        {
            for (var i = 0; i < count; i++) FrameArrived?.Invoke(new CapturedFrame(1920, 1080, TimeSpan.FromMilliseconds(i * 33), 0, ReadOnlyMemory<byte>.Empty));
        }
    }

    private sealed class SlowSink(Receiver receiver, TimeSpan delay) : IReceiverSink
    {
        public Receiver Receiver { get; } = receiver;
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public async ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken) => await Task.Delay(delay, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static Receiver Tv(string id) => new(id, id, ReceiverProtocol.Dlna, IPAddress.Loopback, 80);

    [Fact]
    public async Task EveryFrameReachesBothReceivers()
    {
        var capture = new FakeCapture();
        var first = new CountingSink(Tv("a"));
        var second = new CountingSink(Tv("b"));
        await using var session = new MirrorSession(capture, new PlaceholderEncoder(), [first, second]);
        await session.StartAsync();

        capture.Emit(20);

        await WaitUntil(() => first.Packets == 20 && second.Packets == 20);
        Assert.Equal(20, session.FramesCaptured);
    }

    [Fact]
    public async Task SlowReceiverDoesNotHoldBackTheOther()
    {
        var capture = new FakeCapture();
        var fast = new CountingSink(Tv("fast"));
        var slow = new SlowSink(Tv("slow"), TimeSpan.FromSeconds(5));
        await using var session = new MirrorSession(capture, new PlaceholderEncoder(), [fast, slow]);
        await session.StartAsync();

        // Ten bursts of ten frames, letting the fast TV catch up between bursts as it would at 30 fps.
        for (var burst = 1; burst <= 10; burst++)
        {
            capture.Emit(10);
            await WaitUntil(() => fast.Packets == burst * 10);
        }

        Assert.True(session.Stats.Single(s => s.ReceiverName == "slow").PacketsDropped > 0);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for packets.");
            await Task.Delay(10);
        }
    }
}
