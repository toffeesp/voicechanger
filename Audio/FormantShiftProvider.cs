using System;
using NAudio.Wave;

namespace VoiceChanger.Audio;

/// <summary>
/// Real-time formant (vocal-tract resonance) shifter.
///
/// The signal is analysed with a short-time Fourier transform. For each frame the
/// smooth spectral envelope of the vocal tract is estimated with a real cepstrum
/// (quefrency liftering). That separates the slowly varying formant structure
/// from the harmonic excitation of the voice far more cleanly than smoothing the
/// magnitude spectrum directly: the harmonic ripple is removed completely instead
/// of being partially averaged into the estimate (which is what made the earlier
/// version sound metallic and "warble" from frame to frame).
///
/// The envelope's frequency axis is then scaled by the resonance factor and the
/// frame is re-synthesised with its original phase. Only a smooth, real gain is
/// applied to the spectrum, so the operation behaves like a slowly varying
/// linear-phase EQ - the harmonic spacing (pitch) is untouched and there are no
/// phase-vocoder artefacts.
///
/// This stage runs on the ORIGINAL voice, before the pitch shifter: a low voice
/// has densely spaced harmonics that describe the envelope precisely, so the
/// warp is accurate (≈2–5 % on test vowels at 85–180 Hz, versus ≈11 % error when
/// it ran on the already-raised 200 Hz voice). PSOLA then carries the warped
/// envelope up to the new pitch unchanged.
///
/// A scale of 1.0 leaves the signal untouched (bit-transparent apart from the
/// fixed analysis latency).
/// </summary>
public sealed class FormantShiftProvider : StftSampleProvider
{
    private const int FftSize = 1024;

    // Gain limits for the envelope ratio (natural log). Stops a big warp from
    // turning a spectral valley into a resonant peak.
    private const double MaxBoost = 2.3;        // ~ +20 dB
    private const double MaxCut = -3.2;         // ~ -28 dB

    // Lifter cutoff as a fraction of the pitch period. Measured on test vowels
    // at 85–180 Hz: 0.8 resolves the formants best without letting the
    // harmonic comb leak in (0.9–1.0 broke F3 at 110 Hz).
    private const double LifterFactor = 0.80;

    private readonly double[] _mag;
    private readonly double[] _phase;
    private readonly double[] _logMag;
    private readonly double[] _logEnv;
    private readonly double[] _logEnvWarped;
    private readonly double[] _gain;

    // Pitch-adaptive lifter state
    private readonly int _lifterMin;
    private readonly int _lifterMax;
    private readonly int _lifterSearchMin;
    private readonly int _lifterSearchMax;
    private readonly double[] _medianScratch;
    private double _lifterCut;
    private readonly double _lifterCoeff;

    // The cepstral pitch peak is easily confused with the spectral-envelope
    // structure (or with a strong harmonic), so single frames are not trusted.
    // Only clear detections are kept and their median is used, which removes the
    // frame-to-frame cutoff flicker that used to modulate the timbre.
    private const int PitchHistory = 7;
    private readonly int[] _pitchHist = new int[PitchHistory];
    private readonly int[] _pitchSort = new int[PitchHistory];
    private int _pitchHistCount;
    private int _pitchHistPos;
    private int _pitchInvalidFrames;

    private readonly double _levelCoeff;         // slow loudness-match smoothing
    private readonly double _scaleCoeff;         // parameter smoothing per frame
    private readonly double _gainCoeff;          // gain-curve smoothing per frame
    private double _levelComp = 1.0;
    private double _scaleSmoothed = 1.0;

    private volatile float _scale = 1.0f;

