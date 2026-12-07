using NAudio.Wave;

namespace SoundPal.Core;

/// <summary>
/// 音源音量越小，声音越闷——模拟"离得远"的听感，而不只是单纯调小音量。
/// 音量为 1.0 时几乎不滤波，降到 0.2 以下才会明显发闷。
/// </summary>
public sealed class DistanceMuffleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly Biquad _low = new();
    private readonly Biquad _low2 = new();
    private float _gain = 1f;

    public DistanceMuffleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public float Gain
    {
        get => _gain;
        set => _gain = Math.Clamp(value, 0f, 2f);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (read <= 0) return read;

        // 音量接近 1 时基本不处理，避免正常音量也变闷
        if (_gain >= 0.95f) return read;

        var cutoff = Math.Clamp(18000f * _gain, 1800f, 18000f);
        var rate = WaveFormat.SampleRate;
        _low.LowPass(rate, cutoff, 0.7f);
        _low2.LowPass(rate, cutoff, 0.7f);

        for (var i = 0; i < read; i++)
        {
            var x = _low.Process(buffer[offset + i]);
            buffer[offset + i] = _low2.Process(x);
        }

        return read;
    }
}
