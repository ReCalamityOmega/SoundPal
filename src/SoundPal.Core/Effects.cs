using NAudio.Wave;

namespace SoundPal.Core;

/// <summary>Second-order biquad (RBJ cookbook), one instance per channel.</summary>
public sealed class Biquad
{
    private float _b0 = 1, _b1, _b2, _a1, _a2;
    private float _x1, _x2, _y1, _y2;

    public void LowPass(float sampleRate, float frequency, float q)
    {
        float w0 = 2 * MathF.PI * Math.Clamp(frequency, 20, sampleRate / 2f - 100) / sampleRate;
        float cos = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2 * MathF.Max(0.3f, q));
        float a0 = 1 + alpha;
        _b0 = (1 - cos) / 2 / a0;
        _b1 = (1 - cos) / a0;
        _b2 = _b0;
        _a1 = -2 * cos / a0;
        _a2 = (1 - alpha) / a0;
    }

    public void HighPass(float sampleRate, float frequency, float q)
    {
        float w0 = 2 * MathF.PI * Math.Clamp(frequency, 20, sampleRate / 2f - 100) / sampleRate;
        float cos = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2 * MathF.Max(0.3f, q));
        float a0 = 1 + alpha;
        _b0 = (1 + cos) / 2 / a0;
        _b1 = -(1 + cos) / a0;
        _b2 = _b0;
        _a1 = -2 * cos / a0;
        _a2 = (1 - alpha) / a0;
    }

    public float Process(float x)
    {
        var y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1;
        _x1 = x;
        _y2 = _y1;
        _y1 = y;
        return y;
    }

    public void Reset()
    {
        _x1 = _x2 = _y1 = _y2 = 0;
    }
}

/// <summary>Common base: pass-through when disabled.</summary>
public abstract class EffectBase : ISampleProvider
{
    protected readonly ISampleProvider Source;
    protected EffectBase(ISampleProvider source) => Source = source;

    public WaveFormat WaveFormat => Source.WaveFormat;
    public bool Enabled { get; set; }

    public int Read(float[] buffer, int offset, int count)
    {
        var read = Source.Read(buffer, offset, count);
        if (Enabled && read > 0) Process(buffer, offset, read);
        return read;
    }

    protected abstract void Process(float[] buffer, int offset, int count);
}

/// <summary>Muffled / "behind a wall" sound: resonant low-pass with a dry blend.</summary>
public sealed class MuffleEffect : EffectBase
{
    private readonly Biquad[] _filters = { new(), new() };
    private float _cutoff = 1200;

    public MuffleEffect(ISampleProvider source) : base(source) { }

    public float Cutoff
    {
        get => _cutoff;
        set { _cutoff = Math.Clamp(value, 150, 8000); }
    }

    public float Wet { get; set; } = 1.0f;

    protected override void Process(float[] buffer, int offset, int count)
    {
        var channels = WaveFormat.Channels;
        var rate = WaveFormat.SampleRate;
        foreach (var filter in _filters) filter.LowPass(rate, _cutoff, 0.9f);

        var wet = Math.Clamp(Wet, 0, 1);
        for (var i = 0; i < count; i++)
        {
            var channel = i % channels;
            var dry = buffer[offset + i];
            var filtered = _filters[channel].Process(dry);
            buffer[offset + i] = dry * (1 - wet) + filtered * wet;
        }
    }
}

/// <summary>
/// Walkie-talkie / radio: narrow band, hard saturation, bit crush and sample-rate
/// reduction. No noise floor - at full strength speech is barely intelligible.
/// </summary>
public sealed class RadioEffect : EffectBase
{
    private readonly Biquad _high = new();
    private readonly Biquad _low = new();
    private readonly Biquad _low2 = new();
    private readonly Biquad _low3 = new();
    private readonly Biquad _noiseLow = new();
    private readonly Biquad _noiseHigh = new();
    private readonly Random _random = new(4242);
    private float _severity = 0.5f;
    private float _hiss;
    private float _hissGate;
    private float _envelope;

    public RadioEffect(ISampleProvider source) : base(source) { }

    /// <summary>0 = 近处、干净的电台，1 = 等于旧版两倍强度（0.5 即旧版最大）。</summary>
    public float Severity
    {
        get => _severity;
        set => _severity = Math.Clamp(value, 0f, 1f);
    }

