using System.Net;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;
using Xunit;

namespace DualDisplay.Core.Tests;

public class MirrorEngineTests
{
    internal sealed class FakeCapture : IScreenCapture
    {
        public event Action<CapturedFrame>? FrameArrived;
        public bool Running { get; private set; }
        public void Start() => Running = true;
        public void Stop() => Running = false;
        public void Dispose() => Stop();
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

    /// <summary>Counts how often the engine tells it the stream restarted, so the browser-reset path can be checked.</summary>
    private sealed class ResettingSink(Receiver receiver) : IReceiverSink
    {
        public Receiver Receiver { get; } = receiver;
        public int Resets { get; private set; }
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void OnStreamReset() => Resets++;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static Receiver Tv(string id) => new(id, id, ReceiverProtocol.Dlna, IPAddress.Loopback, 80);

    [Fact]
    public async Task RestartTellsEachSinkTheStreamReset()
    {
        var tv = new ResettingSink(Tv("a"));
        await using var engine = new MirrorEngine(() => new FakeCapture(), () => new PlaceholderEncoder());
        await engine.AddAsync(tv);
        Assert.Equal(0, tv.Resets);

        await engine.RestartAsync();
        await engine.RestartAsync();

        Assert.Equal(2, tv.Resets); // each restart (a quality/screen/audio change) resets the sink's timeline
    }

    [Fact]
    public async Task EveryFrameReachesBothReceivers()
    {
        var capture = new FakeCapture();
        var first = new CountingSink(Tv("a"));
        var second = new CountingSink(Tv("b"));
        await using var engine = new MirrorEngine(() => capture, () => new PlaceholderEncoder());
        await engine.AddAsync(first);
        await engine.AddAsync(second);

        capture.Emit(20);

        await WaitUntil(() => first.Packets == 20 && second.Packets == 20);
        Assert.Equal(20, engine.FramesCaptured);
    }

    [Fact]
    public async Task CaptureRunsOnlyWhileAReceiverIsConnected()
    {
        var capture = new FakeCapture();
        var tv = new CountingSink(Tv("a"));
        await using var engine = new MirrorEngine(() => capture, () => new PlaceholderEncoder());
        Assert.False(capture.Running);

        await engine.AddAsync(tv);
        Assert.True(capture.Running);

        await engine.RemoveAsync(tv);
        Assert.False(capture.Running);
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task LateReceiverStartsAtNextKeyframe()
    {
        var capture = new FakeCapture();
        var encoder = new PlaceholderEncoder();
        var early = new CountingSink(Tv("early"));
        var late = new CountingSink(Tv("late"));
        await using var engine = new MirrorEngine(() => capture, () => encoder);
        await engine.AddAsync(early);
        capture.Emit(5);
        await WaitUntil(() => early.Packets == 5);

        await engine.AddAsync(late); // asks the encoder for a keyframe
        capture.Emit(5);

        await WaitUntil(() => early.Packets == 10 && late.Packets == 5);
    }

    [Fact]
    public async Task SlowReceiverDoesNotHoldBackTheOther()
    {
        var capture = new FakeCapture();
        var fast = new CountingSink(Tv("fast"));
        var slow = new SlowSink(Tv("slow"), TimeSpan.FromSeconds(5));
        await using var engine = new MirrorEngine(() => capture, () => new PlaceholderEncoder());
        await engine.AddAsync(fast);
        await engine.AddAsync(slow);

        // Ten bursts of ten frames, letting the fast TV catch up between bursts as it would at 30 fps.
        for (var burst = 1; burst <= 10; burst++)
        {
            capture.Emit(10);
            await WaitUntil(() => fast.Packets == burst * 10);
        }

        Assert.True(engine.Stats.Single(s => s.ReceiverName == "slow").PacketsDropped > 0);
    }

    [Fact]
    public async Task RestartSwapsTheCaptureAndEncoderWhileReceiversStayConnected()
    {
        var captures = new List<FakeCapture>();
        var tv = new CountingSink(Tv("a"));
        await using var engine = new MirrorEngine(() => { var c = new FakeCapture(); captures.Add(c); return c; }, () => new PlaceholderEncoder());
        await engine.AddAsync(tv);
        Assert.Single(captures);
        captures[0].Emit(5);
        await WaitUntil(() => tv.Packets >= 5);

        await engine.RestartAsync();

        Assert.Equal(2, captures.Count);
        Assert.False(captures[0].Running); // old capture stopped
        Assert.True(captures[1].Running);  // new one running, picking up the changed screen/quality
        captures[1].Emit(5);
        await WaitUntil(() => tv.Packets >= 10);
    }

    [Fact]
    public async Task RestartDoesNothingWhenNotRunning()
    {
        await using var engine = new MirrorEngine(() => new FakeCapture(), () => new PlaceholderEncoder());
        await engine.RestartAsync();
        Assert.False(engine.IsRunning);
    }

    internal static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(10);
        }
    }
}
