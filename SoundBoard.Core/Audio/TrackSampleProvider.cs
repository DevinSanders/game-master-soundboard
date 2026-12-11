using NAudio.Wave;
using System;
using System.Threading;

namespace SoundBoard.Core.Audio;

/// <summary>
/// Per-track playback engine. Wraps an <see cref="ISeekableSampleProvider"/>
/// from the decoder layer and applies the user-facing controls: volume, fade
/// in/out, start-and-end-point clipping, looping, and the start-delay gap
/// that's re-applied on every loop iteration. One instance corresponds to
/// one playing item on the mixer.
/// </summary>
public class TrackSampleProvider : ISampleProvider, IDisposable
{
    private readonly ISeekableSampleProvider _source;
    
    public WaveFormat WaveFormat => _source.WaveFormat;
    
    public TimeSpan TotalTime => _source.TotalTime;

    /// <summary>True when the underlying codec source supports random-access
    /// seeking. False for live web streams; the mixer card UI hides the
    /// scrub slider and disables looping in that case.</summary>
    public bool IsSeekable => _source.IsSeekable;

    public TimeSpan Position
    {
        get => _source.Position;
        set => _source.Position = value;
    }

    // Mutable per-track playback state — written from the UI thread
    // (slider drag, loop toggle, pause click) and read from the audio
    // thread inside Read. Plain `{ get; set; }` reads/writes are
    // word-sized on every supported architecture and therefore tear-free,
    // but on weakly-ordered CPUs (ARM macOS / Snapdragon) a non-barriered
    // UI-thread write can remain invisible to the audio thread for an
    // unbounded time. Phase R2 wraps the hot fields in
    // Volatile.Read/Write to flush the writes promptly. TimeSpan is
    // backed by a single long Ticks field, so the long-volatile pattern
    // works for them too — same trick we use for float volumes via
    // BitConverter.SingleToInt32Bits.

    private long _startPointTicks;
    public TimeSpan StartPoint
    {
        get => new TimeSpan(Volatile.Read(ref _startPointTicks));
        set => Volatile.Write(ref _startPointTicks, value.Ticks);
    }

    private long _endPointTicks = TimeSpan.MaxValue.Ticks;
    public TimeSpan EndPoint
    {
        get => new TimeSpan(Volatile.Read(ref _endPointTicks));
        set => Volatile.Write(ref _endPointTicks, value.Ticks);
    }

    private int _isLooping; // 0 = false, 1 = true
    public bool IsLooping
    {
        get => Volatile.Read(ref _isLooping) != 0;
        set => Volatile.Write(ref _isLooping, value ? 1 : 0);
    }

    private int _isPaused; // 0 = false, 1 = true
    public bool IsPaused
    {
        get => Volatile.Read(ref _isPaused) != 0;
        set => Volatile.Write(ref _isPaused, value ? 1 : 0);
    }

    /// <summary>Silence applied at the start of playback (after Play()) and
    /// re-applied on every loop iteration. Useful for staggering tracks in a
    /// preset and for adding breathing room between loop passes.</summary>
    private long _startDelayTicks;
    public TimeSpan StartDelay
    {
        get => new TimeSpan(Volatile.Read(ref _startDelayTicks));
        set => Volatile.Write(ref _startDelayTicks, value.Ticks);
    }

    // float exposed via Volatile.Int32 bit-pattern — same idiom as
    // MasterMixer.LocalVolume and BusMixer.Volume. Default 1.0f.
    private int _volumeBits = BitConverter.SingleToInt32Bits(1.0f);
    public float Volume
    {
        get => BitConverter.Int32BitsToSingle(Volatile.Read(ref _volumeBits));
        set => Volatile.Write(ref _volumeBits, BitConverter.SingleToInt32Bits(value));
    }

    private long _fadeOutDurationTicks;
    public TimeSpan FadeOutDuration
    {
        get => new TimeSpan(Volatile.Read(ref _fadeOutDurationTicks));
        set => Volatile.Write(ref _fadeOutDurationTicks, value.Ticks);
    }

    // Silence countdown — driven from Play() (initial delay) and from the
    // loop-back path in Read() (between iterations). Read() emits zeros
    // until it hits zero, then resumes at StartPoint.
    private int _startGapSamplesRemaining = 0;

    // Cross-thread stop/fade requests (UI thread writes, audio thread consumes)
    private int _pendingFadeOutSamples = 0;
    private int _immediateStopRequested = 0;
    private int _isManualFadingOut = 0;

