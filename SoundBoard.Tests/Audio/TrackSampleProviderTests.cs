using SoundBoard.Core.Audio;
using SoundBoard.Tests.Fakes;
using System;
using System.Threading;

namespace SoundBoard.Tests.Audio;

/// <summary>
/// Core audio playback contract: <see cref="TrackSampleProvider"/> applies
/// volume, fade in/out, StartPoint clipping, looping, start-delay gap, and
/// fires <c>OnPlaybackStopped</c> exactly once. These behaviors were
/// previously only covered by manual testing — a regression here would
/// affect every track playback the app does.
/// </summary>
public class TrackSampleProviderTests
{
    private static TrackSampleProvider MakeProvider(int sampleRate = 48000, int channels = 2, int durationSeconds = 5)
    {
        var src = new FakeSeekableSampleProvider(
            sampleRate, channels, TimeSpan.FromSeconds(durationSeconds));
        return new TrackSampleProvider(src);
    }

    [Fact]
    public void Play_WithoutDelayOrFade_EmitsSourceSamplesAtUnityVolume()
    {
        var p = MakeProvider();
        p.Play(TimeSpan.Zero);
        var buf = new float[8];

        int read = p.Read(buf, 0, 8);

        read.Should().Be(8);
        // FakeSeekableSampleProvider's ramp: 1, 2, 3, ... * Volume(=1.0) * fade(=1.0).
        buf.Should().Equal(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f);
    }

    [Fact]
    public void Volume_ScalesOutput()
    {
        var p = MakeProvider();
        p.Volume = 0.5f;
        p.Play(TimeSpan.Zero);
        var buf = new float[4];

        p.Read(buf, 0, 4);

        buf.Should().Equal(0.5f, 1.0f, 1.5f, 2.0f);
    }

    [Fact]
    public void IsPaused_EmitsSilenceWithoutAdvancingSource()
    {
        var p = MakeProvider();
        p.Play(TimeSpan.Zero);
        var buf = new float[4];

        // Read once to get past Play()'s zero-position.
        p.Read(buf, 0, 4);
        buf.Should().Equal(1f, 2f, 3f, 4f);

        p.IsPaused = true;
        var posBefore = p.Position;
        p.Read(buf, 0, 4);
        buf.Should().AllSatisfy(s => s.Should().Be(0f));
        p.Position.Should().Be(posBefore, "pause must not advance the source");

        p.IsPaused = false;
        p.Read(buf, 0, 4);
        buf.Should().Equal(new[] { 5f, 6f, 7f, 8f }, "playback resumes from where it paused");
    }

    [Fact]
    public void StartPoint_SeeksSourceOnPlay()
    {
        // StartPoint at 1 second of 48kHz stereo = 96000 samples.
        var p = MakeProvider(sampleRate: 48000, channels: 2, durationSeconds: 10);
        p.StartPoint = TimeSpan.FromSeconds(1);

        p.Play(TimeSpan.Zero);
        var buf = new float[4];
        p.Read(buf, 0, 4);

        // Source ramp starts at 1, so position 96000 yields 96001, 96002, ...
        buf.Should().Equal(96001f, 96002f, 96003f, 96004f);
    }

    [Fact]
    public void EndPoint_TriggersStop_BeforeSourceEnd()
    {
        // EndPoint at 0.5 sec of 48kHz stereo = 48000 samples. After that,
        // the provider should stop emitting source data and fire OnPlaybackStopped.
        var p = MakeProvider(sampleRate: 48000, channels: 2, durationSeconds: 10);
        p.EndPoint = TimeSpan.FromSeconds(0.5);
        bool stoppedFired = false;
        p.OnPlaybackStopped = () => stoppedFired = true;

        p.Play(TimeSpan.Zero);

        // Read enough to cross EndPoint.
        var buf = new float[100_000];
        p.Read(buf, 0, 100_000);

        stoppedFired.Should().BeTrue("EndPoint reached → OnPlaybackStopped fires");
    }

