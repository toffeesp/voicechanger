using System;
using NAudio.Wave;

namespace VoiceChanger.Audio;

/// <summary>
/// Adaptive jitter buffer between the microphone callback (producer,
/// <see cref="Write"/>) and the playback thread (consumer, <see cref="Read"/>).
///
/// The microphone delivers audio in bursts (one buffer every ~20 ms) while the
/// output pulls at its own pace, so a plain FIFO regularly runs dry for a few
/// samples and drops in silence - an audible click. This buffer:
///  * pre-fills to a small target before it starts playing,
///  * on an underrun bridges only the missing samples (decaying smoothly to
///    zero, then fading back in) instead of stopping to re-buffer, so a late
///    microphone packet costs a few milliseconds of latency, not a dropout,
///  * once a second checks the lowest fill level it saw; if the buffer never
///    came close to empty, the surplus is skipped (with a 2 ms crossfade) so
///    latency drifts back down after a hiccup.
///
/// <see cref="Read"/> always returns <paramref name="count"/> samples so the
/// downstream <see cref="WaveOutEvent"/> never treats silence as end-of-stream.
/// </summary>
public sealed class LiveMicProvider : ISampleProvider
{
    private const int Fade = 96;                // ~2 ms

    private readonly float[] _buf;
    private readonly int _target;               // initial pre-fill
    private readonly int _safety;               // lowest level we want to keep
    private readonly int _slack;                // surplus tolerated before trimming
    private readonly int _checkEvery;
    private int _read, _write, _count;
    private bool _primed;
    private int _fadeIn;
    private int _xfade;
    private int _xfadeFrom;
    private float _last;
    private int _minLevel = int.MaxValue;
    private int _sinceCheck;
    private readonly object _lock = new object();

    public WaveFormat WaveFormat { get; }

    public LiveMicProvider(int sampleRate, int capacity = 8192)
    {
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        _buf = new float[Math.Max(4096, capacity)];
        _target = (int)(sampleRate * 0.030);
        _safety = (int)(sampleRate * 0.012);
        _slack = (int)(sampleRate * 0.010);
        _checkEvery = sampleRate;
    }

    /// <summary>How many times the buffer ran dry (for diagnostics).</summary>
    public int Underruns { get; private set; }

    public void Write(float[] src, int offset, int count)
    {
        lock (_lock)
        {
            for (int i = 0; i < count; i++)
            {
                if (_count == _buf.Length) { _read = (_read + 1) % _buf.Length; _count--; }
                _buf[_write] = src[offset + i];
                _write = (_write + 1) % _buf.Length;
                _count++;
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            if (!_primed)
            {
                if (_count < _target)
                {
                    FillSilence(buffer, offset, count);
                    return count;
                }
                _primed = true;
                _fadeIn = Fade;
            }

            int n = Math.Min(count, _count);
            for (int i = 0; i < n; i++)
            {
                float v = _buf[_read];
                _read = (_read + 1) % _buf.Length;
                if (_xfade > 0)
                {
                    // Crossfade from where we were to where we skipped to.
                    float t = 1f - _xfade / (float)Fade;
                    v = _buf[_xfadeFrom] * (1f - t) + v * t;
                    _xfadeFrom = (_xfadeFrom + 1) % _buf.Length;
                    _xfade--;
                }
                else if (_fadeIn > 0) { v *= 1f - _fadeIn / (float)Fade; _fadeIn--; }
                buffer[offset + i] = v;
            }
            _count -= n;
            if (n > 0) _last = buffer[offset + n - 1];

            if (n < count)
            {
                Underruns++;
                FillSilence(buffer, offset + n, count - n);
                _fadeIn = Fade;
            }

            TrimLatency(count);
            return count;
        }
    }

    private void TrimLatency(int consumed)
    {
        if (_count < _minLevel) _minLevel = _count;
        _sinceCheck += consumed;
        if (_sinceCheck < _checkEvery) return;

        if (_minLevel > _safety + _slack && _xfade == 0 && _fadeIn == 0)
        {
            int drop = _minLevel - _safety;
            _xfadeFrom = _read;
            _read = (_read + drop) % _buf.Length;
            _count -= drop;
            _xfade = Fade;
        }
        _minLevel = int.MaxValue;
        _sinceCheck = 0;
    }

    private void FillSilence(float[] buffer, int offset, int count)
    {
        for (int i = 0; i < count; i++)
        {
            _last *= 0.96f;                       // ~0.5 ms decay to zero
            buffer[offset + i] = Math.Abs(_last) < 1e-6f ? 0f : _last;
        }
    }
}
