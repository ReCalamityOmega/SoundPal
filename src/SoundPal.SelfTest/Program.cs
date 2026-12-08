using System.Diagnostics;
using SoundPal.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SoundPal.SelfTest;

internal static class Program
{
    private static int Main(string[] args)
    {
        var command = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var options = Parse(args.Skip(1).ToArray());

        try
        {
            return command switch
            {
                "list" => List(),
                "formats" => Formats(),
                "loop" => Loop(options),
                "proc" => Proc(options),
                "mic" => Mic(options),
                "freq" => Freq(options),
                "tone" => Tone(options),
                "gen" => Gen(options),
                "engine" => EngineTest(options),
                "mix" => MixTest(),
                "chain" => ChainTest(options),
                "pull" => PullTest(options),
                "spikes" => Spikes(options),
                "e2e" => E2E(options),
                "fft" => Fft(options),
                "nspec" => NoiseProfile(options),
                "chainout" => ChainOut(options),
                "duck" => DuckTest(),
                "volume" => VolumeTest(),
                "hotswap" => HotSwapTest(),
                "seek" => SeekTest(),
                "pause" => PauseTest(),
                "switch" => SwitchTest(),
                "monitor" => MonitorTest(),
                "radio" => RadioTest(),
                _ => Unknown(command)
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{{\"ok\":false,\"error\":{Json(ex.GetType().Name)},\"message\":{Json(ex.Message)}}}");
            return 2;
        }
    }

    private static int Unknown(string command)
    {
        Console.WriteLine($"{{\"ok\":false,\"error\":\"unknown-command\",\"command\":{Json(command)}}}");
        return 2;
    }

    // ------------------------------------------------------------------ list

    private static int List()
    {
        Console.WriteLine("{\"render\":[");
        var render = AudioDevices.Render();
        for (var i = 0; i < render.Count; i++)
            Console.WriteLine($"  {{\"name\":{Json(render[i].Name)},\"default\":{(render[i].IsDefault ? "true" : "false")}}}{(i < render.Count - 1 ? "," : "")}");
        Console.WriteLine("],\"capture\":[");
        var capture = AudioDevices.Capture();
        for (var i = 0; i < capture.Count; i++)
            Console.WriteLine($"  {{\"name\":{Json(capture[i].Name)},\"default\":{(capture[i].IsDefault ? "true" : "false")}}}{(i < capture.Count - 1 ? "," : "")}");
        Console.WriteLine("],\"ok\":true}");
        return 0;
    }

    // ------------------------------------------------------------------ formats
    // Prints the shared-mode mix format of every endpoint, to see where the
    // engine's 44.1 kHz stream gets resampled on the way out / in.

    private static int Formats()
    {
        static string Describe(MMDevice device)
        {
            try
            {
                var mix = device.AudioClient.MixFormat;
                return $"{{\"rate\":{mix.SampleRate},\"bits\":{mix.BitsPerSample},\"channels\":{mix.Channels}," +
                       $"\"encoding\":{Json(mix.Encoding.ToString())}}}";
            }
            catch (Exception ex)
            {
                return $"{{\"error\":{Json(ex.Message)}}}";
            }
        }

        static string Dump(IReadOnlyList<AudioDevice> devices)
        {
            var rows = new List<string>();
            foreach (var d in devices)
            {
                var row = $"{{\"name\":{Json(d.Name)},\"default\":{(d.IsDefault ? "true" : "false")},\"format\":";
                try
                {
                    var device = AudioDevices.Open(d.Id);
                    row += Describe(device) + "}";
                    device.Dispose();
                }
                catch (Exception ex)
                {
                    row += $"{{\"error\":{Json(ex.Message)}}}}}";
                }
                rows.Add(row);
            }
            return "[" + string.Join(",", rows) + "]";
        }

        Console.WriteLine($"{{\"ok\":true,\"mode\":\"formats\",\"render\":{Dump(AudioDevices.Render())}," +
                          $"\"capture\":{Dump(AudioDevices.Capture())}}}");
        return 0;
    }

    // ------------------------------------------------------------------ loop
    // Plays a 440 Hz tone into a render endpoint and records a capture endpoint,
    // to prove the virtual cable really carries audio end-to-end.

    private static int Loop(Dictionary<string, string> options)
    {
        var renderFragment = Get(options, "render", "ToDesk");
        var recordFragment = Get(options, "record", "ToDesk");
        var seconds = GetInt(options, "seconds", 4);
        var outPath = Get(options, "out", Path.Combine(Path.GetTempPath(), "am_loop.wav"));

        var render = AudioDevices.Find(AudioDevices.Render(), renderFragment)
                     ?? throw new InvalidOperationException("render device not found: " + renderFragment);
        var record = AudioDevices.Find(AudioDevices.Capture(), recordFragment)
                     ?? throw new InvalidOperationException("capture device not found: " + recordFragment);

        var renderDevice = AudioDevices.Open(render.Id);

        using var recorder = new WavRecorder();
        recorder.Start(record.Id, outPath);
        Thread.Sleep(300);

        var rate = GetInt(options, "rate", 48000);
        var tone = new ToneProvider(440, rate, 2);
        using (var output = new WasapiOut(renderDevice, AudioClientShareMode.Shared, false, 100))
        {
            output.Init(tone.ToWaveProvider());
            output.Play();
            Thread.Sleep(seconds * 1000);
            output.Stop();
        }
        Thread.Sleep(300);
        recorder.Stop();

        var stats = Analyze(outPath);
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"loop\",\"render\":{Json(render.Name)},\"record\":{Json(record.Name)},\"seconds\":{seconds},\"wav\":{Json(outPath)},\"bytes\":{recorder.BytesWritten},\"rmsDb\":{stats.RmsDb:0.0},\"peakDb\":{stats.PeakDb:0.0},\"tone440\":{stats.ToneRatio:0.0000},\"silenceRatio\":{stats.SilenceRatio:0.000}}}");
        return stats.PeakDb > -50 ? 0 : 1;
    }

    // ------------------------------------------------------------------ e2e
    // Full path: file/mic -> engine -> CABLE Input -> CABLE Output -> wav.

    private static int E2E(Dictionary<string, string> options)
    {
        var renderFragment = Get(options, "render", "CABLE");
        var recordFragment = Get(options, "record", "CABLE");
        var micFragment = Get(options, "mic", "Pico Streaming Virtual Audio");
        var file = Get(options, "file", Path.Combine(Path.GetTempPath(), "am_tone.wav"));
        var seconds = GetInt(options, "seconds", 5);
        var outPath = Get(options, "out", Path.Combine(Path.GetTempPath(), "am_e2e.wav"));
        var gain = (float)GetInt(options, "gain", 100) / 100f;

        var render = AudioDevices.Find(AudioDevices.Render(), renderFragment)
                     ?? throw new InvalidOperationException("render device not found: " + renderFragment);
        var record = AudioDevices.Find(AudioDevices.Capture(), recordFragment)
                     ?? throw new InvalidOperationException("capture device not found: " + recordFragment);
        var mic = AudioDevices.Find(AudioDevices.Capture(), micFragment)
                  ?? throw new InvalidOperationException("mic device not found: " + micFragment);

        using var recorder = new WavRecorder();
        recorder.Start(record.Id, outPath);
        Thread.Sleep(400);

        Process? child = null;
        if (options.ContainsKey("proc"))
        {
            var exe = Environment.ProcessPath ?? "dotnet.exe";
            var dll = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? string.Empty;
            var isDotnet = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
            var toneArgs = $"tone --render ToDesk --seconds {seconds + 8}";
            child = Process.Start(new ProcessStartInfo(exe, isDotnet ? $"\"{dll}\" {toneArgs}" : toneArgs)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Thread.Sleep(1200);
        }

        using (var engine = new AudioEngine())
        {
            var sourceFx = new EffectSettings
            {
                Muffle = options.ContainsKey("muffle"),
                Radio = options.ContainsKey("radio"),
                Wind = options.ContainsKey("wind"),
                MuffleCutoff = GetInt(options, "cutoff", 1200),
                RadioDrive = (float)GetInt(options, "drive", 60) / 100f,
                WindAmount = (float)GetInt(options, "windamt", 35) / 100f
            };

            engine.Start(new EngineOptions
            {
                RenderDeviceId = render.Id,
                MicDeviceId = mic.Id,
                FilePath = (child is null || options.ContainsKey("both")) && File.Exists(file) ? file : null,
                ProcessId = child?.Id,
                SourceGain = gain,
                MicGain = 0.2f,
                SourceEffects = sourceFx,
                MonitorDeviceId = options.TryGetValue("monitor", out var monitorFragment)
                    ? AudioDevices.Find(AudioDevices.Render(), monitorFragment)?.Id
                    : null,
                MonitorMixEnabled = true,
                MonitorMixGain = GetInt(options, "mongain", 100) / 100f,
                DuckingEnabled = false
            });
            Thread.Sleep(seconds * 1000);
            if (engine.IsMonitoring)
                Console.Error.WriteLine("monitor samples = " + engine.MonitorSamples);
            engine.Stop();
        }

        try { child?.Kill(); } catch { /* ignore */ }

        Thread.Sleep(300);
        recorder.Stop();

        var stats = Analyze(outPath);
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"e2e\",\"render\":{Json(render.Name)},\"record\":{Json(record.Name)},\"mic\":{Json(mic.Name)},\"file\":{Json(file)},\"gain\":{gain},\"wav\":{Json(outPath)},\"rmsDb\":{stats.RmsDb:0.0},\"peakDb\":{stats.PeakDb:0.0},\"tone440\":{stats.ToneRatio:0.0000},\"silenceRatio\":{stats.SilenceRatio:0.000}}}");
        return stats.ToneRatio > 0.3 ? 0 : 1;
    }

    // ------------------------------------------------------------------ duck

    private static int DuckTest()
    {
        var detector = -60f;
        var duck = new DuckingProvider(new ToneProvider(440, 48000, 2, 0.25))
        {
            Enabled = true,
            DepthDb = 10,
            ThresholdDb = -35,
            AttackMs = 80,
            HoldMs = 400,
            ReleaseMs = 1200,
            DetectorDb = () => detector
        };

        var buffer = new float[4800 * 2];
        float PeakOf(int blocks)
        {
            var peak = 0f;
            for (var k = 0; k < blocks; k++)
            {
                var n = duck.Read(buffer, 0, buffer.Length);
                var last = k == blocks - 1;
                for (var i = 0; i < n; i++)
                {
                    var v = Math.Abs(buffer[i]);
                    if (last) peak = Math.Max(peak, v);
                }
            }
            return peak;
        }

        var idle = PeakOf(10);          // 1 s, detector quiet
        detector = -20f;                // "speaking"
        var ducked = PeakOf(10);        // 1 s, should settle near -10 dB
        detector = -60f;                // stop speaking
        var recovered = PeakOf(40);     // 4 s, should recover

        Console.WriteLine($"{{\"ok\":true,\"mode\":\"duck\",\"idle\":{idle:0.0000},\"ducked\":{ducked:0.0000},\"recovered\":{recovered:0.0000},\"duckDb\":{(ducked <= 1e-6 ? -96 : 20 * Math.Log10(ducked / idle)):0.0}}}");
        return 0;
    }

    // ------------------------------------------------------------------ volume
    // 回归测试：音源 A 的音量必须「只改响度、不改音色」。
    // 测试信号是立体声两音：左 1 kHz、右 6 kHz，幅度相同。逐个音量检查：
    //   1. 响度严格按 gain 缩放（归一化 RMS 保持在 -15.05 dB）
    //   2. 左右声道互不串音
    //   3. 每个声道的音色不变（就是上面两条的推论，串音/滤波都会破坏它）
    // 历史背景：以前音量级挂了 DistanceMuffleProvider（音量越小越闷），
    // 而且它把交织的左右声道送进同一组滤波器，音量一低就串音 + 发闷。

    private static int VolumeTest()
    {
        const int rate = 44100;
        const double amp = 0.25;
        var reference = 20 * Math.Log10(amp / Math.Sqrt(2)); // -15.05 dB
        var stages = new List<string>();
        var ok = true;

        foreach (var gain in new[] { 1.5f, 1.0f, 0.8f, 0.36f, 0.2f, 0.05f })
        {
            var data = ReadFrames(
                new VolumeSampleProvider(new StereoPartials(rate, (1000, amp, 0), (6000, amp, 1))) { Volume = gain },
                rate * 3);

            var frames = data.Length / 2;
            var left = new float[frames];
            var right = new float[frames];
            for (var i = 0; i < frames; i++)
            {
                left[i] = data[i * 2];
                right[i] = data[i * 2 + 1];
            }

            double rms = 0;
            foreach (var v in data) rms += (double)v * v;
            rms = Math.Sqrt(rms / data.Length);
            var rmsDb = rms <= 1e-9 ? -96 : 20 * Math.Log10(rms / gain);

            var wanted = Math.Sqrt((Goertzel(left, rate, 1000) + Goertzel(right, rate, 6000)) / frames);
            var leak = Math.Sqrt((Goertzel(left, rate, 6000) + Goertzel(right, rate, 1000)) / frames);
            var leakDb = leak <= 1e-9 || wanted <= 1e-9 ? -96 : 20 * Math.Log10(leak / wanted);

            var stageOk = Math.Abs(rmsDb - reference) < 0.05 && leakDb < -60;
            ok &= stageOk;
            stages.Add($"{{\"gain\":{gain:0.00},\"rmsDb\":{rmsDb:0.00},\"leakDb\":{leakDb:0.0},\"ok\":{(stageOk ? "true" : "false")}}}");
        }

        Console.WriteLine($"{{\"ok\":{(ok ? "true" : "false")},\"mode\":\"volume\",\"stages\":[{string.Join(",", stages)}]}}");
        return ok ? 0 : 1;
    }

    private static float[] ReadFrames(ISampleProvider provider, int frames)
    {
        var channels = provider.WaveFormat.Channels;
        var data = new float[frames * channels];
        var offset = 0;
        while (offset < data.Length)
        {
            var read = provider.Read(data, offset, data.Length - offset);
            if (read <= 0) break;
            offset += read;
        }
        return data;
    }

    private static double Goertzel(float[] data, int rate, double frequency)
    {
        var w = 2 * Math.PI * frequency / rate;
        var c = 2 * Math.Cos(w);
        double s1 = 0, s2 = 0;
        foreach (var x in data)
        {
            var s0 = x + c * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        return Math.Max(0, s1 * s1 + s2 * s2 - c * s1 * s2);
    }

    // ------------------------------------------------------------------ seek

    private static int SeekTest()
    {
        var render = AudioDevices.Find(AudioDevices.Render(), "CABLE")
                     ?? throw new InvalidOperationException("CABLE Input not found");
        var mic = AudioDevices.Find(AudioDevices.Capture(), "Pico Streaming Virtual Audio")
                  ?? throw new InvalidOperationException("silent mic not found");
        var tone = Path.Combine(Path.GetTempPath(), "am_tone.wav");
        if (!File.Exists(tone)) WriteToneWav(tone, 440, 10);

        using var engine = new AudioEngine();
        engine.Start(new EngineOptions { MicDeviceId = mic.Id, RenderDeviceId = render.Id });
        engine.SetSource(null, tone);
        Thread.Sleep(1200);
        var before = engine.FilePosition;
        var duration = engine.FileDuration;

        engine.Seek(TimeSpan.FromSeconds(6));
        Thread.Sleep(600);
        var after = engine.FilePosition;

        var ok = after.TotalSeconds > 5.5 && after.TotalSeconds < 8;
        Console.WriteLine($"{{\"ok\":{(ok ? "true" : "false")},\"mode\":\"seek\",\"duration\":{duration.TotalSeconds:0.0},\"before\":{before.TotalSeconds:0.0},\"after\":{after.TotalSeconds:0.0}}}");
        engine.Stop();
        return 0;
    }

    // ------------------------------------------------------------------ pause

    private static int PauseTest()
    {
        var render = AudioDevices.Find(AudioDevices.Render(), "CABLE")
                     ?? throw new InvalidOperationException("CABLE Input not found");
        var mic = AudioDevices.Find(AudioDevices.Capture(), "Pico Streaming Virtual Audio")
                  ?? throw new InvalidOperationException("silent mic not found");
        var tone = Path.Combine(Path.GetTempPath(), "am_tone.wav");
        if (!File.Exists(tone)) WriteToneWav(tone, 440, 10);

        using var engine = new AudioEngine();
        engine.Start(new EngineOptions { MicDeviceId = mic.Id, RenderDeviceId = render.Id });
        engine.SetSource(null, tone);
        Thread.Sleep(1200);

        var before = engine.FilePosition;
        engine.SetFilePaused(true);
        var pausedFlag = engine.IsFilePaused;
        Thread.Sleep(1200);
        var during = engine.FilePosition;

        engine.SetFilePaused(false);
        Thread.Sleep(900);
        var after = engine.FilePosition;

        var frozen = Math.Abs((during - before).TotalMilliseconds) < 250;
        var resumed = (after - during).TotalMilliseconds > 400;
        var ok = pausedFlag && frozen && resumed;

        Console.WriteLine(
            $"{{\"ok\":{(ok ? "true" : "false")},\"mode\":\"pause\",\"paused\":{(pausedFlag ? "true" : "false")}," +
            $"\"before\":{before.TotalSeconds:0.00},\"during\":{during.TotalSeconds:0.00},\"after\":{after.TotalSeconds:0.00}," +
            $"\"frozen\":{(frozen ? "true" : "false")},\"resumed\":{(resumed ? "true" : "false")}}}");

        engine.Stop();
        return 0;
    }



    // ------------------------------------------------------------------ radio

    private static double ToneMagnitude(float[] buffer, int rate, double frequency, int offset, int count, int stride)
    {
        double re = 0, im = 0;
        var frames = count / stride;
        for (var f = 0; f < frames; f++)
        {
            var phase = 2 * Math.PI * frequency * f / rate;
            var value = buffer[offset + f * stride];
            re += value * Math.Cos(phase);
            im += value * Math.Sin(phase);
        }

        return frames == 0 ? 0 : 2 * Math.Sqrt(re * re + im * im) / frames;
    }


    private static double RenderRadio(float level, int rate)
    {
        var radio = new RadioEffect(new ToneProvider(440, rate, 2, level)) { Severity = 0.6f, Enabled = true };
        var buffer = new float[rate * 2 * 3];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = radio.Read(buffer, read, Math.Min(4096, buffer.Length - read));
            if (n <= 0) break;
            read += n;
        }

        double sum = 0;
        var start = rate * 2;
        for (var i = start; i < read; i++) sum += buffer[i] * (double)buffer[i];
        return Math.Sqrt(sum / Math.Max(1, read - start));
    }

    private static int RadioTest()
    {
        const int rate = 44100;
        const int seconds = 3;
        const float level = 0.3f;

        // 440Hz（应保留）+ 5000Hz（通信频带外，应被砍掉）
        var voice = new ToneProvider(440, rate, 2, level);
        var high = new ToneProvider(5000, rate, 2, level);
        var mix = new SimpleMixer(new ISampleProvider[] { voice, high });
        var radio = new RadioEffect(mix) { Severity = 0.6f, Enabled = true };

        var total = rate * 2 * seconds;
        var output = new float[total];
        var read = 0;
        while (read < total)
        {
            var n = radio.Read(output, read, Math.Min(4096, total - read));
            if (n <= 0) break;
            read += n;
        }

        var start = rate * 2 * 1;      // 跳过前 1 秒，等滤波器稳定
        var count = rate * 2;
        var a440 = ToneMagnitude(output, rate, 440, start, count, 2);
        var a5000 = ToneMagnitude(output, rate, 5000, start, count, 2);
        var a1320 = ToneMagnitude(output, rate, 1320, start, count, 2);

        var bandStop = a5000 / Math.Max(1e-9, a440);
        var harmonic = a1320 / Math.Max(1e-9, a440);

        // 静音输入：不该有任何底噪
        var silentRadio = new RadioEffect(new ToneProvider(440, rate, 2, 0f)) { Severity = 0.6f, Enabled = true };
        var silence = new float[rate * 2];
        var silenceRead = 0;
        while (silenceRead < silence.Length)
        {
            var n = silentRadio.Read(silence, silenceRead, Math.Min(4096, silence.Length - silenceRead));
            if (n <= 0) break;
            silenceRead += n;
        }

        double silenceRms = 0;
        for (var i = rate; i < silenceRead; i++) silenceRms += silence[i] * (double)silence[i];
        silenceRms = Math.Sqrt(silenceRms / Math.Max(1, silenceRead - rate));

        // 压缩：小声 0.05 和大声 0.30，经过效果器后差距应该明显缩小
        var quiet = RenderRadio(0.05f, rate);
        var loud = RenderRadio(0.30f, rate);
        var compressRatio = loud / Math.Max(1e-6, quiet);   // 输入差 6 倍

        var ok = a440 > 0.1 && bandStop < 0.10 && harmonic < 0.20
                 && silenceRms < 0.002 && compressRatio < 3.0;

        Console.WriteLine(
            $"{{\"ok\":{(ok ? "true" : "false")},\"mode\":\"radio\",\"tone440\":{a440:0.000}," +
            $"\"tone5000\":{a5000:0.000},\"bandStopRatio\":{bandStop:0.0000}," +
            $"\"harmonic1320\":{harmonic:0.0000},\"silenceRms\":{silenceRms:0.00000}," +
            $"\"compressRatio\":{compressRatio:0.00}}}");
        return 0;
    }


    // ------------------------------------------------------------------ switch

    /// <summary>切换抓取软件时，本地音频不能被重置（回归 1.0.0 的自动重播 bug）。</summary>
    private static int SwitchTest()
    {
        var render = AudioDevices.Find(AudioDevices.Render(), "CABLE")
                     ?? throw new InvalidOperationException("CABLE Input not found");
        var mic = AudioDevices.Find(AudioDevices.Capture(), "Pico Streaming Virtual Audio")
                  ?? throw new InvalidOperationException("silent mic not found");
        var tone = Path.Combine(Path.GetTempPath(), "am_tone.wav");
        if (!File.Exists(tone)) WriteToneWav(tone, 440, 10);

        using var engine = new AudioEngine();
        engine.Start(new EngineOptions { MicDeviceId = mic.Id, RenderDeviceId = render.Id });
        engine.SetSource(null, tone);
        Thread.Sleep(1200);
        var before = engine.FilePosition;

        string? error = null;
        try
        {
            engine.SetSource(Environment.ProcessId, tone);   // 切“抓取软件”，文件路径不变
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
        }

        Thread.Sleep(800);
        var after = engine.FilePosition;
        var advanced = (after - before).TotalMilliseconds > 400;
        var ok = error is null && advanced && after.TotalSeconds > before.TotalSeconds;

        Console.WriteLine(
            $"{{\"ok\":{(ok ? "true" : "false")},\"mode\":\"switch\",\"error\":{Json(error ?? "none")}," +
            $"\"before\":{before.TotalSeconds:0.00},\"after\":{after.TotalSeconds:0.00}," +
            $"\"advanced\":{(advanced ? "true" : "false")}}}");

        engine.Stop();
        return 0;
    }

    // ------------------------------------------------------------------ monitor

    private static int MonitorTest()
    {
        var render = AudioDevices.Find(AudioDevices.Render(), "CABLE")
                     ?? throw new InvalidOperationException("CABLE Input not found");
        var mic = AudioDevices.Find(AudioDevices.Capture(), "Pico Streaming Virtual Audio")
                  ?? throw new InvalidOperationException("silent mic not found");
        var tone = Path.Combine(Path.GetTempPath(), "am_tone.wav");
        if (!File.Exists(tone)) WriteToneWav(tone, 440, 10);

        using var engine = new AudioEngine();
        engine.Start(new EngineOptions
        {
            MicDeviceId = mic.Id,
            RenderDeviceId = render.Id,
            MonitorDeviceId = render.Id, // 用虚拟声卡当监听设备，避免真的从音箱放出来
            MonitorMixEnabled = false,
            MonitorSourceEnabled = false
        });
        engine.SetSource(null, tone);
        Thread.Sleep(300);

        // 模拟界面：在 STA 线程上点开关（之前这里会抛 InvalidCastException 直接崩掉）
        string? staError = null;
        var toggledOn = false;
        var toggledOff = false;

        var sta = new Thread(() =>
        {
            try
            {
                engine.SetMonitorSource(true, 1f);
                engine.SetMonitorMix(true, 1f);
                Thread.Sleep(400);
                toggledOn = engine.IsMonitoring;

                engine.SetMonitorSource(false, 1f);
                engine.SetMonitorMix(false, 1f);
                Thread.Sleep(200);
                toggledOff = !engine.IsMonitoring;
            }
            catch (Exception ex)
            {
                staError = ex.GetType().Name + ": " + ex.Message;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        var ok = staError is null && toggledOn && toggledOff && engine.MonitorError is null;
        Console.WriteLine(
            $"{{\"ok\":{(ok ? "true" : "false")},\"mode\":\"monitor\",\"staError\":{Json(staError ?? "none")}," +
            $"\"engineError\":{Json(engine.MonitorError ?? "none")},\"on\":{(toggledOn ? "true" : "false")}," +
            $"\"off\":{(toggledOff ? "true" : "false")}}}");

        engine.Stop();
        return 0;
    }

    // ------------------------------------------------------------------ hotswap

    private static int HotSwapTest()
    {
        var render = AudioDevices.Find(AudioDevices.Render(), "CABLE")
                     ?? throw new InvalidOperationException("CABLE Input not found");
        var record = AudioDevices.Find(AudioDevices.Capture(), "CABLE")
                     ?? throw new InvalidOperationException("CABLE Output not found");
        var mic = AudioDevices.Find(AudioDevices.Capture(), "Pico Streaming Virtual Audio")
                  ?? throw new InvalidOperationException("silent mic not found");
        var tone = Path.Combine(Path.GetTempPath(), "am_tone.wav");
        if (!File.Exists(tone)) WriteToneWav(tone, 440, 10);

        var outPath = Path.Combine(Path.GetTempPath(), "am_hotswap.wav");
        using var recorder = new WavRecorder();
        recorder.Start(record.Id, outPath);
        Thread.Sleep(400);

        using var engine = new AudioEngine();
        engine.Start(new EngineOptions { MicDeviceId = mic.Id, RenderDeviceId = render.Id });
        Thread.Sleep(1500);

        engine.SetSource(null, tone);
        Thread.Sleep(2000);

        engine.ClearSource();
        Thread.Sleep(1500);

        engine.Stop();
        Thread.Sleep(200);
        recorder.Stop();

        var segments = SegmentLevels(outPath);
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"hotswap\",\"segments\":[{string.Join(",", segments.Select(s => s.ToString("0.0")))}]}}");
        return 0;
    }

    private static List<double> SegmentLevels(string path)
    {
        using var reader = new AudioFileReader(path);
        var rate = reader.WaveFormat.SampleRate;
        var channels = reader.WaveFormat.Channels;
        var all = new List<float>();
        var buffer = new float[rate * channels];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i < read; i++) all.Add(buffer[i]);

        var frames = all.Count / channels;
        var result = new List<double>();
        var segmentFrames = rate; // 1 second
        for (var start = 0; start + segmentFrames <= frames; start += segmentFrames)
        {
            double sum = 0;
            for (var i = 0; i < segmentFrames; i++)
            {
                var v = all[(start + i) * channels];
                sum += (double)v * v;
            }
            var rms = Math.Sqrt(sum / segmentFrames);
            result.Add(rms <= 1e-9 ? -96 : 20 * Math.Log10(rms));
        }
        return result;
    }


    // ------------------------------------------------------------------ nspec

    /// <summary>分析文件前 N 秒的频段能量和逐秒响度，用来看"参考音频的底噪长什么样"。</summary>
    private static int NoiseProfile(Dictionary<string, string> options)
    {
        var path = Get(options, "file", "");
        var seconds = GetInt(options, "seconds", 10);
        using var reader = new AudioFileReader(path);
        var rate = reader.WaveFormat.SampleRate;
        var channels = reader.WaveFormat.Channels;

        var total = rate * seconds;
        var mono = new float[total];
        var buffer = new float[rate * channels];
        var frames = 0;
        while (frames < total)
        {
            var read = reader.Read(buffer, 0, Math.Min(buffer.Length, (total - frames) * channels));
            if (read <= 0) break;
            for (var i = 0; i < read / channels; i++) mono[frames + i] = buffer[i * channels];
            frames += read / channels;
        }

        // 逐秒 RMS
        var perSecond = new List<string>();
        for (var sec = 0; sec < seconds; sec++)
        {
            var start = sec * rate;
            if (start >= frames) break;
            double sum = 0;
            var n = Math.Min(rate, frames - start);
            for (var i = 0; i < n; i++) sum += mono[start + i] * (double)mono[start + i];
            var rms = Math.Sqrt(sum / Math.Max(1, n));
            perSecond.Add($"{20 * Math.Log10(Math.Max(rms, 1e-9)):0.0}");
        }

        // 频段能量（取全段平均功率谱）
        var bands = new (string Name, double Lo, double Hi)[]
        {
            ("<200", 20, 200), ("200-500", 200, 500), ("500-1k", 500, 1000),
            ("1k-2k", 1000, 2000), ("2k-4k", 2000, 4000), ("4k-8k", 4000, 8000), ("8k+", 8000, 20000)
        };

        const int size = 16384;
        var log2 = (int)Math.Log(size, 2);
        var energy = new double[bands.Length];
        var windows = 0;
        for (var pos = 0; pos + size <= frames; pos += size)
        {
            var complex = new NAudio.Dsp.Complex[size];
            for (var i = 0; i < size; i++)
            {
                var w = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (size - 1)));
                complex[i].X = (float)(mono[pos + i] * w);
                complex[i].Y = 0;
            }

            NAudio.Dsp.FastFourierTransform.FFT(true, log2, complex);
            for (var bin = 1; bin < size / 2; bin++)
            {
                var hz = bin * rate / (double)size;
                var power = complex[bin].X * complex[bin].X + complex[bin].Y * complex[bin].Y;
                for (var b = 0; b < bands.Length; b++)
                    if (hz >= bands[b].Lo && hz < bands[b].Hi) energy[b] += power;
            }

            windows++;
        }

        var parts = new List<string>();
        for (var b = 0; b < bands.Length; b++)
            parts.Add($"{Json(bands[b].Name)}:{20 * Math.Log10(Math.Sqrt(energy[b] / Math.Max(1, windows)) + 1e-9):0.0}");

        Console.WriteLine(
            $"{{\"ok\":true,\"mode\":\"nspec\",\"seconds\":{seconds}," +
            $"\"perSecondDb\":[{string.Join(",", perSecond)}]," +
            $"\"bands\":{{{string.Join(",", parts)}}}}}");
        return 0;
    }