    // Audio-thread-owned fade state
    private float _currentFadeMultiplier = 1.0f;
    private float _fadeStartMultiplier = 1.0f;
    private float _lastAppliedFadeMultiplier = 1.0f;
    private int _fadeSamplePosition = 0;
    private int _fadeSampleCount = 0;
    private enum FadeState { None, FadingIn, FadingOut }
    private FadeState _fadeState = FadeState.None;

    public Action? OnPlaybackStopped { get; set; }
    public event EventHandler<float[]>? AudioDataAvailable;

    public TrackSampleProvider(ISeekableSampleProvider source)
    {
        _source = source;
        EndPoint = _source.TotalTime;
    }

    public void Play(TimeSpan fadeInDuration)
    {
        _source.Position = StartPoint;
        Volatile.Write(ref _stoppedTriggered, 0);
        Volatile.Write(ref _immediateStopRequested, 0);
        Volatile.Write(ref _pendingFadeOutSamples, 0);
        Volatile.Write(ref _isManualFadingOut, 0);

        // Initial silence — applied before the first sample is heard so
        // presets can stagger track start times.
        if (StartDelay > TimeSpan.Zero)
        {
            _startGapSamplesRemaining = (int)(StartDelay.TotalSeconds * WaveFormat.SampleRate * WaveFormat.Channels);
        }
        else
        {
            _startGapSamplesRemaining = 0;
        }

        long fadeInSamples = fadeInDuration > TimeSpan.Zero
            ? (long)(fadeInDuration.TotalSeconds * WaveFormat.SampleRate * WaveFormat.Channels)
            : 0;

        if (fadeInSamples > 0)
        {
            _fadeState = FadeState.FadingIn;
            _fadeSampleCount = (int)Math.Min(int.MaxValue, fadeInSamples);
            _fadeSamplePosition = 0;
            _currentFadeMultiplier = 0.0f;
            _fadeStartMultiplier = 0.0f;
            _lastAppliedFadeMultiplier = 0.0f;
        }
        else
        {
            _fadeState = FadeState.None;
            _currentFadeMultiplier = 1.0f;
            _fadeStartMultiplier = 1.0f;
            _lastAppliedFadeMultiplier = 1.0f;
        }
    }