    public FormantShiftProvider(ISampleProvider source) : base(source, FftSize)
    {
        _mag = new double[Bins];
        _phase = new double[Bins];
        _logMag = new double[Bins];
        _logEnv = new double[Bins];
        _logEnvWarped = new double[Bins];
        _gain = new double[Bins];

        int sr = SampleRate;
        // The cepstral lifter decides how much spectral detail is treated as
        // "vocal tract" rather than "pitch". It must sit below the pitch period
        // (1/F0) of the speaker, otherwise the harmonic comb leaks into the
        // envelope and the effect turns metallic. It is made adaptive in
        // EstimateEnvelope(); these are just the safety limits. The upper limit
        // used to be 5.5 ms, which over-smoothed every voice below ~145 Hz and
        // blurred F1 into F2; it now covers voices down to ~80 Hz.
        _lifterMin = Math.Clamp((int)Math.Round(sr * 0.0015), 24, N / 4);
        _lifterMax = Math.Clamp((int)Math.Round(sr * 0.0125), 48, N / 2 - 8);
        // Below ~2.2 ms the cepstrum is dominated by the spectral envelope itself
        // rather than by the pitch period, so a "peak" there is not a pitch.
        _lifterSearchMin = Math.Clamp((int)Math.Round(sr * 0.0022), 48, N / 4);
        _lifterSearchMax = Math.Min(N / 2 - 4, (int)(sr * 0.0125));
        _lifterCut = sr * 0.0045;                // until the first pitch is found
        _medianScratch = new double[N / 2];

        double hopSeconds = Hop / (double)sr;
        _levelCoeff = 1.0 - Math.Exp(-hopSeconds / 0.25);   // ~250 ms
        _scaleCoeff = 1.0 - Math.Exp(-hopSeconds / 0.03);   // ~30 ms
        _gainCoeff = 1.0 - Math.Exp(-hopSeconds / 0.040);   // ~40 ms
        _lifterCoeff = 1.0 - Math.Exp(-hopSeconds / 0.04);  // ~40 ms

        // Start from unity so playback does not fade in over the first frames.
        Array.Fill(_gain, 1.0);
    }

    /// <summary>Fixed delay introduced by this stage, in samples.</summary>
    public const int Latency = FftSize - FftSize / 4;

    /// <summary>Formant / resonance scale factor (1.0 = unchanged).</summary>
    public float Resonance
    {
        get => _scale;
        set => _scale = Math.Clamp(value, 0.45f, 3.0f);
    }

    protected override void ProcessSpectrum(double frameRms)
    {
        _scaleSmoothed += _scaleCoeff * (_scale - _scaleSmoothed);
        if (Math.Abs(_scale - 1.0f) < 1e-6f && Math.Abs(_scaleSmoothed - 1.0) < 1e-4) _scaleSmoothed = 1.0;
        double s = _scaleSmoothed;

        if (s == 1.0)
        {
            // Neutral: pass the frame through, easing any loudness correction out.
            Array.Fill(_gain, 1.0);
            _levelComp += _levelCoeff * (1.0 - _levelComp);
            if (Math.Abs(_levelComp - 1.0) < 1e-6) _levelComp = 1.0;
            if (_levelComp != 1.0)
                for (int k = 0; k < Bins; k++) { Re[k] *= _levelComp; Im[k] *= _levelComp; }
            return;
        }

        for (int k = 0; k < Bins; k++)
        {
            double re = Re[k], im = Im[k];
            double m = Math.Sqrt(re * re + im * im);
            _mag[k] = m;
            _phase[k] = Math.Atan2(im, re);
            _logMag[k] = Math.Log(Math.Max(m, 1e-9));
        }

        EstimateEnvelope();
        WarpEnvelope(s);
        ComputeGains();
        TrackLoudness(frameRms);

        for (int k = 0; k < Bins; k++)
        {
            double g = _mag[k] * _gain[k] * _levelComp;
            Re[k] = g * Math.Cos(_phase[k]);
            Im[k] = g * Math.Sin(_phase[k]);
        }
    }

    /// <summary>
    /// Real-cepstrum envelope estimation. The log magnitude spectrum is made
    /// symmetric, transformed to the quefrency domain, liftered and transformed
    /// back. The lifter cutoff is placed just below the speaker's pitch period
    /// (found from the cepstrum itself) so the harmonic comb is removed while as
    /// much formant detail as possible is kept.
    /// </summary>
    private void EstimateEnvelope()
    {
        for (int k = 0; k < N; k++)
        {
            Re[k] = _logMag[k <= N / 2 ? k : N - k];
            Im[k] = 0.0;
        }
        Fft.Run(Re, Im, N, true);          // cepstrum (scaled by 1/N)

        int pitchQ = FindPitchQuefrency(Re);
        if (pitchQ > 0)
        {
            PushPitch(pitchQ);
            _pitchInvalidFrames = 0;
        }
        else if (++_pitchInvalidFrames > 120)   // ~0.7 s without a clear pitch
        {
            _pitchHistCount = 0;                // forget the previous phrase
            _pitchHistPos = 0;
        }

        if (_pitchHistCount > 0)
        {
            double target = Math.Clamp(LifterFactor * MedianPitch(), _lifterMin, _lifterMax);
            _lifterCut += _lifterCoeff * (target - _lifterCut);
        }
        // No clear pitch yet: hold the previous cutoff instead of jumping to a
        // default, so unvoiced consonants do not drag the envelope around.

        double cut = _lifterCut;
        for (int k = 0; k < N; k++)
        {
            int q = k <= N / 2 ? k : N - k;
            double w = q < cut ? 0.5 * (1.0 + Math.Cos(Math.PI * q / cut)) : 0.0;
            Re[k] *= w;
            Im[k] *= w;
        }
        Fft.Run(Re, Im, N, false);         // back to a smooth log spectrum

        for (int k = 0; k < Bins; k++)
            _logEnv[k] = Re[k];
    }