    // ------------------------------------------------------------------ chainout

    private static int ChainOut(Dictionary<string, string> options)
    {
        var file = Get(options, "file", Path.Combine(Path.GetTempPath(), "am_tone.wav"));
        var useMixer = GetInt(options, "mixer", 1) == 1;
        var useDucker = GetInt(options, "ducker", 1) == 1;
        var useTap = GetInt(options, "tap", 1) == 1;
        var seconds = GetInt(options, "seconds", 3);
        var outPath = Get(options, "out", Path.Combine(Path.GetTempPath(), "am_chainout.wav"));

        var render = AudioDevices.Find(AudioDevices.Render(), Get(options, "render", "CABLE"))
                     ?? throw new InvalidOperationException("render not found");
        var record = AudioDevices.Find(AudioDevices.Capture(), Get(options, "record", "CABLE"))
                     ?? throw new InvalidOperationException("record not found");

        using var reader = new AudioFileReader(file);
        ISampleProvider chain = reader;
        if (chain.WaveFormat.SampleRate != 44100)
            chain = new WdlResamplingSampleProvider(chain, 44100);

        if (useTap) chain = new LevelTap(chain);
        var volume = new VolumeSampleProvider(chain) { Volume = 1f };
        ISampleProvider final = volume;
        if (useDucker) final = new DuckingProvider(volume) { Enabled = false };
        if (useMixer) final = GetInt(options, "na", 0) == 1
            ? new NAudio.Wave.SampleProviders.MixingSampleProvider(new[] { final }) { ReadFully = true }
            : new SimpleMixer(new[] { final });

        using var recorder = new WavRecorder();
        recorder.Start(record.Id, outPath);
        Thread.Sleep(300);

        var device = AudioDevices.Open(render.Id);
        using (var output = new WasapiOut(device, AudioClientShareMode.Shared, false, 100))
        {
            output.Init(final.ToWaveProvider());
            output.Play();
            Thread.Sleep(seconds * 1000);
            output.Stop();
        }

        Thread.Sleep(200);
        recorder.Stop();

        var stats = Analyze(outPath);
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"chainout\",\"mixer\":{useMixer},\"ducker\":{useDucker},\"tap\":{useTap},\"rmsDb\":{stats.RmsDb:0.0},\"peakDb\":{stats.PeakDb:0.0},\"silenceRatio\":{stats.SilenceRatio:0.000}}}");
        return 0;
    }

    // ------------------------------------------------------------------ fft

    private static int Fft(Dictionary<string, string> options)
    {
        var path = Get(options, "file", Path.Combine(Path.GetTempPath(), "am_e2e.wav"));
        using var reader = new AudioFileReader(path);
        var rate = reader.WaveFormat.SampleRate;
        var channels = reader.WaveFormat.Channels;

        var raw = new List<float>();
        var buffer = new float[rate * channels];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i < read; i++) raw.Add(buffer[i]);

        var frames = raw.Count / channels;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++) mono[i] = raw[i * channels];

        const int size = 16384;
        var log2 = (int)Math.Log(size, 2);
        var start = Math.Max(0, frames / 2 - size / 2);
        var complex = new NAudio.Dsp.Complex[size];
        for (var i = 0; i < size && start + i < frames; i++)
        {
            var w = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (size - 1)));
            complex[i].X = (float)(mono[start + i] * w);
            complex[i].Y = 0;
        }

        NAudio.Dsp.FastFourierTransform.FFT(true, log2, complex);

        var peaks = new List<(double Hz, double Db)>();
        for (var i = 1; i < size / 2; i++)
        {
            var mag = Math.Sqrt(complex[i].X * complex[i].X + complex[i].Y * complex[i].Y);
            peaks.Add((i * rate / (double)size, mag <= 1e-9 ? -120 : 20 * Math.Log10(mag)));
        }

        var top = peaks.OrderByDescending(p => p.Db).Take(6)
            .Select(p => $"{p.Hz:0}Hz={p.Db:0.0}dB");
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"fft\",\"rate\":{rate},\"frames\":{frames},\"top\":[{string.Join(",", top.Select(t => Json(t)))}]}}");
        return 0;
    }

    // ------------------------------------------------------------------ spikes

    private static int Spikes(Dictionary<string, string> options)
    {
        var path = Get(options, "file", Path.Combine(Path.GetTempPath(), "am_loop.wav"));
        var threshold = (float)GetInt(options, "threshold", 30) / 100f;

        using var reader = new AudioFileReader(path);
        var rate = reader.WaveFormat.SampleRate;
        var channels = reader.WaveFormat.Channels;

        var raw = new List<float>();
        var buffer = new float[rate * channels];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i < read; i++) raw.Add(buffer[i]);

        var frames = raw.Count / channels;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++) mono[i] = raw[i * channels];

        var hits = new List<int>();
        for (var i = 0; i < frames; i++)
            if (Math.Abs(mono[i]) > threshold) hits.Add(i);

        var minGap = int.MaxValue;
        var maxGap = 0;
        for (var i = 1; i < hits.Count; i++)
        {
            var gap = hits[i] - hits[i - 1];
            if (gap < minGap) minGap = gap;
            if (gap > maxGap) maxGap = gap;
        }

        var first = hits.Take(8).Select(i => i.ToString());
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"spikes\",\"rate\":{rate},\"frames\":{frames},\"threshold\":{threshold:0.00},\"count\":{hits.Count},\"first\":[{string.Join(",", first)}],\"minGap\":{(hits.Count > 1 ? minGap : 0)},\"maxGap\":{maxGap},\"ratePerSec\":{(frames > 0 ? hits.Count / (frames / (double)rate) : 0):0.0}}}");
        return 0;
    }

    // ------------------------------------------------------------------ pull

    private static int PullTest(Dictionary<string, string> options)
    {
        var file = Get(options, "file", Path.Combine(Path.GetTempPath(), "am_tone.wav"));
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        var micBuffer = new BufferedWaveProvider(format) { DiscardOnBufferOverflow = true };
        var micChain = micBuffer.ToSampleProvider();
        var micTap = new LevelTap(micChain);
        var micVolume = new VolumeSampleProvider(micTap) { Volume = 1f };

        var reader = new AudioFileReader(file);
        var sourceTap = new LevelTap(reader);
        var sourceVolume = new VolumeSampleProvider(sourceTap) { Volume = 1f };

        var ducker = new DuckingProvider(sourceVolume)
        {
            Enabled = true,
            DepthDb = 10,
            DetectorDb = () => micTap.PeakDb
        };

        var mixer = new SimpleMixer(new ISampleProvider[] { micVolume, ducker });
        var buffer = new float[5760];
        for (var k = 0; k < 20; k++)
        {
            var n = mixer.Read(buffer, 0, buffer.Length);
            var peak = 0f;
            for (var i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
            if (k % 5 == 0)
                Console.WriteLine($"  read={k} n={n} peak={peak:0.0000} preDb={mixer.PreClipPeakDb:0.0} srcDb={sourceTap.PeakDb:0.0}");
        }
        reader.Dispose();
        return 0;
    }

    // ------------------------------------------------------------------ chain

    private static int ChainTest(Dictionary<string, string> options)
    {
        var file = Get(options, "file", Path.Combine(Path.GetTempPath(), "am_tone.wav"));
        using var reader = new AudioFileReader(file);
        var tap = new LevelTap(reader);
        var volume = new VolumeSampleProvider(tap) { Volume = 1f };
        var ducker = new DuckingProvider(volume) { Enabled = false };
        var mixer = new SimpleMixer(new ISampleProvider[] { ducker });
        var buffer = new float[9600];
        for (var k = 0; k < 8; k++)
        {
            var n = mixer.Read(buffer, 0, buffer.Length);
            var peak = 0f;
            for (var i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
            Console.WriteLine($"  read={k} samples={n} peak={peak:0.0000} preDb={mixer.PreClipPeakDb:0.0} tapDb={tap.PeakDb:0.0}");
        }
        return 0;
    }

    // ------------------------------------------------------------------ mix

    private static int MixTest()
    {
        var mixer = new SimpleMixer(new ISampleProvider[] { new ToneProvider(440, 48000, 2, 0.25) });
        var buffer = new float[4800 * 2];
        var max = 0f;
        for (var k = 0; k < 100; k++)
        {
            var read = mixer.Read(buffer, 0, buffer.Length);
            for (var i = 0; i < read; i++)
            {
                var v = Math.Abs(buffer[i]);
                if (v > max) max = v;
            }
        }
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"mix\",\"max\":{max:0.0000}}}");

        // sanity check: a 440 Hz generator must produce 440 Hz
        var tone = new ToneProvider(440, 48000, 2);
        var mono = new float[24000];
        var probe = new float[48000];
        var produced = 0;
        while (produced < mono.Length)
        {
            tone.Read(probe, 0, probe.Length);
            for (var i = 0; i < probe.Length && produced < mono.Length; i += 2)
                mono[produced++] = probe[i];
        }
        var crossings = 0;
        for (var i = 1; i < mono.Length; i++)
            if ((mono[i - 1] < 0 && mono[i] >= 0) || (mono[i - 1] >= 0 && mono[i] < 0)) crossings++;
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"tonecheck\",\"crossings\":{crossings},\"freq\":{crossings / 2.0 / 0.5:0.0}}}");

        // does NAudio's MixingSampleProvider actually sum two inputs?
        var mixed = new NAudio.Wave.SampleProviders.MixingSampleProvider(new ISampleProvider[]
        {
            new ToneProvider(440, 48000, 2), new ToneProvider(660, 48000, 2)
        }) { ReadFully = true };
        var twoPeak = 0f;
        var twoBuf = new float[4800 * 2];
        for (var k = 0; k < 20; k++)
        {
            var n = mixed.Read(twoBuf, 0, twoBuf.Length);
            for (var i = 0; i < n; i++) twoPeak = Math.Max(twoPeak, Math.Abs(twoBuf[i]));
        }
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"mixsum\",\"peak\":{twoPeak:0.0000}}}");
        return 0;
    }

    // ------------------------------------------------------------------ gen

    private static int Gen(Dictionary<string, string> options)
    {
        var path = Get(options, "file", Path.Combine(Path.GetTempPath(), "am_tone.wav"));
        WriteToneWav(path, 440, GetInt(options, "seconds", 10));
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"gen\",\"file\":{Json(path)}}}");
        return 0;
    }

    // ------------------------------------------------------------------ engine

    private static int EngineTest(Dictionary<string, string> options)
    {
        var renderFragment = Get(options, "render", "ToDesk");
        var micFragment = Get(options, "mic", "");
        var file = Get(options, "file", "");
        var seconds = GetInt(options, "seconds", 6);

        var render = AudioDevices.Find(AudioDevices.Render(), renderFragment)
                     ?? throw new InvalidOperationException("render device not found: " + renderFragment);
        var captureDevices = AudioDevices.Capture();
        var mic = string.IsNullOrWhiteSpace(micFragment)
            ? captureDevices.FirstOrDefault(d => d.IsDefault) ?? captureDevices.First()
            : AudioDevices.Find(captureDevices, micFragment)
              ?? throw new InvalidOperationException("mic device not found: " + micFragment);

        using var engine = new AudioEngine();
        engine.Start(new EngineOptions
        {
            RenderDeviceId = render.Id,
            MicDeviceId = mic.Id,
            FilePath = string.IsNullOrWhiteSpace(file) ? null : file
        });

        Console.WriteLine($"{{\"ok\":true,\"mode\":\"engine\",\"render\":{Json(render.Name)},\"mic\":{Json(mic.Name)},\"file\":{Json(file)}}}");
        var ticks = seconds * 2;
        for (var i = 0; i < ticks; i++)
        {
            Thread.Sleep(500);
            Console.WriteLine($"  {{\"t\":{(i + 1) * 0.5:0.0},\"srcDb\":{engine.SourceLevelDb:0.0},\"micDb\":{engine.MicLevelDb:0.0},\"preDb\":{engine.PreClipLevelDb:0.0},\"outDb\":{engine.OutputLevelDb:0.0},\"duckDb\":{engine.DuckGainDb:0.0}}}");
        }

        engine.Stop();
        Console.WriteLine("{\"done\":true}");
        return 0;
    }

    // ------------------------------------------------------------------ tone
    // Plays a 440 Hz tone into a render endpoint (used as the captured child process).

    private static int Tone(Dictionary<string, string> options)
    {
        var fragment = Get(options, "render", "ToDesk");
        var seconds = GetInt(options, "seconds", 5);
        var device = AudioDevices.Find(AudioDevices.Render(), fragment)
                     ?? throw new InvalidOperationException("render device not found: " + fragment);

        using var renderDevice = AudioDevices.Open(device.Id);
        var tone = new ToneProvider(440, 48000, 2);
        using var output = new WasapiOut(renderDevice, AudioClientShareMode.Shared, false, 100);
        output.Init(tone.ToWaveProvider());
        output.Play();
        Thread.Sleep(seconds * 1000);
        output.Stop();
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"tone\",\"render\":{Json(device.Name)}}}");
        return 0;
    }

    // ------------------------------------------------------------------ proc
    // Spawns a child process that plays a tone, captures that process tree and measures it.

    private static int Proc(Dictionary<string, string> options)
    {
        var seconds = GetInt(options, "seconds", 3);
        var renderFragment = Get(options, "render", "ToDesk");

        var exe = Environment.ProcessPath ?? "dotnet.exe";
        var dll = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? string.Empty;
        var isDotnet = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var toneArgs = $"tone --render \"{renderFragment}\" --seconds {seconds + 4}";
        var psi = new ProcessStartInfo(exe, isDotnet ? $"\"{dll}\" {toneArgs}" : toneArgs)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var player = System.Diagnostics.Process.Start(psi)
                           ?? throw new InvalidOperationException("cannot start tone player");

        Thread.Sleep(1200);

        // optionally lower the endpoint volume to see whether capture follows it
        NAudio.CoreAudioApi.MMDevice? volumeDevice = null;
        var restoreVolume = 1f;
        if (options.ContainsKey("vol"))
        {
            var renderDevice = AudioDevices.Find(AudioDevices.Render(), renderFragment);
            if (renderDevice is not null)
            {
                volumeDevice = AudioDevices.Open(renderDevice.Id);
                restoreVolume = volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar = GetInt(options, "vol", 100) / 100f;
                Console.Error.WriteLine($"endpoint volume set to {volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar:0.00}");
            }
        }

        // optionally lower the child's own session volume (what the app's own slider does)
        if (options.ContainsKey("sessvol"))
        {
            try
            {
                var renderDevice = AudioDevices.Find(AudioDevices.Render(), renderFragment);
                if (renderDevice is not null)
                {
                    using var sessionDevice = AudioDevices.Open(renderDevice.Id);
                    var sessions = sessionDevice.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        try
                        {
                            if (sessions[i].GetProcessID == player.Id)
                            {
                                sessions[i].SimpleAudioVolume.Volume = GetInt(options, "sessvol", 100) / 100f;
                                Console.Error.WriteLine("session volume set to " + sessions[i].SimpleAudioVolume.Volume.ToString("0.00"));
                            }
                        }
                        catch { /* session vanished */ }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("session volume failed: " + ex.Message);
            }
        }

        var samples = new List<float>();
        var capture = new ProcessLoopbackCapture(player.Id);
        var peak = 0f;
        var frames = 0;
        capture.DataAvailable += (_, e) =>
        {
            var count = e.BytesRecorded / 4;
            lock (samples)
            {
                for (var i = 0; i < count; i++)
                {
                    var v = BitConverter.ToSingle(e.Buffer, i * 4);
                    samples.Add(v);
                    var a = Math.Abs(v);
                    if (a > peak) peak = a;
                    frames++;
                }
            }
        };

        if (options.ContainsKey("sta"))
        {
            Exception? staError = null;
            var staThread = new Thread(() =>
            {
                try { capture.Start(); }
                catch (Exception ex) { staError = ex; }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (staError is not null) throw new InvalidOperationException("STA: " + staError.Message, staError);
        }
        else
        {
            capture.Start();
        }
        Thread.Sleep(seconds * 1000);        capture.Stop();
        capture.Dispose();

        try { player.WaitForExit(3000); } catch { /* ignore */ }

        if (volumeDevice is not null)
        {
            try { volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar = restoreVolume; } catch { /* ignore */ }
            volumeDevice.Dispose();
        }

        float[] data;
        lock (samples) data = samples.ToArray();
        var ratio = ToneRatio(data, 48000, 440);
        var rms = Rms(data);

        Console.WriteLine($"{{\"ok\":{(frames > 0 ? "true" : "false")},\"mode\":\"proc\",\"pid\":{player.Id},\"frames\":{frames},\"rmsDb\":{(rms <= 1e-9 ? -96 : 20 * Math.Log10(rms)):0.0},\"peakDb\":{(peak <= 1e-9 ? -96 : 20 * Math.Log10(peak)):0.0},\"tone440\":{ratio:0.0000}}}");
        return frames > 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ freq

    private static int Freq(Dictionary<string, string> options)
    {
        var path = Get(options, "file", Path.Combine(Path.GetTempPath(), "am_loop.wav"));
        using var reader = new AudioFileReader(path);
        var rate = reader.WaveFormat.SampleRate;
        var channels = reader.WaveFormat.Channels;

        var raw = new List<float>();
        var buffer = new float[rate * channels];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i < read; i++) raw.Add(buffer[i]);

        var frames = raw.Count / channels;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++) mono[i] = raw[i * channels];

        var window = Math.Min(frames, rate / 2);
        var best = 0.0;
        var bestStart = 0;
        for (var start = 0; start + window <= frames; start += window / 2)
        {
            double sum = 0;
            for (var i = 0; i < window; i++) sum += (double)mono[start + i] * mono[start + i];
            if (sum > best)
            {
                best = sum;
                bestStart = start;
            }
        }

        var crossings = 0;
        for (var i = bestStart + 1; i < bestStart + window; i++)
        {
            if ((mono[i - 1] < 0 && mono[i] >= 0) || (mono[i - 1] >= 0 && mono[i] < 0)) crossings++;
        }

        var seconds = window / (double)rate;
        var frequency = crossings / 2.0 / seconds;
        var rms = Math.Sqrt(best / Math.Max(1, window));
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"freq\",\"file\":{Json(path)},\"rate\":{rate},\"channels\":{channels},\"frames\":{frames},\"seconds\":{seconds:0.00},\"freqHz\":{frequency:0.0},\"rmsDb\":{(rms <= 1e-9 ? -96 : 20 * Math.Log10(rms)):0.0}}}");
        return 0;
    }

    // ------------------------------------------------------------------ mic

    private static int Mic(Dictionary<string, string> options)
    {
        var fragment = Get(options, "device", "");
        var seconds = GetInt(options, "seconds", 3);
        var list = AudioDevices.Capture();
        var device = string.IsNullOrEmpty(fragment)
            ? list.FirstOrDefault(d => d.IsDefault) ?? list.FirstOrDefault()
            : AudioDevices.Find(list, fragment);
        if (device is null) throw new InvalidOperationException("capture device not found");

        var outPath = Get(options, "out", Path.Combine(Path.GetTempPath(), "am_mic.wav"));
        using var recorder = new WavRecorder();
        recorder.Start(device.Id, outPath);
        Thread.Sleep(seconds * 1000);
        recorder.Stop();

        var stats = Analyze(outPath);
        Console.WriteLine($"{{\"ok\":true,\"mode\":\"mic\",\"device\":{Json(device.Name)},\"rmsDb\":{stats.RmsDb:0.0},\"peakDb\":{stats.PeakDb:0.0},\"silenceRatio\":{stats.SilenceRatio:0.000}}}");
        return 0;
    }

    // ------------------------------------------------------------------ audio

    private sealed record Stats(double RmsDb, double PeakDb, double ToneRatio, double SilenceRatio);

    private static Stats Analyze(string path)
    {
        using var reader = new AudioFileReader(path);
        var buffer = new float[reader.WaveFormat.SampleRate * reader.WaveFormat.Channels * 4];
        var all = new List<float>();
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++) all.Add(buffer[i]);
            if (all.Count > 48_000 * 2 * 30) break;
        }

        var data = all.ToArray();
        var rms = Rms(data);
        var peak = data.Length == 0 ? 0 : data.Max(Math.Abs);
        var silent = data.Length == 0 ? 1.0 : data.Count(v => Math.Abs(v) < 0.001) / (double)data.Length;
        var ratio = ToneRatio(data, reader.WaveFormat.SampleRate, 440);

        return new Stats(
            rms <= 1e-9 ? -96 : 20 * Math.Log10(rms),
            peak <= 1e-9 ? -96 : 20 * Math.Log10(peak),
            ratio,
            silent);
    }

    private static double Rms(float[] data)
    {
        if (data.Length == 0) return 0;
        double sum = 0;
        foreach (var v in data) sum += (double)v * v;
        return Math.Sqrt(sum / data.Length);
    }

    private static double ToneRatio(float[] data, int sampleRate, double frequency)
    {
        if (data.Length < sampleRate / 10 || sampleRate <= 0) return 0;
        var w = 2 * Math.PI * frequency / sampleRate;
        var c = 2 * Math.Cos(w);
        double s0 = 0, s1 = 0, s2 = 0;
        foreach (var x in data)
        {
            s0 = x + c * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        var power = s1 * s1 + s2 * s2 - c * s1 * s2;
        var total = 0.0;
        foreach (var x in data) total += (double)x * x;
        if (total <= 1e-12) return 0;
        return Math.Max(0, power) / (total * data.Length / 2.0);
    }

    private static void WriteToneWav(string path, double frequency, int seconds)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        using var writer = new WaveFileWriter(path, format);
        var provider = new ToneProvider(frequency, 48000, 2);
        var buffer = new float[48000 * 2];
        for (var s = 0; s < seconds; s++)
        {
            provider.Read(buffer, 0, buffer.Length);
            var bytes = new byte[buffer.Length * 4];
            Buffer.BlockCopy(buffer, 0, bytes, 0, bytes.Length);
            writer.Write(bytes, 0, bytes.Length);
        }
    }

    // ------------------------------------------------------------------ utils

    private static Dictionary<string, string> Parse(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) continue;
            var key = args[i].TrimStart('-');
            var value = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "true";
            result[key] = value;
        }
        return result;
    }

    private static string Get(Dictionary<string, string> options, string key, string fallback)
        => options.TryGetValue(key, out var value) ? value : fallback;

    private static int GetInt(Dictionary<string, string> options, string key, int fallback)
        => options.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) ? parsed : fallback;

    private static string Json(string value)
        => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}