    public void Stop(TimeSpan fadeOutDuration)
    {
        long fadeSamplesLong = fadeOutDuration > TimeSpan.Zero
            ? (long)(fadeOutDuration.TotalSeconds * WaveFormat.SampleRate * WaveFormat.Channels)
            : 0;

        if (IsPaused || fadeOutDuration <= TimeSpan.Zero || fadeSamplesLong <= 0)
        {
            Volatile.Write(ref _immediateStopRequested, 1);
            TriggerStopped();
            return;
        }

        if (Volatile.Read(ref _isManualFadingOut) != 0 || Volatile.Read(ref _pendingFadeOutSamples) > 0)
        {
            return;
        }

        Volatile.Write(ref _pendingFadeOutSamples, (int)Math.Min(int.MaxValue, fadeSamplesLong));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (Volatile.Read(ref _immediateStopRequested) != 0)
        {
            TriggerStopped();
            return 0;
        }

        int pendingFadeOut = Interlocked.Exchange(ref _pendingFadeOutSamples, 0);
        if (pendingFadeOut > 0)
        {
            if (_lastAppliedFadeMultiplier <= 0f)
            {
                Volatile.Write(ref _immediateStopRequested, 1);
                TriggerStopped();
                return 0;
            }

            _fadeState = FadeState.FadingOut;
            Volatile.Write(ref _isManualFadingOut, 1);
            _fadeStartMultiplier = _lastAppliedFadeMultiplier;
            _fadeSampleCount = pendingFadeOut;
            _fadeSamplePosition = 0;
        }

        if (_fadeState == FadeState.FadingOut && _currentFadeMultiplier <= 0f)
        {
            TriggerStopped();
            return 0;
        }

        if (IsPaused)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        int samplesRead = 0;
        while (samplesRead < count)
        {
            // Start-delay gap: emit silence until the configured delay elapses.
            // Both the initial pre-roll (set in Play()) and the inter-loop gap
            // (set in BeginLoopReturn()) handle their own source seek BEFORE
            // entering the gap, so we never touch _source.Position here.
            if (_startGapSamplesRemaining > 0)
            {
                int gapToWrite = Math.Min(count - samplesRead, _startGapSamplesRemaining);
                Array.Clear(buffer, offset + samplesRead, gapToWrite);
                samplesRead += gapToWrite;
                _startGapSamplesRemaining -= gapToWrite;
                continue;
            }

            TimeSpan endPoint = EndPoint;
            bool hasFiniteEnd = endPoint < TimeSpan.MaxValue;
            long samplesRemaining;
            int samplesToRead;

            if (hasFiniteEnd)
            {
                TimeSpan currentPosition = _source.Position;
                if (currentPosition >= endPoint)
                {
                    if (IsLooping) { BeginLoopReturn(); continue; }
                    TriggerStopped();
                    break;
                }

                var timeRemaining = endPoint - currentPosition;
                samplesRemaining = (long)(timeRemaining.TotalSeconds * WaveFormat.SampleRate * WaveFormat.Channels);
                if (samplesRemaining <= 0)
                {
                    if (IsLooping) { BeginLoopReturn(); continue; }
                    TriggerStopped();
                    break;
                }

                samplesToRead = (int)Math.Min(count - samplesRead, samplesRemaining);
            }
            else
            {
                samplesRemaining = long.MaxValue;
                samplesToRead = count - samplesRead;
            }

            if (samplesToRead <= 0)
            {
                if (IsLooping) { BeginLoopReturn(); continue; }
                TriggerStopped();
                break;
            }

            int read = _source.Read(buffer, offset + samplesRead, samplesToRead);
            if (read == 0)
            {
                if (IsLooping) { BeginLoopReturn(); continue; }
                TriggerStopped();
                break;
            }

            float volume = Volume;
            long endFadeSamples = 0;
            if (_fadeState != FadeState.FadingOut && !IsLooping && hasFiniteEnd)
            {
                var fo = FadeOutDuration;
                if (fo > TimeSpan.Zero)
                {
                    endFadeSamples = (long)(fo.TotalSeconds * WaveFormat.SampleRate * WaveFormat.Channels);
                }
            }

            for (int i = 0; i < read; i++)
            {
                if (_fadeState == FadeState.FadingIn)
                {
                    _currentFadeMultiplier = (float)_fadeSamplePosition / _fadeSampleCount;
                    _fadeSamplePosition++;
                    if (_fadeSamplePosition >= _fadeSampleCount)
                    {
                        _fadeState = FadeState.None;
                        _currentFadeMultiplier = 1.0f;
                    }
                }
                else if (_fadeState == FadeState.FadingOut)
                {
                    _fadeSamplePosition++;
                    float progress = (float)_fadeSamplePosition / _fadeSampleCount;
                    _currentFadeMultiplier = Math.Max(0f, _fadeStartMultiplier * (1.0f - progress));
                    if (_fadeSamplePosition >= _fadeSampleCount || _currentFadeMultiplier <= 0.0f)
                    {
                        for (int j = i; j < read; j++) buffer[offset + samplesRead + j] = 0f;
                        _currentFadeMultiplier = 0f;
                        _lastAppliedFadeMultiplier = 0f;
                        read = i;
                        TriggerStopped();
                        break;
                    }
                }

                float effectiveFade = _currentFadeMultiplier;
                if (endFadeSamples > 0)
                {
                    long rem = samplesRemaining - i;
                    if (rem < endFadeSamples)
                    {
                        float endMult = rem <= 0 ? 0f : (float)rem / endFadeSamples;
                        effectiveFade = Math.Min(effectiveFade, endMult);
                    }
                }

                _lastAppliedFadeMultiplier = effectiveFade;
                buffer[offset + samplesRead + i] *= (volume * effectiveFade);
            }

            samplesRead += read;

            if (_fadeState == FadeState.FadingOut && _currentFadeMultiplier <= 0f)
            {
                break;
            }
        }

        if (samplesRead > 0 && AudioDataAvailable != null)
        {
            float[] data = new float[samplesRead];
            Array.Copy(buffer, offset, data, 0, samplesRead);
            AudioDataAvailable.Invoke(this, data);
        }

        return samplesRead;
    }

    private void BeginLoopReturn()
    {
        // Always rewind first; the gap (if any) then emits silence FROM this
        // newly-seeked position. Doing the seek up front avoids a stale read
        // after the gap on codecs that have lazy seek state (NLayer's MpegFile
        // in particular has returned 0 samples on the read immediately after
        // a Time = ... seek in some cases).
        _source.Position = StartPoint;
        if (StartDelay > TimeSpan.Zero)
        {
            _startGapSamplesRemaining = (int)(StartDelay.TotalSeconds * WaveFormat.SampleRate * WaveFormat.Channels);
        }
    }

    private int _stoppedTriggered;
    private void TriggerStopped()
    {
        if (Interlocked.Exchange(ref _stoppedTriggered, 1) == 0)
        {
            OnPlaybackStopped?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_source is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