    /// <summary>
    /// Finds the pitch period (in quefrency samples) from a real cepstrum.
    /// Returns 0 when the frame has no clear periodicity (unvoiced / silence).
    /// </summary>
    private int FindPitchQuefrency(double[] cep)
    {
        int lo = _lifterSearchMin;
        int hi = _lifterSearchMax;
        if (hi <= lo + 8) return 0;

        int best = 0;
        double max = 0.0;
        for (int q = lo; q < hi; q++)
        {
            if (cep[q] > max) { max = cep[q]; best = q; }
        }
        if (best == 0 || max <= 0.0) return 0;

        // The maximum of the low-quefrency tail is the spectral envelope, not a
        // pitch. Require a real local maximum so a peak that is still rising at
        // the edge of the search range is rejected.
        if (cep[best] <= cep[best - 1] || cep[best] < cep[best + 1]) return 0;

        // Require the peak to stand out from the rest of the cepstrum, otherwise
        // a noisy frame would produce a random (and unstable) cutoff.
        int n = 0;
        for (int q = lo; q < hi; q += 2) _medianScratch[n++] = cep[q];
        Array.Sort(_medianScratch, 0, n);
        double median = _medianScratch[n / 2];
        if (max < 4.0 * Math.Max(median, 1e-8)) return 0;

        return best;
    }

    private void PushPitch(int quefrency)
    {
        _pitchHist[_pitchHistPos] = quefrency;
        _pitchHistPos = (_pitchHistPos + 1) % PitchHistory;
        if (_pitchHistCount < PitchHistory) _pitchHistCount++;
    }

    private int MedianPitch()
    {
        Array.Copy(_pitchHist, _pitchSort, _pitchHistCount);
        Array.Sort(_pitchSort, 0, _pitchHistCount);
        return _pitchSort[_pitchHistCount / 2];
    }

    /// <summary>Rescale the envelope's frequency axis: E'(f) = E(f / s).</summary>
    private void WarpEnvelope(double s)
    {
        // Continue the high-frequency roll-off when we sample past Nyquist
        // (only happens for s &lt; 1) instead of flattening the top octaves.
        int edge = Bins - 1;
        double slope = (_logEnv[edge] - _logEnv[edge - 32]) / 32.0;
        if (slope > 0.0) slope = 0.0;
        double floor = _logEnv[edge] - 7.0;   // ~ -60 dB below the top bin

        double inv = 1.0 / s;
        for (int k = 0; k < Bins; k++)
        {
            double pos = k * inv;
            if (pos < edge)
            {
                int i = (int)pos;
                double f = pos - i;
                _logEnvWarped[k] = _logEnv[i] + (_logEnv[i + 1] - _logEnv[i]) * f;
            }
            else
            {
                double v = _logEnv[edge] + slope * (pos - edge);
                _logEnvWarped[k] = v < floor ? floor : v;
            }
        }
    }

    private void ComputeGains()
    {
        for (int k = 0; k < Bins; k++)
        {
            double g = _logEnvWarped[k] - _logEnv[k];
            if (g > MaxBoost) g = MaxBoost;
            else if (g < MaxCut) g = MaxCut;
            double target = Math.Exp(g);

            // Slight temporal smoothing keeps the gain curve from flickering
            // with the frame rate, which would otherwise add a faint buzz.
            _gain[k] += _gainCoeff * (target - _gain[k]);
        }
    }

    /// <summary>
    /// Slowly match the output level to the input level so that moving the
    /// resonance slider changes timbre, not loudness. The time constant is long
    /// enough that it cannot pump with individual phonemes.
    /// </summary>
    private void TrackLoudness(double frameRms)
    {
        // Pauses must not drag the compensation down: a frame of silence has no
        // loudness to match, so the previous value is held. Without this the
        // first word after every pause would come in several dB too quiet.
        if (frameRms < 1e-4) return;

        double inPow = 0.0, outPow = 0.0;
        for (int k = 0; k < Bins; k++)
        {
            double w = (k == 0 || k == Bins - 1) ? 0.5 : 1.0;
            double m = _mag[k];
            inPow += w * m * m;
            double mo = m * _gain[k];
            outPow += w * mo * mo;
        }

        double ratio = Math.Sqrt(inPow / Math.Max(outPow, 1e-12));
        ratio = Math.Clamp(ratio, 0.5, 2.0);
        _levelComp += _levelCoeff * (ratio - _levelComp);
    }
}
