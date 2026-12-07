using NAudio.Wave;

namespace SoundPal.Core;

/// <summary>
/// 可暂停的取样源：暂停时输出静音且不读取上游，所以文件位置保持不动，恢复时接着放。
/// </summary>
public sealed class PausableSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private volatile bool _paused;

    public PausableSampleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public bool IsPaused
    {
        get => _paused;
        set => _paused = value;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (!_paused) return _source.Read(buffer, offset, count);

        Array.Clear(buffer, offset, count);
        return count;
    }
}