    protected override void Process(float[] buffer, int offset, int count)
    {
        var channels = WaveFormat.Channels;
        var rate = WaveFormat.SampleRate;

        // 滑块 0~1 对应内部强度 0~2
        var d = _severity * 2f;

        // 通信频带：比之前更闷一点，高频收得更紧
        var lowCut = 400f + 120f * d;      // 400 Hz -> 640 Hz
        var highCut = 2800f - 600f * d;    // 2800 Hz -> 1600 Hz
        _high.HighPass(rate, lowCut, 0.72f);
        _low.LowPass(rate, highCut, 0.72f);
        _low2.LowPass(rate, highCut, 0.72f);
        _low3.LowPass(rate, highCut, 0.72f);
        _noiseHigh.HighPass(rate, 320f, 0.72f);
        _noiseLow.LowPass(rate, 3800f, 0.72f);

        // AGC：说话和喊叫出来一样响，这是“电台味”的核心
        var attack = 1f - (float)Math.Exp(-1.0 / (rate * 0.004));
        var release = 1f - (float)Math.Exp(-1.0 / (rate * 0.120));
        var targetLevel = 0.30f - 0.08f * d;
        var maxGain = 5f + 4f * d;

        var drive = 1.6f + 1.8f * d;
        var norm = 1f / (float)Math.Tanh(drive);
        var hissLevel = 0.010f + 0.022f * d;

        // 底噪用慢速包络门控：说话期间保持连续，安静后缓缓淡出
        var hissAttack = 1f - (float)Math.Exp(-1.0 / (rate * 0.015));
        var hissRelease = 1f - (float)Math.Exp(-1.0 / (rate * 0.090));

        for (var i = 0; i < count; i += channels)
        {
            var x = 0f;
            for (var c = 0; c < channels; c++) x += buffer[offset + i + c];
            x /= channels;

            x = _high.Process(x);
            x = _low.Process(x);
            x = _low2.Process(x);
            x = _low3.Process(x);

            var level = Math.Abs(x);
            _envelope += (level - _envelope) * (level > _envelope ? attack : release);

            var gain = Math.Clamp(targetLevel / Math.Max(_envelope, 1e-4f), 0.35f, maxGain);
            x *= gain;

            x = (float)Math.Tanh(x * drive) * norm;

            // 轻微沙沙声：慢速门控，说话时连续不断，安静后淡出
            var target = Math.Clamp(_envelope * 30f, 0f, 1f);
            _hissGate += (target - _hissGate) * (target > _hissGate ? hissAttack : hissRelease);
            if (_hissGate > 0.002f)
            {
                var white = (float)_random.NextDouble() * 2 - 1;
                var band = _noiseLow.Process(_noiseHigh.Process(white));
                _hiss = _hiss * 0.90f + band * 0.10f;              // 再柔化一点
                var flicker = 0.85f + 0.30f * (float)_random.NextDouble();  // 自然起伏
                x += _hiss * hissLevel * _hissGate * flicker;
            }

            x = Math.Clamp(x, -1f, 1f);

            for (var c = 0; c < channels; c++) buffer[offset + i + c] = x;
        }
    }
}

/// <summary>Wind noise: filtered noise with slow gusts, mixed into the dry signal.</summary>
public sealed class WindEffect : EffectBase
{
    private readonly Biquad[] _filters = { new(), new() };
    private readonly Random _random = new(6789);
    private double _phase;
    private float _amount = 0.35f;

    public WindEffect(ISampleProvider source) : base(source) { }

    public float Amount
    {
        get => _amount;
        set => _amount = Math.Clamp(value, 0f, 1f);
    }

    public float Cutoff { get; set; } = 700f;
    public float GustRate { get; set; } = 0.25f;

    protected override void Process(float[] buffer, int offset, int count)
    {
        var channels = WaveFormat.Channels;
        var rate = WaveFormat.SampleRate;
        foreach (var f in _filters) f.LowPass(rate, Cutoff, 0.7f);

        var step = 2 * Math.PI * GustRate / rate;
        var amount = _amount;

        for (var i = 0; i < count; i++)
        {
            var channel = i % channels;
            var noise = (float)_random.NextDouble() * 2 - 1;
            var wind = _filters[channel].Process(noise);

            // gust shape: smooth, mostly quiet with occasional swells
            var lfo = 0.5 + 0.5 * Math.Sin(_phase);
            var gust = (float)(lfo * lfo * lfo);

            buffer[offset + i] += wind * gust * amount * 2.0f;
        }

        _phase += step * count / Math.Max(1, channels);
        if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;
    }
}

/// <summary>Per-source effect chain: muffle -> radio -> wind.</summary>
public sealed class EffectChain : ISampleProvider
{
    private readonly MuffleEffect _muffle;
    private readonly RadioEffect _radio;
    private readonly WindEffect _wind;

    public EffectChain(ISampleProvider source)
    {
        _muffle = new MuffleEffect(source);
        _radio = new RadioEffect(_muffle);
        _wind = new WindEffect(_radio);
    }

    public WaveFormat WaveFormat => _wind.WaveFormat;

    public int Read(float[] buffer, int offset, int count) => _wind.Read(buffer, offset, count);

    public bool MuffleEnabled
    {
        get => _muffle.Enabled;
        set => _muffle.Enabled = value;
    }

    public bool RadioEnabled
    {
        get => _radio.Enabled;
        set => _radio.Enabled = value;
    }

    public bool WindEnabled
    {
        get => _wind.Enabled;
        set => _wind.Enabled = value;
    }

    public float MuffleCutoff
    {
        get => _muffle.Cutoff;
        set => _muffle.Cutoff = value;
    }

    public float RadioDrive
    {
        get => _radio.Severity;
        set => _radio.Severity = value;
    }

    public float WindAmount
    {
        get => _wind.Amount;
        set => _wind.Amount = value;
    }

    public bool AnyEnabled => _muffle.Enabled || _radio.Enabled || _wind.Enabled;
}