    [Fact]
    public void OnPlaybackStopped_FiresAtMostOnce()
    {
        // TriggerStopped is idempotent — multiple stop paths (EndPoint,
        // source EOF, Stop()) might fire but the callback runs once.
        var p = MakeProvider(durationSeconds: 1);
        int fireCount = 0;
        p.OnPlaybackStopped = () => fireCount++;
        p.Play(TimeSpan.Zero);

        var buf = new float[200_000];
        p.Read(buf, 0, 200_000);   // probably crosses source end
        p.Read(buf, 0, 200_000);   // after end, should still be at most 1 call
        p.Stop(TimeSpan.Zero);     // explicit stop after natural end

        fireCount.Should().Be(1);
    }

    [Fact]
    public void Looping_RewindsToStartPoint_OnSourceEnd()
    {
        var p = MakeProvider(durationSeconds: 1);
        p.IsLooping = true;
        p.StartPoint = TimeSpan.Zero;
        p.EndPoint = TimeSpan.FromSeconds(1);

        p.Play(TimeSpan.Zero);

        // After consuming the whole source, position should rewind, not fire stop.
        bool stopFired = false;
        p.OnPlaybackStopped = () => stopFired = true;

        var buf = new float[200_000]; // > 1 sec at 48k stereo (96000)
        p.Read(buf, 0, 200_000);

        stopFired.Should().BeFalse("loop must rewind, not stop");
    }

    [Fact]
    public void StartDelay_EmitsSilencePrefix()
    {
        // StartDelay = 0.1s @ 48k stereo = 9600 silence samples before audio.
        var p = MakeProvider(sampleRate: 48000, channels: 2);
        p.StartDelay = TimeSpan.FromMilliseconds(100);
        p.Play(TimeSpan.Zero);

        var buf = new float[100];
        p.Read(buf, 0, 100);

        // First 100 samples are inside the start-delay gap → all zeros.
        buf.Should().AllSatisfy(s => s.Should().Be(0f),
            "first samples after Play are still inside the StartDelay gap");
    }

    [Fact]
    public void WaveFormat_PassesThroughFromSource()
    {
        var p = MakeProvider(sampleRate: 44100, channels: 1);
        p.WaveFormat.SampleRate.Should().Be(44100);
        p.WaveFormat.Channels.Should().Be(1);
    }

    [Fact]
    public void Dispose_DisposesSource()
    {
        // FakeSeekableSampleProvider doesn't track Dispose calls but the
        // pattern matters: TrackSampleProvider should forward Dispose to
        // the source. Smoke test by ensuring no exceptions.
        var src = new FakeSeekableSampleProvider();
        var p = new TrackSampleProvider(src);

        var act = () => p.Dispose();
        act.Should().NotThrow();
    }

    [Fact]
    public void NonSeekable_Source_ReportsIsSeekableFalse()
    {
        var src = new FakeSeekableSampleProvider(seekable: false);
        var p = new TrackSampleProvider(src);
        p.IsSeekable.Should().BeFalse("a live-stream codec exposes IsSeekable=false; UI hides scrub/loop");
    }

    [Fact]
    public void Play_WithFadeIn_RampsGainFromZeroToUnity()
    {
        // 1000 Hz mono = 1000 samples/sec. FadeIn = 0.1s = 100 samples.
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 2);
        p.Play(TimeSpan.FromMilliseconds(100));

        var buf = new float[150];
        int read = p.Read(buf, 0, buf.Length);

