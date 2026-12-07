using System.Runtime.InteropServices;
using NAudio.Wave;

namespace AudioMixer.Core;

/// <summary>
/// Captures the audio produced by one process (and its children) without touching
/// that process. Uses the Windows "process loopback" API
/// (AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK, Windows build 20348+).
///
/// All COM work (activation, streaming, shutdown) runs on one dedicated MTA thread:
/// activating from an STA thread (e.g. the WPF UI thread) returns an object that
/// cannot be queried for IAudioClient and fails with E_NOINTERFACE.
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    private const string VirtualLoopbackDevice = @"VAD\Process_Loopback";
    private const int AudclntStreamflagsLoopback = 0x00020000;
    private const int AudclntStreamflagsEventcallback = 0x00040000;
    private const short WaveFormatIeeeFloat = 3;
    private const ushort VtBlob = 65;

    private readonly int _processId;
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private Exception? _startError;
    private volatile bool _running;
    private volatile bool _stopRequested;
    private IntPtr _eventHandle;

    /// <summary>The format this capture was opened with (48 kHz / stereo / float).</summary>
    public WaveFormat WaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public event EventHandler<WaveInEventArgs>? DataAvailable;

    public ProcessLoopbackCapture(int processId)
    {
        _processId = processId;
    }

    public void Start()
    {
        if (_running) return;

        _ready.Reset();
        _startError = null;
        _stopRequested = false;

        _thread = new Thread(CaptureThreadMain)
        {
            IsBackground = true,
            Name = "process-loopback-capture",
            Priority = ThreadPriority.Highest
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();

        if (!_ready.Wait(TimeSpan.FromSeconds(8)))
            throw new TimeoutException("进程音频捕获启动超时");
        if (_startError is not null)
            throw new InvalidOperationException("无法捕获该软件的音频：" + _startError.Message, _startError);
    }

    private void CaptureThreadMain()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        WaveFormatEx? formatCopy = null;

        try
        {
            client = Activate(_processId);
            formatCopy = BuildWaveFormat(WaveFormat);
            var formatPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
            try
            {
                Marshal.StructureToPtr(formatCopy.Value, formatPtr, false);
                var hr = client.Initialize(
                    0, // AUDCLNT_SHAREMODE_SHARED
                    AudclntStreamflagsLoopback | AudclntStreamflagsEventcallback,
                    1_000_000, // 100 ms
                    0,
                    formatPtr,
                    Guid.Empty);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
            }
            finally
            {
                Marshal.FreeHGlobal(formatPtr);
            }

            _eventHandle = CreateEventW(IntPtr.Zero, false, false, null);
            if (_eventHandle == IntPtr.Zero)
                throw new InvalidOperationException("CreateEvent failed: " + Marshal.GetLastWin32Error());

            var setEventHr = client.SetEventHandle(_eventHandle);
            if (setEventHr != 0) Marshal.ThrowExceptionForHR(setEventHr);

            var iid = IidAudioCaptureClient;
            var serviceHr = client.GetService(ref iid, out var service);
            if (serviceHr != 0) Marshal.ThrowExceptionForHR(serviceHr);
            capture = service as IAudioCaptureClient
                      ?? throw new InvalidOperationException("GetService(IAudioCaptureClient) 失败");

            var startHr = client.Start();
            if (startHr != 0) Marshal.ThrowExceptionForHR(startHr);
            _running = true;
        }
        catch (Exception ex)
        {
            _startError = ex;
            _ready.Set();
            Cleanup(client, capture);
            return;
        }

        _ready.Set();

        try
        {
            CaptureLoop(capture!);
        }
        catch
        {
            // capture thread must never take the app down
        }
        finally
        {
            _running = false;
            Cleanup(client, capture);
        }
    }

    private void CaptureLoop(IAudioCaptureClient capture)
    {
        var blockAlign = WaveFormat.BlockAlign;
        while (!_stopRequested)
        {
            var wait = WaitForSingleObject(_eventHandle, 500);
            if (_stopRequested) break;
            if (wait != 0) continue;

            while (!_stopRequested)
            {
                if (capture.GetNextPacketSize(out var packetFrames) != 0 || packetFrames == 0) break;
                if (capture.GetBuffer(out var data, out var frames, out var flags, out _, out _) != 0) break;

                try
                {
                    if (frames > 0 && data != IntPtr.Zero)
                    {
                        var bytes = (int)frames * blockAlign;
                        var buffer = new byte[bytes];
                        if ((flags & 0x2) == 0) // AUDCLNT_BUFFERFLAGS_SILENT
                            Marshal.Copy(data, buffer, 0, bytes);
                        DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, bytes));
                    }
                }
                finally
                {
                    capture.ReleaseBuffer(frames);
                }
            }
        }
    }

    private void Cleanup(IAudioClient? client, IAudioCaptureClient? capture)
    {
        try { client?.Stop(); } catch { /* ignore */ }

        if (_eventHandle != IntPtr.Zero)
        {
            CloseHandle(_eventHandle);
            _eventHandle = IntPtr.Zero;
        }

        if (capture is not null)
        {
            try { Marshal.FinalReleaseComObject(capture); } catch { /* ignore */ }
        }
        if (client is not null)
        {
            try { Marshal.FinalReleaseComObject(client); } catch { /* ignore */ }
        }
    }

    public void Stop()
    {
        if (!_running) return;
        _stopRequested = true;
        try
        {
            if (_eventHandle != IntPtr.Zero) SetEvent(_eventHandle);
        }
        catch
        {
            // handle may already be closed
        }
        try { _thread?.Join(2000); } catch { /* ignore */ }
        _running = false;
    }

    public void Dispose()
    {
        Stop();
        _ready.Dispose();
    }

    // ---------------------------------------------------------------- interop

    private static IAudioClient Activate(int processId)
    {
        var handler = new ActivationHandler();
        var parameters = new AudioClientActivationParams
        {
            ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = (uint)processId,
                ProcessLoopbackMode = 0 // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            }
        };

        var size = Marshal.SizeOf<AudioClientActivationParams>();
        var blob = Marshal.AllocHGlobal(size);
        var propVariant = IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(parameters, blob, false);
            var pv = new PropVariant { Vt = VtBlob, BlobSize = (uint)size, BlobData = blob };
            propVariant = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariant>());
            Marshal.StructureToPtr(pv, propVariant, false);

            var hr = ActivateAudioInterfaceAsync(
                VirtualLoopbackDevice,
                typeof(IAudioClient).GUID,
                propVariant,
                handler,
                out _);
            if (hr != 0) Marshal.ThrowExceptionForHR(hr);

            if (!handler.Done.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("ActivateAudioInterfaceAsync 超时");
            if (handler.Result != 0 || handler.Client is null)
                Marshal.ThrowExceptionForHR(handler.Result != 0 ? handler.Result : unchecked((int)0x80004005));

            return handler.Client!;
        }
        finally
        {
            if (propVariant != IntPtr.Zero) Marshal.FreeHGlobal(propVariant);
            Marshal.FreeHGlobal(blob);
        }
    }

    private static WaveFormatEx BuildWaveFormat(WaveFormat format) => new()
    {
        FormatTag = (short)(format.Encoding == WaveFormatEncoding.IeeeFloat ? WaveFormatIeeeFloat : 1),
        Channels = (short)format.Channels,
        SamplesPerSec = format.SampleRate,
        AvgBytesPerSec = format.AverageBytesPerSecond,
        BlockAlign = (short)format.BlockAlign,
        BitsPerSample = (short)format.BitsPerSample,
        CbSize = 0
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public uint BlobSize;
        public IntPtr BlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public short FormatTag;
        public short Channels;
        public int SamplesPerSec;
        public int AvgBytesPerSec;
        public short BlockAlign;
        public short BitsPerSample;
        public short CbSize;
    }

    private static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    [DllImport("Mmdevapi.dll", ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetEvent(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [ComVisible(true)]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComVisible(true)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler
    {
        public readonly ManualResetEventSlim Done = new(false);
        public IAudioClient? Client;
        public int Result;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                var hr = operation.GetActivateResult(out var result, out var iface);
                Result = hr != 0 ? hr : result;
                if (Result == 0 && iface is IAudioClient audioClient) Client = audioClient;
            }
            catch (Exception ex)
            {
                Result = ex.HResult;
            }
            finally
            {
                Done.Set();
            }
        }
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, Guid sessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint frames);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out uint frames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr format);

        [PreserveSig]
        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);

        [PreserveSig]
        int ReleaseBuffer(uint frames);

        [PreserveSig]
        int GetNextPacketSize(out uint frames);
    }
}
