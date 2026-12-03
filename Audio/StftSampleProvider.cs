using System;
using System.Collections.Generic;
using NAudio.Wave;

namespace VoiceChanger.Audio;

/// <summary>
/// Streaming short-time Fourier transform with Hann analysis and synthesis
/// windows at 4x overlap. Subclasses modify each frame's spectrum in
/// <see cref="ProcessSpectrum"/>; if they leave it untouched the stage is
/// transparent apart from a fixed delay of <see cref="LatencySamples"/>.
/// </summary>
public abstract class StftSampleProvider : ISampleProvider
{
    private const int Overlap = 4;
    private const int ScratchSize = 4096;

    protected readonly int N;
    protected readonly int Hop;
    protected readonly int Bins;
    protected readonly int SampleRate;

    private readonly ISampleProvider _source;
    private readonly int _mask;
    private readonly float[] _scratch = new float[ScratchSize];
    private readonly double[] _ring;
    private readonly double[] _window;
    private readonly double[] _outAccum;
    private readonly Queue<float> _output = new Queue<float>();
    private long _written;
    private long _processed;
    private bool _eof;

    // Hann analysis x Hann synthesis at hop N/4 sums to 3/2.
    private const double OlaNorm = 2.0 / 3.0;

    /// <summary>Real/imaginary parts of the current frame (bins 0..N/2 are used).</summary>
    protected readonly double[] Re;
    protected readonly double[] Im;

    protected StftSampleProvider(ISampleProvider source, int fftSize)
    {
        _source = source;
        N = fftSize;
        Hop = N / Overlap;
        Bins = N / 2 + 1;
        SampleRate = source.WaveFormat.SampleRate;
        _mask = N - 1;
        _ring = new double[N];
        _outAccum = new double[N];
        Re = new double[N];
        Im = new double[N];
        _window = new double[N];
        for (int i = 0; i < N; i++)
            _window[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / N);
        _processed = N;

        // The first block can only be emitted after a full frame has arrived, so
        // the output lags by N - Hop. Prime with that much silence so the stream
        // is a clean delayed copy rather than having a gap padded into it later.
        for (int i = 0; i < N - Hop; i++)
            _output.Enqueue(0f);
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>Fixed delay of the stage in samples.</summary>
    public int LatencySamples => N - Hop;

    /// <summary>Modify Re/Im (bins 0..N/2) of one analysis frame in place.</summary>
    protected abstract void ProcessSpectrum(double frameRms);

    public int Read(float[] buffer, int offset, int count)
    {
        if (!_eof)
        {
            int got = 0;
            while (got < count)
            {
                int want = Math.Min(ScratchSize, count - got);
                int r = _source.Read(_scratch, 0, want);
                if (r <= 0)
                {
                    _eof = true;
                    // Push one frame of silence through so the last real samples
                    // (still inside partial frames) come out instead of being lost.
                    for (int i = 0; i < N; i++) Push(0.0);
                    break;
                }
                for (int i = 0; i < r; i++) Push(_scratch[i]);
                got += r;
            }
        }

        int produced = 0;
        while (produced < count && _output.Count > 0)
            buffer[offset + produced++] = _output.Dequeue();

        if (produced == count) return count;
        if (_eof && _output.Count == 0) return produced; // real end of stream

        // Not done yet - pad with silence so playback never stops early.
        for (int i = produced; i < count; i++)
            buffer[offset + i] = 0f;
        return count;
    }

    private void Push(double x)
    {
        _ring[_written & _mask] = x;
        _written++;
        while (_written >= _processed)
        {
            ProcessFrame(_processed);
            _processed += Hop;
        }
    }

    private void ProcessFrame(long endPos)
    {
        double energy = 0.0;
        for (int i = 0; i < N; i++)
        {
            double x = _ring[(endPos - N + i) & _mask];
            energy += x * x;
            Re[i] = x * _window[i];
            Im[i] = 0.0;
        }
        Fft.Run(Re, Im, N, false);

        ProcessSpectrum(Math.Sqrt(energy / N));

        for (int k = Bins; k < N; k++)
        {
            Re[k] = Re[N - k];
            Im[k] = -Im[N - k];
        }
        Fft.Run(Re, Im, N, true);

        for (int n = 0; n < N; n++)
            _outAccum[n] += Re[n] * _window[n] * OlaNorm;

        for (int n = 0; n < Hop; n++)
            _output.Enqueue((float)_outAccum[n]);

        Array.Copy(_outAccum, Hop, _outAccum, 0, N - Hop);
        Array.Clear(_outAccum, N - Hop, Hop);
    }
}
