using System;
using NAudio.Wave;

namespace VoiceChanger.Audio;

/// <summary>
/// Real-time TD-PSOLA (time-domain pitch-synchronous overlap-add) pitch shifter
/// with built-in intonation control.
///
/// The voice is cut into grains centred on its glottal pulses ("pitch marks"),
/// each two pitch periods long. To raise the pitch the same grains are simply
/// re-laid at a shorter spacing; to lower it, at a longer one. Every grain keeps
/// the vocal-tract response of the original pulse, so the formants stay where
/// they are and no spectral correction is needed afterwards. Unvoiced sounds
/// (s, sh, f, t, k …) have no pitch and are copied through untouched, so
/// fricatives keep their natural colour and plosives are not smeared.
///
/// Compared with the previous WSOLA + resampling + formant-compensation chain
/// this removes the doubled/smeared plosives at large shifts, the buzz on noisy
/// consonants, and the large envelope correction that was needed to undo the
/// resampler's formant drag.
///
/// At a ratio of 1.0 the grains are laid back exactly where they came from and
/// their half-Hann windows are complementary, so the stage is transparent.
/// </summary>
public sealed class PsolaPitchShifter : ISampleProvider
{
    private const double MinHz = 60.0;
    private const double MaxHz = 500.0;

    private const int InCapacity = 1 << 17;
    private const int InMask = InCapacity - 1;
    private const int OutCapacity = 1 << 16;
    private const int OutMask = OutCapacity - 1;
    private const int FrameCapacity = 1 << 12;
    private const int FrameMask = FrameCapacity - 1;
    private const int MarkCapacity = 1 << 12;
    private const int MarkMask = MarkCapacity - 1;
    private const int ReadChunk = 256;

    private readonly ISampleProvider _source;
    private readonly int _sr;
    private readonly int _minPeriod;
    private readonly int _maxPeriod;
    private readonly int _maxHalf;            // longest half-grain
    private readonly int _unvoicedHop;
    private readonly int _readAhead;
    private readonly float[] _scratch = new float[ReadChunk];

    // ---- input (absolute indices) ----
    private readonly float[] _in = new float[InCapacity];
    private readonly float[] _lp = new float[InCapacity];   // low-passed copy for pulse picking
    private long _inWritten;
    private long _validEnd = long.MaxValue;
    private bool _sourceDone;
    private Biquad _lp1;

    // ---- pitch frames ----
    private readonly PitchTracker _tracker;
    private readonly Action<float, float> _onFrame;
    private readonly float[] _frameHz = new float[FrameCapacity];
    private long _frames;

    // ---- pitch marks ----
    private readonly long[] _markPos = new long[MarkCapacity];
    private readonly bool[] _markVoiced = new bool[MarkCapacity];
    private readonly int[] _markPeriod = new int[MarkCapacity];
    private long _markCount;

    // ---- synthesis ----
    private double _ts;                       // next synthesis mark
    private long _sel;                        // analysis mark in use
    private readonly double[] _acc = new double[OutCapacity];
    private long _emitted;
    private long _finalEnd;
    private bool _started;
    private bool _done;

    // ---- ratio / intonation ----
    private double _ratio = 1.0;
    private double _ratioSmoothed = 1.0;
    private volatile float _intonation = 1f;
    private const int History = 256;
    private readonly float[] _hist = new float[History];
    private readonly float[] _sort = new float[History];
    private int _histCount, _histPos, _sinceCentre;
    private float _centre;
    private double _goal, _offset;
    private long _lastVoicedAt = long.MinValue;

