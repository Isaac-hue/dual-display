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
        public void EmitCustom(CapturedFrame frame) => FrameArrived?.Invoke(frame);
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

    /// <summary>A capture that emits frames on demand, each filled with a single marker byte so the test can see which reached the encoder.</summary>
    internal sealed class PixelCapture : IScreenCapture
    {
        public event Action<CapturedFrame>? FrameArrived;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Emit(byte fill, int width = 4, int height = 4)
        {
            var pixels = new byte[width * height * 4];
            Array.Fill(pixels, fill);
            FrameArrived?.Invoke(new CapturedFrame(width, height, TimeSpan.Zero, 0, pixels));
        }
    }

    /// <summary>Records the marker byte of every frame handed to the encoder.</summary>
    private sealed class RecordingEncoder : IVideoEncoder
    {
        public List<byte> Fills { get; } = [];
        public event Action<EncodedPacket>? PacketReady;
        public void Submit(CapturedFrame frame)
        {
            Fills.Add(frame.Pixels.IsEmpty ? (byte)0 : frame.Pixels.Span[0]);
            PacketReady?.Invoke(new EncodedPacket(ReadOnlyMemory<byte>.Empty, frame.Timestamp, true));
        }
        public void RequestKeyFrame() { }
        public void Dispose() { }
    }

    private static Receiver Tv(string id) => new(id, id, ReceiverProtocol.Dlna, IPAddress.Loopback, 80);

    [Fact]
    public async Task OutputModeChangesWhatTheEncoderReceives()
    {
        var capture = new PixelCapture();
        var encoder = new RecordingEncoder();
        await using var engine = new MirrorEngine(() => capture, () => encoder);
        await engine.AddAsync(new CountingSink(Tv("tv")));

        capture.Emit(10);                       // live → the live frame
        engine.Freeze();
        capture.Emit(20);                       // frozen → the held frame (10), not the new one
        engine.ShowStatic(Filled(99), 4, 4);
        capture.Emit(30);                       // black → the static image (99)
        engine.GoLive();
        capture.Emit(40);                       // live again → the live frame

        Assert.Equal(new byte[] { 10, 10, 99, 40 }, encoder.Fills.ToArray());
        Assert.Equal(OutputMode.Live, engine.Output);
    }

    private static byte[] Filled(byte value) { var b = new byte[4 * 4 * 4]; Array.Fill(b, value); return b; }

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

    [Fact]
    public async Task FreezeAndBlackModes_FeedSilentPcm_WhileKeepingAudioPacketsFlowing()
    {
        var videoCapture = new PixelCapture();
        var audioCapture = new FakeAudioCapture();
        var audioEncoder = new RecordingAudioEncoder();
        var sink = new AudioCountingSink(Tv("tv"));

        await using var engine = new MirrorEngine(
            () => videoCapture,
            () => new RecordingEncoder(),
            () => audioCapture,
            () => audioEncoder)
        {
            AudioEnabled = true,
        };
        await engine.AddAsync(sink);

        videoCapture.Emit(10);      // sync sink on initial video keyframe
        audioCapture.Emit(0x7F);    // Live → non-zero PCM reaches encoder
        engine.Freeze();
        audioCapture.Emit(0x7F);    // Frozen → zeroed silent PCM reaches encoder, packet still delivered
        engine.ShowStatic(Filled(0), 4, 4);
        audioCapture.Emit(0x7F);    // Black → zeroed silent PCM reaches encoder, packet still delivered
        engine.GoLive();
        audioCapture.Emit(0x55);    // Live again → live PCM resumes

        await WaitUntil(() => sink.AudioPackets == 4);
        Assert.Equal(new byte[] { 0x7F, 0x00, 0x00, 0x55 }, audioEncoder.FirstBytes);
    }

    [Fact]
    public async Task Freeze_HoldsPreFreezePixels_EvenWhenCaptureReusesSingleBuffer()
    {
        var sharedBuffer = new byte[4 * 4 * 4];
        Array.Fill(sharedBuffer, (byte)42);
        var capture = new FakeCapture();
        var encoder = new RecordingEncoder();
        await using var engine = new MirrorEngine(() => capture, () => encoder);
        await engine.AddAsync(new CountingSink(Tv("tv")));

        capture.EmitCustom(new CapturedFrame(4, 4, TimeSpan.Zero, 0, sharedBuffer));
        engine.Freeze();

        // Simulate a single-buffer capture overwriting its array on the next frame after Freeze was clicked.
        Array.Fill(sharedBuffer, (byte)99);
        capture.EmitCustom(new CapturedFrame(4, 4, TimeSpan.FromMilliseconds(33), 0, sharedBuffer));

        Assert.Equal(new byte[] { 42, 42 }, encoder.Fills);
    }

    private sealed class FakeAudioCapture : IAudioCapture
    {
        public event Action<AudioFrame>? FrameArrived;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Emit(byte sampleByte)
        {
            var pcm = new byte[1920];
            Array.Fill(pcm, sampleByte);
            FrameArrived?.Invoke(new AudioFrame(pcm, 48000, 2));
        }
    }

    private sealed class RecordingAudioEncoder : IAudioEncoder
    {
        public List<byte> FirstBytes { get; } = [];
        public event Action<EncodedAudio>? PacketReady;
        public void Submit(AudioFrame frame)
        {
            FirstBytes.Add(frame.Pcm.Span[0]);
            // Verify the entire block is zeroed when silent.
            if (frame.Pcm.Span[0] == 0) Assert.All(frame.Pcm.ToArray(), b => Assert.Equal(0, b));
            PacketReady?.Invoke(new EncodedAudio(new byte[] { 1, 2, 3 }, TimeSpan.Zero));
        }
        public void Dispose() { }
    }

    private sealed class AudioCountingSink(Receiver receiver) : IReceiverSink, IAudioReceiverSink
    {
        private long _audioPackets;
        public Receiver Receiver { get; } = receiver;
        public long AudioPackets => Interlocked.Read(ref _audioPackets);
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SendAudioAsync(EncodedAudio audio, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _audioPackets);
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
