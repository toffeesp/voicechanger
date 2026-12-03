using System;
using System.Collections.Generic;
using System.Threading;
using NAudio.Wave;

namespace VoiceChanger.Audio;

/// <summary>All voice-shaping parameters, as a snapshot.</summary>
public readonly record struct VoiceSettings(
    float Semitones,
    float Resonance,
    float Breathiness,
    float Intonation);

/// <summary>
/// The complete effect chain:
/// resonance (formant warp) → PSOLA pitch shifter with intonation → breathiness → peak limiter.
///
/// The order matters: the resonance warp is most accurate on the original,
/// low voice (dense harmonics), PSOLA then raises the pitch while keeping that
/// envelope, and breath noise is added last so PSOLA's grain repetition cannot
/// turn it into a buzz.
/// </summary>
public sealed class VoiceChain
{
    public VoiceChain(ISampleProvider source, VoiceSettings settings)
    {
        Formant = new FormantShiftProvider(source);
        Pitch = new PsolaPitchShifter(Formant);
        Breath = new BreathProvider(Pitch);
        Apply(settings);
        Output = new PeakLimiterSampleProvider(Breath);
    }

    public FormantShiftProvider Formant { get; }
    public PsolaPitchShifter Pitch { get; }
    public BreathProvider Breath { get; }
    public ISampleProvider Output { get; }

    /// <summary>Total fixed delay of the chain in samples.</summary>
    public static int LatencySamples =>
        FormantShiftProvider.Latency + PsolaPitchShifter.LatencySamples +
        BreathProvider.Latency + PeakLimiterSampleProvider.LatencySamples;

    public void Apply(VoiceSettings s)
    {
        Formant.Resonance = s.Resonance;
        Pitch.Semitones = s.Semitones;
        Pitch.Intonation = s.Intonation;
        Breath.Amount = s.Breathiness;
    }

    /// <summary>
    /// Renders a whole buffer through the chain offline. The chain's fixed delay
    /// is removed so the result lines up with the input.
    /// </summary>
    public static float[] Render(float[] data, int sampleRate, VoiceSettings settings,
                                 CancellationToken cancel = default)
    {
        var chain = new VoiceChain(new FloatBufferSampleProvider(data, sampleRate), settings);
        var output = new List<float>(data.Length + 8192);
        var buf = new float[8192];
        int skip = LatencySamples;

        int n;
        while ((n = chain.Output.Read(buf, 0, buf.Length)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            int start = Math.Min(skip, n);
            skip -= start;
            for (int i = start; i < n; i++) output.Add(buf[i]);
            if (output.Count > data.Length * 4 + sampleRate) break; // safety net
        }

        if (output.Count > data.Length) output.RemoveRange(data.Length, output.Count - data.Length);
        return output.ToArray();
    }
}

/// <summary>
/// Pass-through provider that runs a pitch tracker on whatever flows through it
/// (used to measure the processed voice live).
/// </summary>
public sealed class PitchTapProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly PitchTracker _tracker;
    private readonly Action<float, float> _onFrame;

    public PitchTapProvider(ISampleProvider source, Action<float, float> onFrame)
    {
        _source = source;
        _tracker = new PitchTracker(source.WaveFormat.SampleRate);
        _onFrame = onFrame;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        if (n > 0) _tracker.Process(buffer.AsSpan(offset, n), _onFrame);
        return n;
    }
}