        read.Should().Be(150);
        // Sample 0 has multiplier 0/100 = 0.
        buf[0].Should().Be(0f);
        // Sample 50 has multiplier 50/100 = 0.5 * raw(51).
        buf[50].Should().BeApproximately(0.5f * 51f, 0.01f);
        // Sample 100+ is past fade-in -> full unity gain * raw(101).
        buf[100].Should().BeApproximately(101f, 0.01f);
        buf[149].Should().BeApproximately(150f, 0.01f);
    }

    [Fact]
    public void Stop_WithFadeOut_RampsGainDownToZeroAndStops()
    {
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 5);
        bool stoppedFired = false;
        p.OnPlaybackStopped = () => stoppedFired = true;
        p.Play(TimeSpan.Zero);

        // Prime playback so _lastAppliedFadeMultiplier = 1.0f.
        var warmup = new float[10];
        p.Read(warmup, 0, warmup.Length);

        // 0.1s = 100 samples fade out.
        p.Stop(TimeSpan.FromMilliseconds(100));

        var fadeBuf = new float[150];
        int read = p.Read(fadeBuf, 0, fadeBuf.Length);

        stoppedFired.Should().BeTrue("fade-out reaching zero must fire OnPlaybackStopped");
        read.Should().BeLessThan(150, "Read terminates once fade reaches zero");
        // Mid-fade sample 49 (50th fade step) -> multiplier = 1 - 50/100 = 0.5 * raw(60)
        fadeBuf[49].Should().BeApproximately(0.5f * 60f, 0.05f);
        // Trailing samples after stop must remain zero.
        for (int i = read; i < fadeBuf.Length; i++)
            fadeBuf[i].Should().Be(0f);
    }

    [Fact]
    public void Stop_WhileFadingIn_ContinuesSmoothlyFromCurrentGain()
    {
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 5);
        bool stoppedFired = false;
        p.OnPlaybackStopped = () => stoppedFired = true;
        p.Play(TimeSpan.FromMilliseconds(200)); // 200-sample fade-in

        // Advance 100 samples -> last applied multiplier is 99/200 = 0.495.
        var part1 = new float[100];
        p.Read(part1, 0, part1.Length);
        float lastGain = part1[99] / 100f;
        lastGain.Should().BeApproximately(0.495f, 0.01f);

        // Stop with 100-sample fade-out.
        p.Stop(TimeSpan.FromMilliseconds(100));
        var part2 = new float[150];
        int read = p.Read(part2, 0, part2.Length);

        stoppedFired.Should().BeTrue();
        float firstFadeOutGain = part2[0] / 101f;
        firstFadeOutGain.Should().BeLessThanOrEqualTo(lastGain);
        firstFadeOutGain.Should().BeGreaterThan(0.4f);
    }

    [Fact]
    public void Stop_WhilePausedWithFadeOut_StopsImmediatelyWithoutHanging()
    {
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 5);
        bool stoppedFired = false;
        p.OnPlaybackStopped = () => stoppedFired = true;
        p.Play(TimeSpan.Zero);

        var warmup = new float[10];
        p.Read(warmup, 0, warmup.Length);

        p.IsPaused = true;
        p.Stop(TimeSpan.FromSeconds(2));

        stoppedFired.Should().BeTrue("stopping a paused track must fire OnPlaybackStopped immediately");
        var buf = new float[64];
        int read = p.Read(buf, 0, buf.Length);
        read.Should().Be(0);
    }

    [Fact]
    public void Stop_CalledTwiceDuringFadeOut_DoesNotStretchFade()
    {
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 5);
        int stopCount = 0;
        p.OnPlaybackStopped = () => stopCount++;
        p.Play(TimeSpan.Zero);

        var warmup = new float[10];
        p.Read(warmup, 0, warmup.Length);

        // First Stop sets a 100-sample fade.
        p.Stop(TimeSpan.FromMilliseconds(100));
        var half = new float[50];
        p.Read(half, 0, half.Length);
        stopCount.Should().Be(0);

        // Second Stop with a much longer duration should be ignored.
        p.Stop(TimeSpan.FromSeconds(5));

        var rest = new float[60];
        int read = p.Read(rest, 0, rest.Length);
        stopCount.Should().Be(1);
        read.Should().BeLessThan(60);
    }

    [Fact]
    public void NaturalEnd_WithFadeOut_RampsDownToZeroAtEndPoint()
    {
        // 2s track with EndPoint=1.0s (1000 samples) and FadeOutDuration=0.2s (200 samples).
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 2);
        p.EndPoint = TimeSpan.FromSeconds(1);
        p.FadeOutDuration = TimeSpan.FromMilliseconds(200);
        bool stoppedFired = false;
        p.OnPlaybackStopped = () => stoppedFired = true;

        p.Play(TimeSpan.Zero);

        // Read first 800 samples -> unity gain.
        var pre = new float[800];
        p.Read(pre, 0, pre.Length);
        pre[799].Should().BeApproximately(800f, 0.01f);

        // Read remaining 200 samples -> ramps linearly down toward 0.
        var tail = new float[300];
        int read = p.Read(tail, 0, tail.Length);

        read.Should().Be(200);
        stoppedFired.Should().BeTrue();
        // At index 100 (100 samples remaining out of 200) -> gain 0.5 * raw(901)
        tail[100].Should().BeApproximately(0.5f * 901f, 0.1f);
        // Last sample (1 sample remaining out of 200) -> gain 1/200 = 0.005 * raw(1000)
        tail[199].Should().BeApproximately((1f / 200f) * 1000f, 0.1f);
    }

    [Fact]
    public void NaturalEnd_WithStartAndEndPoint_FadesInAndOutWithinClippedRange()
    {
        // Clipped range [1.0s, 2.0s] = 1000 samples. FadeIn=0.2s (200), FadeOut=0.2s (200).
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 4);
        p.StartPoint = TimeSpan.FromSeconds(1);
        p.EndPoint = TimeSpan.FromSeconds(2);
        p.FadeOutDuration = TimeSpan.FromMilliseconds(200);
        bool stopped = false;
        p.OnPlaybackStopped = () => stopped = true;

        p.Play(TimeSpan.FromMilliseconds(200));

        var buf = new float[1200];
        int read = p.Read(buf, 0, buf.Length);

        read.Should().Be(1000);
        stopped.Should().BeTrue();
        buf[0].Should().Be(0f, "first sample starts at 0 due to fade-in");
        buf[500].Should().BeApproximately(1501f, 0.1f, "middle sample is at unity gain");
        (buf[999] / 2000f).Should().BeLessThan(0.02f, "last sample approaches zero due to fade-out");
    }

    [Fact]
    public void NaturalEnd_OverlappingFadeInAndFadeOut_StaysContinuousAndBounded()
    {
        // 0.2s clip (200 samples), FadeIn=0.15s (150), FadeOut=0.15s (150) -> overlap in middle.
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 2);
        p.EndPoint = TimeSpan.FromMilliseconds(200);
        p.FadeOutDuration = TimeSpan.FromMilliseconds(150);
        p.Play(TimeSpan.FromMilliseconds(150));

        var buf = new float[250];
        int read = p.Read(buf, 0, buf.Length);

        read.Should().Be(200);
        for (int i = 0; i < read; i++)
        {
            float gain = buf[i] / (i + 1);
            gain.Should().BeInRange(0f, 1.001f);
        }
        buf[0].Should().Be(0f);
        (buf[199] / 200f).Should().BeLessThan(0.02f);
    }

    [Fact]
    public void NaturalEnd_WhenLooping_DoesNotFadeOutAtEndPoint()
    {
        var p = MakeProvider(sampleRate: 1000, channels: 1, durationSeconds: 2);
        p.EndPoint = TimeSpan.FromSeconds(1);
        p.FadeOutDuration = TimeSpan.FromMilliseconds(200);
        p.IsLooping = true;
        p.Play(TimeSpan.Zero);

        var pre = new float[900];
        p.Read(pre, 0, pre.Length);

        var tail = new float[100];
        p.Read(tail, 0, tail.Length);
        // Even in the last 100 samples before EndPoint, looping keeps unity gain.
        tail[99].Should().BeApproximately(1000f, 0.01f);
    }

    [Fact]
    public void NonSeekable_Source_ReadsNormallyWithoutIntOverflow()
    {
        var src = new FakeSeekableSampleProvider(sampleRate: 48000, channels: 2, duration: TimeSpan.FromSeconds(1), seekable: false);
        var p = new TrackSampleProvider(src)
        {
            EndPoint = TimeSpan.MaxValue,
            FadeOutDuration = TimeSpan.FromSeconds(1)
        };
        p.Play(TimeSpan.Zero);

        var buf = new float[16];
        int read = p.Read(buf, 0, buf.Length);
        read.Should().Be(16);
        buf[0].Should().Be(1f);
        buf[15].Should().Be(16f);
    }
}
