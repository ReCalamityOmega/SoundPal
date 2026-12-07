using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioMixer.Core;

/// <summary>Records a capture endpoint to a WAV file (used for loop-back self tests).</summary>
public sealed class WavRecorder : IDisposable
{
    private readonly object _gate = new();
    private WasapiCapture? _capture;
    private WaveFileWriter? _writer;
    private bool _disposed;

    public string? Path { get; private set; }
    public long BytesWritten { get; private set; }

    public void Start(string captureDeviceId, string path)
    {
        var device = AudioDevices.Open(captureDeviceId);
        _capture = new WasapiCapture(device);
        _writer = new WaveFileWriter(path, _capture.WaveFormat);
        Path = path;

        _capture.DataAvailable += (_, e) =>
        {
            lock (_gate)
            {
                if (_writer is null) return;
                _writer.Write(e.Buffer, 0, e.BytesRecorded);
                BytesWritten += e.BytesRecorded;
            }
        };

        _capture.StartRecording();
    }

    public void Stop()
    {
        try { _capture?.StopRecording(); } catch { /* ignore */ }
        lock (_gate)
        {
            _writer?.Flush();
            _writer?.Dispose();
            _writer = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _capture?.Dispose();
        _capture = null;
    }
}