    public PsolaPitchShifter(ISampleProvider source)
    {
        _source = source;
        _sr = source.WaveFormat.SampleRate;
        _minPeriod = (int)Math.Floor(_sr / MaxHz);
        _maxPeriod = (int)Math.Ceiling(_sr / MinHz);
        _maxHalf = (int)Math.Ceiling(_maxPeriod * 1.2) + 2;
        _unvoicedHop = (int)Math.Round(_sr * 0.006);

        // Short window and fine hop: voicing decisions need to follow consonant
        // boundaries closely, and every frame of look-ahead is monitor latency.
        _tracker = new PitchTracker(_sr, MinHz, MaxHz, windowSeconds: 0.020, hopSeconds: 0.005);
        _onFrame = (hz, conf) => _frameHz[_frames++ & FrameMask] = conf >= 0.5f ? hz : 0f;

        // Worst case input needed beyond the synthesis position: the nearest mark
        // (≤ half a grain on), one maximal period to its successor, and the pitch
        // frames centred there (window + one hop either side).
        _readAhead = _maxHalf / 2 + _maxPeriod
                     + _tracker.FrameSpanSamples - _tracker.FrameCentreSamples + 3 * _tracker.HopSamples / 2 + 2;

        _lp1.SetLowpass(1500.0, _sr, 0.7071);

        _markPos[0] = 0;
        _markVoiced[0] = false;
        _markPeriod[0] = _unvoicedHop;
        _markCount = 1;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>Pitch shift in semitones.</summary>
    public float Semitones
    {
        get => (float)(12.0 * Math.Log2(_ratio));
        set
        {
            _ratio = Math.Pow(2.0, Math.Clamp(value, -24f, 24f) / 12.0);
            if (!_started) _ratioSmoothed = _ratio; // no glide at the start
        }
    }

    /// <summary>Melody scale: 1.0 = as spoken, 1.5 = 50 % wider pitch movement.</summary>
    public float Intonation
    {
        get => _intonation;
        set => _intonation = Math.Clamp(value, 1f, 2f);
    }

    /// <summary>
    /// Fixed delay of the stage in samples (output sample n corresponds to input
    /// sample n): the stage is time-aligned, so this is 0.
    /// </summary>
    public const int LatencySamples = 0;

    // ===================================================================
    // Output
    // ===================================================================

    public int Read(float[] buffer, int offset, int count)
    {
        int produced = 0;
        while (produced < count)
        {
            long avail = _finalEnd - _emitted;
            if (avail <= 0)
            {
                if (_done || !SynthesiseGrain()) break;
                continue;
            }

            int n = (int)Math.Min(avail, count - produced);
            for (int i = 0; i < n; i++)
            {
                int idx = (int)(_emitted & OutMask);
                buffer[offset + produced + i] = (float)_acc[idx];
                _acc[idx] = 0.0;
                _emitted++;
            }
            produced += n;
        }
        return produced;
    }

    // ===================================================================
    // Input and pitch analysis
    // ===================================================================

    private void EnsureInput(long end)
    {
        while (_inWritten < end)
        {
            int n;
            if (_sourceDone)
            {
                n = (int)Math.Min(ReadChunk, end - _inWritten);
                Array.Clear(_scratch, 0, n);
            }
            else
            {
                n = _source.Read(_scratch, 0, ReadChunk);
                if (n <= 0)
                {
                    _sourceDone = true;
                    _validEnd = _inWritten;
                    continue;
                }
            }

            for (int i = 0; i < n; i++)
            {
                long k = _inWritten + i;
                _in[k & InMask] = _scratch[i];
                _lp[k & InMask] = (float)_lp1.Process(_scratch[i]);
            }
            _inWritten += n;
            _tracker.Process(_scratch.AsSpan(0, n), _onFrame);
        }
    }

    private float In(long i) => i < 0 ? 0f : _in[i & InMask];
    private float Lp(long i) => i < 0 ? 0f : _lp[i & InMask];

    private float FrameHz(long k)
    {
        if (k < 0) k = 0;
        EnsureInput(k * _tracker.HopSamples + _tracker.FrameSpanSamples + 1);
        return k < _frames ? _frameHz[k & FrameMask] : 0f;
    }

    /// <summary>
    /// Voicing and period (samples) around input position <paramref name="p"/>.
    /// Voicing has hysteresis: starting needs two of three frames, but an
    /// ongoing voiced stretch continues on one, so a single missed frame in the
    /// middle of a vowel does not briefly drop the shift (an audible blip).
    /// </summary>
    private (bool voiced, int period) PitchAt(long p, bool wasVoiced)
    {
        long k = (long)Math.Round((p - _tracker.FrameCentreSamples) / (double)_tracker.HopSamples);
        float a = FrameHz(k - 1), b = FrameHz(k), c = FrameHz(k + 1);

        // Majority vote over three frames, median of the voiced ones.
        int votes = (a > 0 ? 1 : 0) + (b > 0 ? 1 : 0) + (c > 0 ? 1 : 0);
        if (votes < (wasVoiced ? 1 : 2)) return (false, _unvoicedHop);

        float hz;
        if (votes == 3) hz = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
        else hz = b > 0 ? b : (a > 0 ? a : c);

        int period = (int)Math.Round(_sr / hz);
        return (true, Math.Clamp(period, _minPeriod, _maxPeriod));
    }

    // ===================================================================
    // Pitch marks
    // ===================================================================

    private long MarkPos(long i) => _markPos[i & MarkMask];
    private bool MarkVoiced(long i) => _markVoiced[i & MarkMask];

    private void AddMark(long pos, bool voiced, int period)
    {
        long i = _markCount++;
        _markPos[i & MarkMask] = pos;
        _markVoiced[i & MarkMask] = voiced;
        _markPeriod[i & MarkMask] = period;
    }

    private void NextMark()
    {
        long last = _markCount - 1;
        long m = MarkPos(last);
        bool lastVoiced = MarkVoiced(last);
        int lastT = _markPeriod[last & MarkMask];

        var (voiced, T) = PitchAt(m + (lastVoiced ? lastT : _unvoicedHop), lastVoiced);
        if (!voiced)
        {
            AddMark(m + _unvoicedHop, false, _unvoicedHop);
            return;
        }

        long c;
        if (lastVoiced)
        {
            // Continue the pulse train: the next pulse is about one period on and
            // looks like the current one. Cross-correlation keeps the marks on the
            // same point of every cycle. (Snapping to the nearest peak was tried
            // and measured worse: it hops between similar peaks and adds jitter.)
            long lo = m + (int)(0.8 * T), hi = m + (int)Math.Ceiling(1.2 * T);
            int half = T / 2;
            EnsureInput(hi + half + 2);

            double e0 = 0.0;
            for (int i = -half; i < half; i++) { double v = Lp(m + i); e0 += v * v; }

            c = m + T;
            double best = double.NegativeInfinity;
            for (long d = lo; d <= hi; d++)
            {
                double num = 0.0, e1 = 0.0;
                for (int i = -half; i < half; i++)
                {
                    double v = Lp(d + i);
                    num += Lp(m + i) * v;
                    e1 += v * v;
                }
                double score = num / Math.Sqrt(e0 * e1 + 1e-18);
                if (score > best) { best = score; c = d; }
            }
        }
        else
        {
            // Voicing onset: centre the first grain on the strongest pulse in the
            // next period. Correlation then keeps later marks on the same point
            // of each cycle (measured to stay within ~1.5 % of a period of the
            // pulse peak, so they do not drift).
            long lo = m + _unvoicedHop / 2;
            long hi = Math.Min(lo + T, m + _maxHalf - 2);
            EnsureInput(hi + 2);

            double max = double.NegativeInfinity, min = double.PositiveInfinity;
            long at = lo, at2 = lo;
            for (long d = lo; d <= hi; d++)
            {
                double v = Lp(d);
                if (v > max) { max = v; at = d; }
                if (v < min) { min = v; at2 = d; }
            }
            c = max >= -min ? at : at2;
        }

        c = Math.Clamp(c, m + _minPeriod / 2 + 1, m + _maxHalf - 1);
        AddMark(c, true, T);
    }


    // ===================================================================
    // Synthesis
    // ===================================================================

    private bool SynthesiseGrain()
    {
        _started = true;

        // Read ahead by a fixed amount rather than "just enough". The amount the
        // mark search needs varies with voicing and pitch; pulling it on demand
        // makes input consumption bursty, which starves the live-monitor buffer.
        if (!_sourceDone) EnsureInput((long)_ts + _readAhead);

        if (_sourceDone && _ts > _validEnd + _maxHalf)
        {
            _done = true;
            _finalEnd = Math.Max(_finalEnd, _validEnd);
            return _finalEnd > _emitted;
        }

        // Analysis mark nearest to the synthesis position, plus its successor.
        while (MarkPos(_markCount - 1) <= _ts) NextMark();
        while (_sel + 1 < _markCount &&
               Math.Abs(MarkPos(_sel + 1) - _ts) <= Math.Abs(MarkPos(_sel) - _ts))
        {
            _sel++;
            if (_sel + 1 >= _markCount) NextMark();
        }
        if (_sel + 1 >= _markCount) NextMark();

        long a = MarkPos(_sel);
        int tr = (int)Math.Min(MarkPos(_sel + 1) - a, _maxHalf);
        int tl = _sel > 0 ? (int)Math.Min(a - MarkPos(_sel - 1), _maxHalf) : tr;
        bool voiced = MarkVoiced(_sel);
        EnsureInput(a + tr + 1);

        double ratio = UpdateRatio(voiced, tr, a);
        double r = voiced ? ratio : 1.0;
        // Power-preserving: r times as many pulses per second, each 1/sqrt(r) as loud.
        double g = voiced ? 1.0 / Math.Sqrt(r) : 1.0;

        long centre = (long)Math.Round(_ts);
        for (int j = -tl; j < tr; j++)
        {
            double w = j < 0
                ? 0.5 - 0.5 * Math.Cos(Math.PI * (j + tl) / tl)
                : 0.5 + 0.5 * Math.Cos(Math.PI * j / tr);
            long o = centre + j;
            if (o < _emitted) continue;
            _acc[o & OutMask] += g * w * In(a + j);
        }

        _ts += voiced ? tr / r : tr;

        // Everything left of the next grain's earliest possible start is final.
        long safe = (long)Math.Floor(_ts - 0.5) - _maxHalf;
        if (safe > _finalEnd) _finalEnd = Math.Min(safe, _validEnd);
        return true;
    }

    /// <summary>Smoothed pitch ratio including the intonation offset.</summary>
    private double UpdateRatio(bool voiced, int period, long at)
    {
        double amount = _intonation;
        if (voiced)
        {
            float st = (float)(12.0 * Math.Log2(_sr / (double)period / 100.0));
            _hist[_histPos] = st;
            _histPos = (_histPos + 1) % History;
            if (_histCount < History) _histCount++;
            if (++_sinceCentre >= 4 || _histCount < 16)
            {
                _sinceCentre = 0;
                Array.Copy(_hist, _sort, _histCount);
                Array.Sort(_sort, 0, _histCount);
                _centre = _sort[_histCount / 2];
            }

            double dev = st - _centre;
            if (_histCount >= 12 && Math.Abs(dev) <= 8.0)
                _goal = Math.Clamp((amount - 1.0) * dev, -5.0, 5.0);
            _lastVoicedAt = at;
        }
        else if (at - _lastVoicedAt > _sr * 0.09)
        {
            _goal *= Math.Exp(-period / (_sr * 0.15)); // ease back in pauses
        }
        if (amount <= 1.0001) _goal = 0.0;

        double step = period / (double)_sr;
        _offset += (1.0 - Math.Exp(-step / 0.035)) * (_goal - _offset);
        double target = _ratio * Math.Pow(2.0, _offset / 12.0);
        _ratioSmoothed += (1.0 - Math.Exp(-step / 0.020)) * (target - _ratioSmoothed);
        return _ratioSmoothed;
    }

    private struct Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2, _z1, _z2;

        public void SetLowpass(double cutoff, double sampleRate, double q)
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
