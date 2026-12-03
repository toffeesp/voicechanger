using System;
using NAudio.Wave;

namespace VoiceChanger.Audio;

/// <summary>
/// Transparent look-ahead peak limiter (ceiling −1 dBFS).
///
/// Unlike the previous tanh soft-clipper it never reshapes the waveform: it
/// computes the gain each sample needs, takes the minimum over a short
/// look-ahead window, and ramps the gain down smoothly over that window so it
/// has reached the required value by the time the peak comes out of the delay
/// line. The gain then recovers over ~60 ms. Below the ceiling the signal passes
/// untouched (apart from the fixed delay), so there is no added distortion.
/// </summary>
public sealed class PeakLimiterSampleProvider : ISampleProvider
{
    private const int L = 128;                  // look-ahead (2.9 ms at 44.1 kHz)
    private const float Ceiling = 0.891f;       // −1 dBFS

    /// <summary>Fixed delay introduced by the limiter, in samples.</summary>
    public const int LatencySamples = L - 1;

    private readonly ISampleProvider _source;
    private readonly double _release;

    private readonly float[] _delay = new float[L];
    private readonly double[] _box = new double[L];
    private double _boxSum = L;                 // starts at unity gain
    private readonly double[] _req = new double[L];
    private readonly int[] _dq = new int[L + 1];   // monotonic deque: ring slot of each entry
    private readonly long[] _dqIdx = new long[L + 1]; // …and its absolute sample index
    private int _dqHead, _dqTail, _dqCount;
    private long _n;
    private double _smoothed = 1.0;
    private int _tail = LatencySamples;

    public PeakLimiterSampleProvider(ISampleProvider source)
    {
        _source = source;
        _release = 1.0 - Math.Exp(-1.0 / (source.WaveFormat.SampleRate * 0.06));
        Array.Fill(_box, 1.0);
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);

        // At the end of the stream, feed silence through so the last samples
        // still in the delay line come out.
        if (read < count && _tail > 0)
        {
            int extra = Math.Min(count - read, _tail);
            Array.Clear(buffer, offset + read, extra);
            _tail -= extra;
            read += extra;
        }

        for (int i = 0; i < read; i++)
        {
            float x = buffer[offset + i];
            float a = x < 0 ? -x : x;
            double req = a > Ceiling ? Ceiling / a : 1.0;

            // Sliding-window minimum of the required gain (monotonic deque).
            while (_dqCount > 0 && _req[_dq[(_dqTail - 1 + (L + 1)) % (L + 1)]] >= req)
            {
                _dqTail = (_dqTail - 1 + (L + 1)) % (L + 1);
                _dqCount--;
            }
            int slot = (int)(_n % L);
            _req[slot] = req;
            _dq[_dqTail] = slot;
            _dqIdx[_dqTail] = _n;
            _dqTail = (_dqTail + 1) % (L + 1);
            _dqCount++;
            while (_dqIdx[_dqHead] <= _n - L)
            {
                _dqHead = (_dqHead + 1) % (L + 1);
                _dqCount--;
            }
            double min = _req[_dq[_dqHead]];

            // Instant attack (smoothed by the box filter below), slow release.
            _smoothed = min < _smoothed ? min : _smoothed + _release * (min - _smoothed);

            // Box filter of length L: the gain ramps down over exactly the
            // look-ahead, reaching the required value as the peak leaves the delay.
            _boxSum += _smoothed - _box[slot];
            _box[slot] = _smoothed;
            double gain = Math.Min(1.0, _boxSum / L);

            // Output the sample written L - 1 steps ago (the oldest in the ring).
            _delay[slot] = x;
            buffer[offset + i] = (float)(_delay[(int)((_n + 1) % L)] * gain);
            _n++;
        }
        return read;
    }
}
