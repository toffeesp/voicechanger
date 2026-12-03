using System;
using System.Collections.Generic;

namespace VoiceChanger.Audio;

/// <summary>
/// Streaming fundamental-frequency (F0) tracker based on YIN
/// (de Cheveigné &amp; Kawahara, 2002).
///
/// The input is low-passed and decimated to ~11 kHz first: the fundamental and
/// the first few harmonics are all that pitch detection needs, and decimating
/// makes the difference function ~16x cheaper, so several trackers can run in
/// real time alongside the effect chain.
///
/// One estimate is produced every <see cref="HopSeconds"/> (~11.6 ms). Unvoiced
/// frames, silence and frames without a clear period report 0 Hz.
/// </summary>
public sealed class PitchTracker
{
    private const double Threshold = 0.15;      // YIN absolute threshold
    private const double MaxAperiodicity = 0.35; // above this a frame is unvoiced
    private const double SilenceRms = 0.003;    // ~ -50 dBFS

    private readonly int _decimation;
    private readonly double _rate;              // decimated sample rate
    private readonly int _window;
    private readonly int _tauMin;
    private readonly int _tauMax;
    private readonly int _hop;

    private readonly float[] _buf;
    private int _filled;
    private int _phase;
    private double _acc;

    private readonly double[] _diff;
    private readonly double[] _cmnd;

    private Lowpass _lp1;
    private Lowpass _lp2;

    public PitchTracker(int sampleRate, double minHz = 60.0, double maxHz = 600.0,
                        double windowSeconds = 0.035, double hopSeconds = 0.0116)
    {
        _decimation = Math.Max(1, (int)Math.Round(sampleRate / 11025.0));
        _rate = sampleRate / (double)_decimation;

        _window = (int)Math.Round(_rate * windowSeconds);
        _tauMin = Math.Max(2, (int)Math.Floor(_rate / maxHz));
        _tauMax = (int)Math.Ceiling(_rate / minHz);
        _hop = Math.Max(1, (int)Math.Round(_rate * hopSeconds));

        _buf = new float[_window + _tauMax + 2];
        _diff = new double[_tauMax + 2];
        _cmnd = new double[_tauMax + 2];

        double cutoff = Math.Min(2000.0, 0.4 * _rate);
        _lp1.Set(cutoff, sampleRate, 0.54119610);
        _lp2.Set(cutoff, sampleRate, 1.30656296);

        HopSeconds = _hop * _decimation / (double)sampleRate;
        // The estimate describes the centre of the analysis window, which trails
        // the newest input sample by about this much.
        LatencySeconds = (_window + _tauMax) * 0.5 * _decimation / sampleRate;

        HopSamples = _hop * _decimation;
        // Frame k compares x[j] with x[j + T] over a window starting at k * hop,
        // so the evidence is centred around W/2 + T/2 (T = period, ~tauMax/2).
        FrameCentreSamples = (int)Math.Round((_window * 0.5 + _tauMax * 0.25) * _decimation);
        FrameSpanSamples = (_window + _tauMax) * _decimation;
    }

    /// <summary>Input samples between consecutive estimates.</summary>
    public int HopSamples { get; }

    /// <summary>Input position (relative to frame k's first sample, k * HopSamples) an estimate describes.</summary>
    public int FrameCentreSamples { get; }

    /// <summary>Input samples one estimate needs (frame k is complete at k * HopSamples + this).</summary>
    public int FrameSpanSamples { get; }

    /// <summary>Time between two consecutive estimates.</summary>
    public double HopSeconds { get; }

    /// <summary>How far an estimate lags behind the most recent input sample.</summary>
    public double LatencySeconds { get; }

    /// <summary>
    /// Feeds samples. <paramref name="onFrame"/> is called once per hop with the
    /// detected F0 in Hz (0 = unvoiced) and a 0..1 confidence.
    /// </summary>
    public void Process(ReadOnlySpan<float> input, Action<float, float> onFrame)
    {
        for (int i = 0; i < input.Length; i++)
        {
            double y = _lp2.Process(_lp1.Process(input[i]));
            _acc += y;
            if (++_phase < _decimation) continue;

            _buf[_filled++] = (float)(_acc / _decimation);
            _phase = 0;
            _acc = 0.0;

            if (_filled < _window + _tauMax) continue;

            Analyse(out float hz, out float confidence);
            onFrame(hz, confidence);

            Array.Copy(_buf, _hop, _buf, 0, _filled - _hop);
            _filled -= _hop;
        }
    }

