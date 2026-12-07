using NAudio.Wave;

namespace AudioMixer.Core;

/// <summary>
/// Wraps a file reader and applies seek requests on the audio thread, so the
/// underlying stream is never touched from the UI thread.
/// </summary>
public sealed class SeekableFileProvider : ISampleProvider
{
    private readonly AudioFileReader _reader;
    private long _pendingTicks = -1;

    public SeekableFileProvider(AudioFileReader reader) => _reader = reader;

    public WaveFormat WaveFormat => _reader.WaveFormat;

    /// <summary>Request a seek; applied at the start of the next read.</summary>
    public void Seek(TimeSpan position) => Interlocked.Exchange(ref _pendingTicks, position.Ticks);

    public int Read(float[] buffer, int offset, int count)
    {
        var ticks = Interlocked.Exchange(ref _pendingTicks, -1);
        if (ticks >= 0)
        {
            try { _reader.CurrentTime = TimeSpan.FromTicks(ticks); }
            catch { /* ignore bad seek */ }
        }

        return _reader.Read(buffer, offset, count);
    }
}
