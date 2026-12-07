using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SoundPal.Core;

public sealed class EngineOptions
{
    public int? ProcessId { get; set; }
    public string? FilePath { get; set; }

    public required string MicDeviceId { get; set; }
    public required string RenderDeviceId { get; set; }

    /// <summary>监听设备（通常是耳机）。留空则用系统默认输出。</summary>
    public string? MonitorDeviceId { get; set; }

    /// <summary>监听最终混音（对方听到的内容）。</summary>
    public bool MonitorMixEnabled { get; set; }
    public float MonitorMixGain { get; set; } = 1.0f;

    /// <summary>监听本地音源原始信号（不带效果、不被闪避压低）。</summary>
    public bool MonitorSourceEnabled { get; set; }
    public float MonitorSourceGain { get; set; } = 1.0f;

    public float SourceGain { get; set; } = 1.0f;
    public float MicGain { get; set; } = 1.0f;

    public EffectSettings SourceEffects { get; set; } = new();
    public EffectSettings MicEffects { get; set; } = new();

    public bool DuckingEnabled { get; set; } = true;
    public float DuckDepthDb { get; set; } = 10f;
    public float DuckThresholdDb { get; set; } = -35f;
    public float DuckAttackMs { get; set; } = 80f;
    public float DuckHoldMs { get; set; } = 400f;
    public float DuckReleaseMs { get; set; } = 1200f;
}

/// <summary>Initial effect configuration for one source.</summary>
public sealed class EffectSettings
{
    public bool Muffle { get; set; }
    public float MuffleCutoff { get; set; } = 1200f;
    public bool Radio { get; set; }
    public float RadioDrive { get; set; } = 0.6f;
    public bool Wind { get; set; }
    public float WindAmount { get; set; } = 0.35f;
}