    private void Analyse(out float hz, out float confidence)
    {
        hz = 0f;
        confidence = 0f;

        double energy = 0.0;
        for (int j = 0; j < _window; j++) energy += _buf[j] * (double)_buf[j];
        if (Math.Sqrt(energy / _window) < SilenceRms) return;

        // Difference function and its cumulative-mean normalisation.
        _cmnd[0] = 1.0;
        double running = 0.0;
        for (int tau = 1; tau <= _tauMax; tau++)
        {
            double sum = 0.0;
            for (int j = 0; j < _window; j++)
            {
                double d = _buf[j] - _buf[j + tau];
                sum += d * d;
            }
            _diff[tau] = sum;
            running += sum;
            _cmnd[tau] = running > 0.0 ? sum * tau / running : 1.0;
        }

        // First dip below the threshold, followed down to its local minimum.
        int best = -1;
        for (int tau = _tauMin; tau < _tauMax; tau++)
        {
            if (_cmnd[tau] < Threshold)
            {
                while (tau + 1 < _tauMax && _cmnd[tau + 1] < _cmnd[tau]) tau++;
                best = tau;
                break;
            }
        }

        if (best < 0)
        {
            // No clear dip: fall back to the global minimum, if it is good enough.
            double min = double.MaxValue;
            for (int tau = _tauMin; tau < _tauMax; tau++)
            {
                if (_cmnd[tau] < min) { min = _cmnd[tau]; best = tau; }
            }
            if (best < 0 || min > MaxAperiodicity) return;
        }

        // Parabolic interpolation for sub-sample accuracy.
        double refined = best;
        if (best > 1 && best < _tauMax)
        {
            double a = _cmnd[best - 1], b = _cmnd[best], c = _cmnd[best + 1];
            double denom = a - 2.0 * b + c;
            if (Math.Abs(denom) > 1e-12)
                refined = best + Math.Clamp(0.5 * (a - c) / denom, -1.0, 1.0);
        }

        hz = (float)(_rate / refined);
        confidence = (float)Math.Clamp(1.0 - _cmnd[best], 0.0, 1.0);
    }

    /// <summary>Runs the tracker over a whole buffer and returns one F0 per hop.</summary>
    public static float[] Analyse(float[] data, int sampleRate, out double hopSeconds)
    {
        var tracker = new PitchTracker(sampleRate);
        var result = new List<float>(data.Length / 400 + 16);
        tracker.Process(data, (hz, conf) => result.Add(conf >= 0.5f ? hz : 0f));

        // Shift so that index i describes time i * hop (the tracker reports the
        // centre of its window, which lags the input).
        int lead = (int)Math.Round(tracker.LatencySeconds / tracker.HopSeconds);
        var aligned = new float[(int)Math.Ceiling(data.Length / (double)sampleRate / tracker.HopSeconds)];
        for (int i = 0; i < aligned.Length; i++)
        {
            int src = i - lead;
            if (src >= 0 && src < result.Count) aligned[i] = result[src];
        }
        hopSeconds = tracker.HopSeconds;
        return CleanContour(aligned);
    }

    /// <summary>
    /// Removes isolated single-frame detections and octave jumps so the plotted
    /// contour and the statistics are not skewed by tracking glitches.
    /// </summary>
    public static float[] CleanContour(float[] f0)
    {
        var o = (float[])f0.Clone();
        for (int i = 1; i < f0.Length - 1; i++)
        {
            float p = f0[i - 1], c = f0[i], n = f0[i + 1];
            if (c <= 0f) continue;
            if (p <= 0f && n <= 0f) { o[i] = 0f; continue; }   // lone blip
            float r = p > 0f ? p : n;
            float q = n > 0f ? n : p;
            double jump = Math.Abs(12.0 * Math.Log2(c / r));
            double jump2 = Math.Abs(12.0 * Math.Log2(c / q));
            if (jump > 9.0 && jump2 > 9.0) o[i] = 0f;            // octave error
        }
        return o;
    }

    private struct Lowpass
    {
        private double _b0, _b1, _b2, _a1, _a2, _z1, _z2;

        public void Set(double cutoff, double sampleRate, double q)
        {
            double w0 = 2.0 * Math.PI * cutoff / sampleRate;
            double cos = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * q);
            double a0 = 1.0 + alpha;
            _b0 = (1.0 - cos) * 0.5 / a0;
            _b1 = (1.0 - cos) / a0;
            _b2 = _b0;
            _a1 = -2.0 * cos / a0;
            _a2 = (1.0 - alpha) / a0;
        }

        public double Process(double x)
        {
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }
    }
}

/// <summary>Summary statistics of an F0 contour (voiced frames only).</summary>
public readonly record struct PitchStats(
    int VoicedFrames,
    double MedianHz,
    double LowHz,
    double HighHz,
    double FeminineShare,
    double AndrogynousShare,
    double SpreadSemitones)
{
    // Commonly used voice-training reference points. Perception also depends on
    // resonance, intonation and voice quality, so these are guides, not rules.
    public const double AndrogynousFromHz = 145.0;
    public const double FeminineFromHz = 175.0;

    public bool HasData => VoicedFrames >= 10;

    public static PitchStats From(IReadOnlyList<float> f0, int start = 0, int count = -1)
    {
        if (count < 0) count = f0.Count - start;
        var v = new List<float>(count);
        for (int i = start; i < start + count && i < f0.Count; i++)
            if (f0[i] > 0f) v.Add(f0[i]);
        if (v.Count == 0) return default;

        v.Sort();
        double Pct(double p) => v[Math.Clamp((int)Math.Round(p * (v.Count - 1)), 0, v.Count - 1)];

        int fem = 0, andro = 0;
        foreach (float x in v)
        {
            if (x >= FeminineFromHz) fem++;
            else if (x >= AndrogynousFromHz) andro++;
        }

        double lo = Pct(0.10), hi = Pct(0.90);
        return new PitchStats(
            v.Count,
            Pct(0.5),
            lo,
            hi,
            fem / (double)v.Count,
            andro / (double)v.Count,
            12.0 * Math.Log2(hi / Math.Max(lo, 1.0)));
    }

    public static string Zone(double hz) =>
        hz >= FeminineFromHz ? "feminine range"
        : hz >= AndrogynousFromHz ? "androgynous range"
        : "masculine range";
}