internal sealed class ToneProvider : ISampleProvider
{
    private readonly double _step;
    private readonly double _amplitude;
    private double _phase;

    public ToneProvider(double frequency, int sampleRate, int channels, double amplitude = 0.25)
    {
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        _step = 2 * Math.PI * frequency / sampleRate;
        _amplitude = amplitude;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        var channels = WaveFormat.Channels;
        for (var i = 0; i < count; i += channels)
        {
            var value = (float)(_amplitude * Math.Sin(_phase));
            for (var c = 0; c < channels; c++) buffer[offset + i + c] = value;
            _phase += _step;
            if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;
        }
        return count;
    }
}

/// <summary>Stereo generator with one pure tone per channel (used by the volume test).</summary>
internal sealed class StereoPartials : ISampleProvider
{
    private readonly (double Frequency, double Amplitude, int Channel)[] _partials;
    private readonly double[] _phase;
    private readonly double[] _step;

    public StereoPartials(int sampleRate, params (double Frequency, double Amplitude, int Channel)[] partials)
    {
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        _partials = partials;
        _phase = new double[partials.Length];
        _step = new double[partials.Length];
        for (var i = 0; i < partials.Length; i++)
            _step[i] = 2 * Math.PI * partials[i].Frequency / sampleRate;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        for (var i = 0; i < count; i += 2)
        {
            buffer[offset + i] = 0;
            buffer[offset + i + 1] = 0;
            for (var p = 0; p < _partials.Length; p++)
            {
                buffer[offset + i + _partials[p].Channel] += (float)(_partials[p].Amplitude * Math.Sin(_phase[p]));
                _phase[p] += _step[p];
                if (_phase[p] > 2 * Math.PI) _phase[p] -= 2 * Math.PI;
            }
        }
        return count;
    }
}