/// <summary>
/// Mixes the microphone (always) and an optional source A into a virtual output
/// device. The engine runs continuously so C stays usable as a microphone even
/// while nothing is being mixed; source A can be swapped at runtime.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int SampleRate = 44100;
    public const int Channels = 2;

    private readonly object _sourceLock = new();

    private MMDevice? _renderDevice;
    private MMDevice? _micDevice;

    private WasapiCapture? _micCapture;
    private BufferedWaveProvider? _micBuffer;

    private ProcessLoopbackCapture? _processCapture;
    private BufferedWaveProvider? _processBuffer;
    private AudioFileReader? _fileReader;
    private SeekableFileProvider? _fileSeek;

    private SwitchableSampleProvider? _processSwitch;
    private SwitchableSampleProvider? _fileSwitch;
    private PausableSampleProvider? _filePause;
    private int? _currentProcessId;
    private string? _currentFilePath;
    private VolumeSampleProvider? _micVolume;
    private VolumeSampleProvider? _sourceVolume;
    private DistanceMuffleProvider? _sourceTone;

    private LevelTap? _micTap;
    private LevelTap? _sourceTap;
    private LevelTap? _masterTap;

    private DuckingProvider? _ducker;
    private SimpleMixer? _mixer;
    private WasapiOut? _output;

    private readonly object _monitorLock = new();
    private MMDevice? _monitorDevice;
    private WasapiOut? _mixMonitorOut;
    private WasapiOut? _sourceMonitorOut;
    private TeeSampleProvider? _mixTee;
    private TeeSampleProvider? _sourceTee;
    private VolumeSampleProvider? _mixMonitorVolume;
    private VolumeSampleProvider? _sourceMonitorVolume;

    private volatile bool _running;
    private volatile bool _fileEnded;

    public bool IsRunning => _running;
    public bool HasSource => (_processSwitch?.HasSource ?? false) || (_fileSwitch?.HasSource ?? false);

    /// <summary>本地音频是否处于暂停状态（进程采集和麦克风不受影响）。</summary>
    public bool IsFilePaused => _filePause?.IsPaused ?? false;

    public void SetFilePaused(bool paused)
    {
        if (_filePause is not null) _filePause.IsPaused = paused;
    }

    /// <summary>True once a file source reached its end (poll it from the UI, then call ClearFileEnded).</summary>
    public bool FileEnded => _fileEnded;
    public void ClearFileEnded() => _fileEnded = false;

    public TimeSpan FilePosition
    {
        get
        {
            try { return _fileReader?.CurrentTime ?? TimeSpan.Zero; }
            catch { return TimeSpan.Zero; }
        }
    }

    public TimeSpan FileDuration
    {
        get
        {
            try { return _fileReader?.TotalTime ?? TimeSpan.Zero; }
            catch { return TimeSpan.Zero; }
        }
    }

    /// <summary>Jump to a position inside the current file (applied on the audio thread).</summary>
    public void Seek(TimeSpan position)
    {
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        _fileSeek?.Seek(position);
    }
    public float MicLevelDb => _micTap?.PeakDb ?? -96f;
    public float SourceLevelDb => _sourceTap?.PeakDb ?? -96f;
    public float OutputLevelDb => _masterTap?.PeakDb ?? -96f;
    public float PreClipLevelDb => _mixer?.PreClipPeakDb ?? -96f;
    public float DuckGainDb => _ducker?.CurrentGainDb ?? 0f;
    /// <summary>最近一次监听流创建失败的原因（没有失败则为 null）。</summary>
    public string? MonitorError { get; private set; }

    public bool IsMonitoring => _mixMonitorOut is not null || _sourceMonitorOut is not null;
    public long MonitorSamples => _mixTee?.BranchSamples ?? 0;

    public EffectChain? SourceEffects { get; private set; }
    public EffectChain? MicEffects { get; private set; }

    public float MicGain
    {
        get => _micVolume?.Volume ?? 1f;
        set { if (_micVolume is not null) _micVolume.Volume = value; }
    }

    public float SourceGain
    {
        get => _sourceVolume?.Volume ?? 1f;
        set
        {
            if (_sourceVolume is not null) _sourceVolume.Volume = value;
            if (_sourceTone is not null) _sourceTone.Gain = value;
        }
    }

    public float MonitorMixGain
    {
        get => _mixMonitorVolume?.Volume ?? 1f;
        set { if (_mixMonitorVolume is not null) _mixMonitorVolume.Volume = value; }
    }

    public float MonitorSourceGain
    {
        get => _sourceMonitorVolume?.Volume ?? 1f;
        set { if (_sourceMonitorVolume is not null) _sourceMonitorVolume.Volume = value; }
    }

    public void SetDucking(bool enabled, float depthDb, float thresholdDb, float attackMs, float holdMs, float releaseMs)
    {
        var ducker = _ducker;
        if (ducker is null) return;
        ducker.Enabled = enabled;
        ducker.DepthDb = depthDb;
        ducker.ThresholdDb = thresholdDb;
        ducker.AttackMs = attackMs;
        ducker.HoldMs = holdMs;
        ducker.ReleaseMs = releaseMs;
    }

    public void Start(EngineOptions options) => RunOnMta(() => StartCore(options));

    public void SetSource(int? processId, string? filePath) => RunOnMta(() => SetSourceCore(processId, filePath));

    public void ClearSource() => RunOnMta(() => SetSourceCore(null, null));

    private static void RunOnMta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        })
        {
            IsBackground = true,
            Name = "audio-engine-op"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();

        if (error is not null) throw new InvalidOperationException(error.Message, error);
    }

    private void StartCore(EngineOptions options)
    {
        Stop();

        _renderDevice = AudioDevices.Open(options.RenderDeviceId);
        _micDevice = AudioDevices.Open(options.MicDeviceId);

        var inputs = new List<ISampleProvider>();

        // ---- microphone (always on: C stays a working mic) ------------------
        _micCapture = new WasapiCapture(_micDevice);
        _micBuffer = new BufferedWaveProvider(_micCapture.WaveFormat)
        {
            BufferDuration = TimeSpan.FromMilliseconds(250),
            DiscardOnBufferOverflow = true
        };
        var micBuffer = _micBuffer;
        _micCapture.DataAvailable += (_, e) => micBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);

        var micChain = ToEngineFormat(micBuffer.ToSampleProvider());
        MicEffects = new EffectChain(micChain)
        {
            MuffleEnabled = options.MicEffects.Muffle,
            MuffleCutoff = options.MicEffects.MuffleCutoff,
            RadioEnabled = options.MicEffects.Radio,
            RadioDrive = options.MicEffects.RadioDrive,
            WindEnabled = options.MicEffects.Wind,
            WindAmount = options.MicEffects.WindAmount
        };
        _micTap = new LevelTap(MicEffects);
        _micVolume = new VolumeSampleProvider(_micTap) { Volume = options.MicGain };
        inputs.Add(_micVolume);

        // ---- source A slot: process capture + local file can run together ----
        _processSwitch = new SwitchableSampleProvider();
        _fileSwitch = new SwitchableSampleProvider();

        // 本地监听取的是「本地音频的原始信号」：不进效果链、不被闪避压低、不吃音源音量。
        // 本地试听只取文件这一路：抓取的软件声音本来就能听到，再监听一次会叠成两遍
        _sourceTee = new TeeSampleProvider(_fileSwitch, TimeSpan.FromMilliseconds(250));
        var sourceMix = new SimpleMixer(new ISampleProvider[] { _processSwitch, _sourceTee });

        SourceEffects = new EffectChain(sourceMix)
        {
            MuffleEnabled = options.SourceEffects.Muffle,
            MuffleCutoff = options.SourceEffects.MuffleCutoff,
            RadioEnabled = options.SourceEffects.Radio,
            RadioDrive = options.SourceEffects.RadioDrive,
            WindEnabled = options.SourceEffects.Wind,
            WindAmount = options.SourceEffects.WindAmount
        };
        _sourceTap = new LevelTap(SourceEffects);
        _sourceVolume = new VolumeSampleProvider(_sourceTap) { Volume = options.SourceGain };
        _sourceTone = new DistanceMuffleProvider(_sourceVolume) { Gain = options.SourceGain };

        _ducker = new DuckingProvider(_sourceTone)
        {
            Enabled = options.DuckingEnabled,
            DepthDb = options.DuckDepthDb,
            ThresholdDb = options.DuckThresholdDb,
            AttackMs = options.DuckAttackMs,
            HoldMs = options.DuckHoldMs,
            ReleaseMs = options.DuckReleaseMs,
            DetectorDb = () => _micTap?.PeakDb ?? -96f
        };
        // 监听到「本地音频」这一路取（效果 / 闪避 / 音源音量之前），所以听起来就是原曲
        inputs.Add(_ducker);

        // ---- mix + render --------------------------------------------------
        _mixer = new SimpleMixer(inputs);
        _masterTap = new LevelTap(_mixer);
        _mixTee = new TeeSampleProvider(_masterTap, TimeSpan.FromMilliseconds(250));

        _output = new WasapiOut(_renderDevice, AudioClientShareMode.Shared, true, 60);
        _output.Init(_mixTee.ToWaveProvider());
        _output.Play();

        // 监听设备：优先用界面上选的，否则用系统默认输出；随时可以开关，不需要重启引擎
        var monitorId = options.MonitorDeviceId;
        if (string.IsNullOrWhiteSpace(monitorId))
            monitorId = AudioDevices.Render().FirstOrDefault(d => d.IsDefault)?.Id;
        if (!string.IsNullOrWhiteSpace(monitorId))
        {
            _monitorDevice = AudioDevices.Open(monitorId);
            SetMonitorMixCore(options.MonitorMixEnabled, options.MonitorMixGain);
            SetMonitorSourceCore(options.MonitorSourceEnabled, options.MonitorSourceGain);
        }

        _micCapture.StartRecording();
        _running = true;

        if (options.ProcessId is not null || !string.IsNullOrWhiteSpace(options.FilePath))
            SetSourceCore(options.ProcessId, options.FilePath);
    }

    /// <summary>监听最终混音（对方听到的内容）。</summary>
    public void SetMonitorMix(bool enabled, float gain) => RunOnMta(() => SetMonitorMixCore(enabled, gain));

    private void SetMonitorMixCore(bool enabled, float gain)
    {
        lock (_monitorLock)
        {
            try
            {
            if (!enabled)
            {
                StopMonitor(ref _mixMonitorOut);
                return;
            }

            if (_mixMonitorOut is not null && _mixMonitorVolume is not null)
            {
                _mixMonitorVolume.Volume = gain;
                return;
            }

            if (_monitorDevice is null || _mixTee is null) return;

            _mixMonitorVolume = new VolumeSampleProvider(_mixTee.CreateBranch()) { Volume = gain };
            _mixMonitorOut = new WasapiOut(_monitorDevice, AudioClientShareMode.Shared, true, 80);
            _mixMonitorOut.Init(_mixMonitorVolume.ToWaveProvider());
            _mixMonitorOut.Play();
            }
            catch (Exception ex)
            {
                MonitorError = ex.Message;
                StopMonitor(ref _mixMonitorOut);
            }
        }
    }

    /// <summary>监听本地音源原始信号（不带效果、不被闪避压低），相当于自带一个小播放器。</summary>
    public void SetMonitorSource(bool enabled, float gain) => RunOnMta(() => SetMonitorSourceCore(enabled, gain));

    private void SetMonitorSourceCore(bool enabled, float gain)
    {
        lock (_monitorLock)
        {
            try
            {
            if (!enabled)
            {
                StopMonitor(ref _sourceMonitorOut);
                return;
            }

            if (_sourceMonitorOut is not null && _sourceMonitorVolume is not null)
            {
                _sourceMonitorVolume.Volume = gain;
                return;
            }

            if (_monitorDevice is null || _sourceTee is null) return;

            _sourceMonitorVolume = new VolumeSampleProvider(_sourceTee.CreateBranch()) { Volume = gain };
            _sourceMonitorOut = new WasapiOut(_monitorDevice, AudioClientShareMode.Shared, true, 80);
            _sourceMonitorOut.Init(_sourceMonitorVolume.ToWaveProvider());
            _sourceMonitorOut.Play();
            }
            catch (Exception ex)
            {
                MonitorError = ex.Message;
                StopMonitor(ref _sourceMonitorOut);
            }
        }
    }

    private static void StopMonitor(ref WasapiOut? output)
    {
        if (output is null) return;
        try { output.Stop(); } catch { /* ignore */ }
        output.Dispose();
        output = null;
    }

    private void SetSourceCore(int? processId, string? filePath)
    {
        var processSwitch = _processSwitch;
        var fileSwitch = _fileSwitch;
        if (processSwitch is null || fileSwitch is null) return;

        lock (_sourceLock)
        {
            // 只重建真正变化的那一路：切抓取软件时不能再碰本地音频，否则歌会从头重放
            var processChanged = processId != _currentProcessId;
            var fileChanged = !string.Equals(filePath ?? string.Empty, _currentFilePath ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);

            if (!processChanged && !fileChanged) return;

            if (processChanged)
            {
                var oldCapture = _processCapture;
                _processCapture = null;
                _processBuffer = null;

                ISampleProvider? processProvider = null;
                try
                {
                    if (processId is int pid)
                    {
                        var capture = new ProcessLoopbackCapture(pid);
                        capture.Start();
                        var buffer = new BufferedWaveProvider(capture.WaveFormat)
                        {
                            BufferDuration = TimeSpan.FromMilliseconds(250),
                            DiscardOnBufferOverflow = true
                        };
                        capture.DataAvailable += (_, e) => buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                        _processCapture = capture;
                        _processBuffer = buffer;
                        processProvider = ToEngineFormat(buffer.ToSampleProvider());
                    }
                }
                finally
                {
                    processSwitch.SwitchTo(processProvider);
                }

                try { oldCapture?.Stop(); } catch { /* ignore */ }
                oldCapture?.Dispose();
                _currentProcessId = processId;
            }

            if (fileChanged)
            {
                var oldFile = _fileReader;
                _fileReader = null;
                _fileSeek = null;
                _filePause = null;

                ISampleProvider? fileProvider = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                    {
                        var reader = new AudioFileReader(filePath);
                        _fileReader = reader;
                        _fileSeek = new SeekableFileProvider(reader);
                        _fileEnded = false;
                        _filePause = new PausableSampleProvider(
                            new EndDetector(ToEngineFormat(_fileSeek), () => _fileEnded = true));
                        fileProvider = _filePause;
                    }
                }
                finally
                {
                    fileSwitch.SwitchTo(fileProvider);
                }

                oldFile?.Dispose();
                _currentFilePath = filePath;
            }
        }
    }

    public void Stop()

    {

        _running = false;



        lock (_sourceLock)

        {

            try { _processCapture?.Stop(); } catch { /* ignore */ }

            _processCapture?.Dispose(); _processCapture = null;

            _processBuffer = null;

            _fileReader?.Dispose(); _fileReader = null;

            _fileSeek = null;
            _currentProcessId = null;
            _currentFilePath = null;
            _processSwitch?.SwitchTo(null);

            _fileSwitch?.SwitchTo(null);

        }



        try { _micCapture?.StopRecording(); } catch { /* ignore */ }

        try { _output?.Stop(); } catch { /* ignore */ }



        lock (_monitorLock)

        {

            StopMonitor(ref _mixMonitorOut);

            StopMonitor(ref _sourceMonitorOut);

            _mixMonitorVolume = null;

            _sourceMonitorVolume = null;

            _mixTee = null;

            _sourceTee = null;

            _monitorDevice?.Dispose();

            _monitorDevice = null;

        }



        _output?.Dispose(); _output = null;

        _micCapture?.Dispose(); _micCapture = null;



        _micBuffer = null;

        _micTap = null; _sourceTap = null; _masterTap = null;

        _micVolume = null; _sourceVolume = null;

        _ducker = null; _mixer = null; _sourceTone = null;

        _processSwitch = null; _fileSwitch = null; _filePause = null;

        SourceEffects = null; MicEffects = null;



        _renderDevice?.Dispose(); _renderDevice = null;

        _micDevice?.Dispose(); _micDevice = null;

    }

    private static ISampleProvider ToEngineFormat(ISampleProvider provider)
    {
        if (provider.WaveFormat.SampleRate != SampleRate)
            provider = new WdlResamplingSampleProvider(provider, SampleRate);
        if (provider.WaveFormat.Channels == 1)
            provider = new MonoToStereoSampleProvider(provider);
        return provider;
    }

    public void Dispose() => Stop();
}

