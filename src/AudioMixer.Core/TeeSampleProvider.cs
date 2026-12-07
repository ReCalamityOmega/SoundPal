using NAudio.Wave;

namespace AudioMixer.Core;

/// <summary>
/// Splits one sample stream into two consumers: the primary reader pulls from the
/// source and fills a ring buffer, a second "branch" reader drains that buffer.
/// Used to feed the C output and the local monitor from the same mix.
/// </summary>
public sealed class TeeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly float[] _ring;
    private readonly object _gate = new();
    private int _writePos;
    private int _readPos;
    private int _count;
    private long _branchSamples;

    public TeeSampleProvider(ISampleProvider source, TimeSpan capacity)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
        var samples = (int)(WaveFormat.SampleRate * (double)WaveFormat.Channels * capacity.TotalSeconds);
        _ring = new float[Math.Max(1024, samples)];
    }

    public WaveFormat WaveFormat { get; }

    public ISampleProvider CreateBranch() => new Branch(this);

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (read > 0) Write(buffer, offset, read);
        return read;
    }

    private void Write(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            for (var i = 0; i < count; i++)
            {
                if (_count == _ring.Length)
                {
                    // consumer is behind: drop the oldest sample
                    _readPos = (_readPos + 1) % _ring.Length;
                    _count--;
                }
                _ring[_writePos] = buffer[offset + i];
                _writePos = (_writePos + 1) % _ring.Length;
                _count++;
            }
        }
    }

    private int ReadBranch(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            var n = Math.Min(count, _count);
            for (var i = 0; i < n; i++)
            {
                buffer[offset + i] = _ring[_readPos];
                _readPos = (_readPos + 1) % _ring.Length;
            }
            for (var i = n; i < count; i++) buffer[offset + i] = 0;
            _count -= n;
            _branchSamples += n;
        }
        return count;
    }

    /// <summary>Total samples delivered to the branch (0 means the branch is starved).</summary>
    public long BranchSamples => Interlocked.Read(ref _branchSamples);

    private sealed class Branch : ISampleProvider
    {
        private readonly TeeSampleProvider _owner;
        public Branch(TeeSampleProvider owner) => _owner = owner;
        public WaveFormat WaveFormat => _owner.WaveFormat;
        public int Read(float[] buffer, int offset, int count) => _owner.ReadBranch(buffer, offset, count);
    }
}
