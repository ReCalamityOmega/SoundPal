using NAudio.Wave;

namespace AudioMixer.Core;

/// <summary>
/// A stable mixer input whose real source can be replaced at runtime.
/// Swapping is click-free thanks to a short fade-in on the new source.
/// </summary>
public sealed class SwitchableSampleProvider : ISampleProvider
{
    private readonly object _gate = new();
    private readonly float[] _fade = new float[64];
    private ISampleProvider? _current;
    private int _fadeRemaining;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(AudioEngine.SampleRate, AudioEngine.Channels);

    public bool HasSource
    {
        get { lock (_gate) return _current is not null; }
    }

    public void SwitchTo(ISampleProvider? next)
    {
        lock (_gate)
        {
            _current = next;
            _fadeRemaining = next is null ? 0 : 480; // 10 ms at 48 kHz
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            Array.Clear(buffer, offset, count);
            if (_current is null) return count;

            var read = _current.Read(buffer, offset, count);
            if (read <= 0) return count;

            if (_fadeRemaining > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    var gain = 1f - _fadeRemaining / 480f;
                    if (gain >= 1f) break;
                    buffer[offset + i] *= gain;
                    _fadeRemaining--;
                }
            }

            return count;
        }
    }
}
