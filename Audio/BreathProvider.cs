using System;
using NAudio.Wave;

namespace VoiceChanger.Audio;

/// <summary>
/// Breathiness. Feminine voices typically have a less complete glottal closure:
/// weaker upper harmonics and more turbulent (aspiration) noise in the upper
/// spectrum. Both are synthesised from each frame's own spectral envelope, so
/// the noise sits under the same formants as the voice and follows its loudness.
///
/// This stage runs AFTER the PSOLA pitch shifter: PSOLA repeats grains, which
/// would turn noise added before it into a periodic buzz. A 512-point frame is
/// enough to shape noise, and halves the latency of a second 1024-point stage.
///
/// At 0 % the stage is transparent apart from its fixed delay.
/// </summary>
public sealed class BreathProvider : StftSampleProvider
{
    private const int FftSize = 512;

    // Calibrated on a synthetic 200 Hz vowel: 3-7 kHz harmonic-to-noise ratio is
    // ~17 dB at 25 %, ~9 dB at 50 % and ~1 dB (whispery) at 100 %.
    private const double NoiseLevel = 1.35;
    private const double Tilt = 0.55;           // up to ~ -4.8 dB on high harmonics

    private readonly double[] _mag;
    private readonly double[] _phase;
    private readonly double[] _logEnv;
    private readonly double[] _weight;
    private readonly double[] _noise;
    private readonly double[] _tilt;
    private readonly int _lifterCut;
    private readonly double _smoothCoeff;
    private readonly double _levelCoeff;
    private double _levelComp = 1.0;
    private double _smoothed;
    private uint _rng = 0x9E3779B9u;

    private volatile float _amount;

    public BreathProvider(ISampleProvider source) : base(source, FftSize)
    {
        _mag = new double[Bins];
        _phase = new double[Bins];
        _logEnv = new double[Bins];
        _weight = new double[Bins];
        _noise = new double[Bins];
        _tilt = new double[Bins];

        // A fixed ~1.1 ms lifter: smooth enough to remove the harmonics of any
        // voice above ~110 Hz (the output is usually well above that), detailed
        // enough to keep the formant shape for the noise.
        _lifterCut = (int)Math.Round(SampleRate * 0.0011);

        double hopSeconds = Hop / (double)SampleRate;
        _smoothCoeff = 1.0 - Math.Exp(-hopSeconds / 0.03);
        _levelCoeff = 1.0 - Math.Exp(-hopSeconds / 0.25);

        // Aspiration noise lives mostly above ~1.5 kHz; fade it in from 1 to 3 kHz.
        for (int k = 1; k < Bins - 1; k++)
        {
            double f = k * (double)SampleRate / N;
            double t = Math.Clamp((f - 1000.0) / 2000.0, 0.0, 1.0);
            _weight[k] = t * t * (3.0 - 2.0 * t);
        }
    }

    /// <summary>Fixed delay introduced by this stage, in samples.</summary>
    public const int Latency = FftSize - FftSize / 4;

    /// <summary>Breathiness amount, 0 (off) … 1 (very breathy).</summary>
    public float Amount
    {
        get => _amount;
        set => _amount = Math.Clamp(value, 0f, 1f);
    }

    protected override void ProcessSpectrum(double frameRms)
    {
        _smoothed += _smoothCoeff * (_amount - _smoothed);
        if (_amount == 0f && _smoothed < 1e-3) _smoothed = 0.0;
        double b = _smoothed;

        if (b == 0.0)
        {
            _levelComp += _levelCoeff * (1.0 - _levelComp);
            if (Math.Abs(_levelComp - 1.0) < 1e-6) _levelComp = 1.0;
            if (_levelComp != 1.0)
                for (int k = 0; k < Bins; k++) { Re[k] *= _levelComp; Im[k] *= _levelComp; }
            return;
        }

        for (int k = 0; k < Bins; k++)
        {
            double re = Re[k], im = Im[k];
            _mag[k] = Math.Sqrt(re * re + im * im);
            _phase[k] = Math.Atan2(im, re);
        }
        EstimateEnvelope();

        // Only breathe while speaking: fade the noise out below ~ -40 dBFS so
        // room noise in pauses is not amplified.
        double db = 20.0 * Math.Log10(Math.Max(frameRms, 1e-9));
        double gate = Math.Clamp((db + 55.0) / 15.0, 0.0, 1.0);
        double level = b * NoiseLevel * gate;

        double inPow = 0.0, outPow = 0.0;
        for (int k = 0; k < Bins; k++)
        {
            double w = _weight[k];
            _tilt[k] = Math.Exp(-Tilt * b * w);
            _noise[k] = w > 0.0 && level > 0.0 ? level * w * Math.Exp(_logEnv[k]) : 0.0;

            double bw = (k == 0 || k == Bins - 1) ? 0.5 : 1.0;
            double mo = _mag[k] * _tilt[k];
            inPow += bw * _mag[k] * _mag[k];
            outPow += bw * (mo * mo + _noise[k] * _noise[k]);
        }

        // Keep the overall loudness steady while the slider changes the texture.
        if (frameRms >= 1e-4)
        {
            double ratio = Math.Clamp(Math.Sqrt(inPow / Math.Max(outPow, 1e-12)), 0.5, 2.0);
            _levelComp += _levelCoeff * (ratio - _levelComp);
        }

        for (int k = 0; k < Bins; k++)
        {
            double g = _mag[k] * _tilt[k] * _levelComp;
            Re[k] = g * Math.Cos(_phase[k]);
            Im[k] = g * Math.Sin(_phase[k]);
            double nm = _noise[k] * _levelComp;
            if (nm > 0.0)
            {
                double ph = NextPhase();
                Re[k] += nm * Math.Cos(ph);
                Im[k] += nm * Math.Sin(ph);
            }
        }
    }

    private void EstimateEnvelope()
    {
        for (int k = 0; k < N; k++)
        {
            Re[k] = Math.Log(Math.Max(_mag[k <= N / 2 ? k : N - k], 1e-9));
            Im[k] = 0.0;
        }
        Fft.Run(Re, Im, N, true);
        for (int k = 0; k < N; k++)
        {
            int q = k <= N / 2 ? k : N - k;
            double w = q < _lifterCut ? 0.5 * (1.0 + Math.Cos(Math.PI * q / _lifterCut)) : 0.0;
            Re[k] *= w;
            Im[k] *= w;
        }
        Fft.Run(Re, Im, N, false);
        for (int k = 0; k < Bins; k++) _logEnv[k] = Re[k];
    }

    private double NextPhase()
    {
        // xorshift32 - cheap, and plenty random for noise phases.
        uint x = _rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rng = x;
        return x * (2.0 * Math.PI / 4294967296.0);
    }
}