/// <summary>Small helpers for audio files.</summary>
public static class AudioFileInfo
{
    public static TimeSpan Duration(string path)
    {
        try
        {
            using var reader = new AudioFileReader(path);
            return reader.TotalTime;
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }
}

/// <summary>Signals when the wrapped provider runs dry (end of file).</summary>
internal sealed class EndDetector : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly Action _onEnd;
    private int _emptyReads;

    public EndDetector(ISampleProvider source, Action onEnd)
    {
        _source = source;
        _onEnd = onEnd;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (read > 0)
        {
            _emptyReads = 0;
            return read;
        }

        if (++_emptyReads >= 3) _onEnd();
        return read;
    }
}

/// <summary>Stereo mixer that always fills the requested buffer and clips at full scale.</summary>
public sealed class SimpleMixer : ISampleProvider
{
    private readonly MixingSampleProvider _inner;
    private volatile float _preClipPeakDb = -96f;

    public SimpleMixer(IEnumerable<ISampleProvider> inputs)
    {
        _inner = new MixingSampleProvider(inputs) { ReadFully = true };
        WaveFormat = _inner.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }
    public float PreClipPeakDb => _preClipPeakDb;

    public int Read(float[] buffer, int offset, int count)
    {
        Array.Clear(buffer, offset, count);
        _inner.Read(buffer, offset, count);

        var prePeak = 0f;
        for (var i = 0; i < count; i++)
        {
            var a = Math.Abs(buffer[offset + i]);
            if (a > prePeak) prePeak = a;
        }
        _preClipPeakDb = prePeak <= 1e-6f ? -96f : 20f * MathF.Log10(prePeak);

        for (var i = 0; i < count; i++)
        {
            var v = buffer[offset + i];
            if (v > 1f) v = 1f;
            else if (v < -1f) v = -1f;
            buffer[offset + i] = v;
        }

        return count;
    }
}

