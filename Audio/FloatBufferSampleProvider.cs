using System;
using NAudio.Wave;

namespace VoiceChanger.Audio;

/// <summary>
/// Streams a fixed in-memory array of mono float samples as an <see cref="ISampleProvider"/>.
/// </summary>
public sealed class FloatBufferSampleProvider : ISampleProvider
{
    private readonly float[] _data;
    private int _position;

    public WaveFormat WaveFormat { get; }

    public FloatBufferSampleProvider(float[] data, int sampleRate)
    {
        _data = data;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
    }

    /// <summary>Current playback position in samples.</summary>
    public int Position => _position;

    /// <summary>Total length in samples.</summary>
    public int Length => _data.Length;

    public int Read(float[] buffer, int offset, int count)
    {
        if (offset < 0 || count < 0) throw new ArgumentOutOfRangeException();
        int available = _data.Length - _position;
        if (available <= 0) return 0;

        int n = Math.Min(count, available);
        Array.Copy(_data, _position, buffer, offset, n);
        _position += n;
        return n;
    }
}