/// <summary>Passes audio through and records its peak level (dBFS, smoothed).</summary>
public sealed class LevelTap : ISampleProvider
{
    private readonly ISampleProvider _source;
    private volatile float _peakDb = -96f;

    public LevelTap(ISampleProvider source) => _source = source;
    public WaveFormat WaveFormat => _source.WaveFormat;
    public float PeakDb => _peakDb;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (read <= 0)
        {
            _peakDb = Math.Max(-96f, _peakDb - 0.2f);
            return read;
        }

        var peak = 0f;
        for (var i = 0; i < read; i++)
        {
            var v = Math.Abs(buffer[offset + i]);
            if (v > peak) peak = v;
        }

        var db = peak <= 1e-6f ? -96f : 20f * MathF.Log10(peak);
        _peakDb = db > _peakDb ? db : Math.Max(-96f, _peakDb - 3f);
        return read;
    }
}

/// <summary>Attenuates its source while the detector (microphone) is above threshold.</summary>
public sealed class DuckingProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private double _gain = 1.0;
    private int _holdSamples;
    private float _depthDb = 10f;

    public DuckingProvider(ISampleProvider source) => _source = source;

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool Enabled { get; set; } = true;
    public float DepthDb { get => _depthDb; set => _depthDb = value; }
    public float ThresholdDb { get; set; } = -35f;
    public float AttackMs { get; set; } = 80f;
    public float HoldMs { get; set; } = 400f;
    public float ReleaseMs { get; set; } = 1200f;
    public Func<float> DetectorDb { get; set; } = () => -96f;

    public float CurrentGainDb => _gain <= 1e-6 ? -120f : (float)(20 * Math.Log10(_gain));

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (read <= 0) return read;

        var detector = DetectorDb();
        var duckGain = Math.Pow(10, -DepthDb / 20.0);
        var frames = read / Math.Max(1, WaveFormat.Channels);

        if (!Enabled)
        {
            if (Math.Abs(_gain - 1.0) < 1e-4) return read;
            Recover(buffer, offset, read);
            return read;
        }

        if (detector > ThresholdDb)
            _holdSamples = (int)(HoldMs * 0.001 * AudioEngine.SampleRate);

        var active = detector > ThresholdDb;
        if (!active && _holdSamples > 0)
        {
            _holdSamples -= frames;
            active = _holdSamples > 0;
        }

        var target = active ? duckGain : 1.0;
        var ms = target < _gain ? AttackMs : ReleaseMs;
        var k = 1 - Math.Exp(-1.0 / Math.Max(1.0, ms * 0.001 * WaveFormat.SampleRate));

        for (var i = 0; i < read; i++)
        {
            _gain += (target - _gain) * k;
            buffer[offset + i] *= (float)_gain;
        }

        return read;
    }

    private void Recover(float[] buffer, int offset, int read)
    {
        var k = 1 - Math.Exp(-1.0 / Math.Max(1.0, ReleaseMs * 0.001 * WaveFormat.SampleRate));
        for (var i = 0; i < read; i++)
        {
            _gain += (1.0 - _gain) * k;
            buffer[offset + i] *= (float)_gain;
        }
    }
}
