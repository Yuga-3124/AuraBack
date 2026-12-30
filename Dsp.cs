using System;

// ============================================================
// FFT とスペクトラム解析（描画・OS に依存しない計算だけ）
// ============================================================

internal sealed class Fft
{
    private readonly int _n;
    private readonly int[] _rev;
    private readonly float[] _cos;
    private readonly float[] _sin;

    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
            throw new ArgumentException("size must be a power of two");

        _n = size;
        _rev = new int[size];
        _cos = new float[size / 2];
        _sin = new float[size / 2];

        int bits = 0;
        while ((1 << bits) < size)
            bits++;

        for (int i = 0; i < size; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
            {
                if ((i & (1 << b)) != 0)
                    r |= 1 << (bits - 1 - b);
            }
            _rev[i] = r;
        }

        for (int k = 0; k < size / 2; k++)
        {
            double a = 2.0 * Math.PI * k / size;
            _cos[k] = (float)Math.Cos(a);
            _sin[k] = (float)Math.Sin(a);
        }
    }

    /// <summary>in-place 複素 FFT（前方向）。</summary>
    public void Transform(float[] re, float[] im)
    {
        int n = _n;
        for (int i = 0; i < n; i++)
        {
            int j = _rev[i];
            if (j > i)
            {
                float t = re[i]; re[i] = re[j]; re[j] = t;
                t = im[i]; im[i] = im[j]; im[j] = t;
            }
        }

        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size >> 1;
            int step = n / size;
            for (int start = 0; start < n; start += size)
            {
                for (int k = 0; k < half; k++)
                {
                    int idx = k * step;
                    float wr = _cos[idx];
                    float wi = -_sin[idx];
                    int a = start + k;
                    int b = a + half;
                    float tr = re[b] * wr - im[b] * wi;
                    float ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}

/// <summary>
/// 音声サンプル → 対数周波数のバンド(0..1)。
/// Levels = 見た目用に滑らかにしたもの / Raw = 瞬間値（スペクトログラム用）/ Peaks = ピークホールド
/// </summary>
internal sealed class SpectrumAnalyzer
{
    public const int FftSize = 4096;

    private const float FloorDb = -80f;
    private const float CeilDb = -12f;

    private readonly int _bands;
    private readonly Fft _fft = new Fft(FftSize);
    private readonly float[] _window = new float[FftSize];
    private readonly float[] _re = new float[FftSize];
    private readonly float[] _im = new float[FftSize];
    private readonly float[] _mag = new float[FftSize / 2];
    private readonly float[] _lo;
    private readonly float[] _hi;
    private readonly float[] _tilt;
    private readonly float[] _peakHold;
    private readonly float[] _peakVel;
    private int _rate;

    public float MinHz { get; }
    public float MaxHz { get; }

    /// <summary>感度の調整（dB）。</summary>
    public float GainDb { get; set; }

    public float[] Levels { get; }
    public float[] Raw { get; }
    public float[] Peaks { get; }

    public float Bass { get; private set; }
    public float Mid { get; private set; }
    public float Treble { get; private set; }
    public float Rms { get; private set; }

    public int Bands => _bands;

    public SpectrumAnalyzer(int bands, float minHz = 40f, float maxHz = 16000f)
    {
        _bands = bands;
        MinHz = minHz;
        MaxHz = maxHz;
        _lo = new float[bands];
        _hi = new float[bands];
        _tilt = new float[bands];
        Levels = new float[bands];
        Raw = new float[bands];
        Peaks = new float[bands];
        _peakHold = new float[bands];
        _peakVel = new float[bands];

        for (int i = 0; i < FftSize; i++)
            _window[i] = (float)(0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));
    }

    private void Rebuild(int rate)
    {
        _rate = rate;
        double ratio = Math.Pow(MaxHz / MinHz, 1.0 / _bands);
        for (int b = 0; b < _bands; b++)
        {
            double f0 = MinHz * Math.Pow(ratio, b);
            double f1 = f0 * ratio;
            _lo[b] = (float)(f0 * FftSize / rate);
            _hi[b] = (float)(f1 * FftSize / rate);

            double fc = Math.Sqrt(f0 * f1);
            _tilt[b] = (float)(2.0 * Math.Log(fc / 1000.0, 2.0)); // 高域を持ち上げて見た目を揃える
        }
    }

    /// <summary>
    /// samples は FftSize 個（新しいものが末尾）。
    /// </summary>
    public void Analyze(float[] samples, int sampleRate, float dt)
    {
        if (sampleRate <= 0)
            sampleRate = 48000;
        if (sampleRate != _rate)
            Rebuild(sampleRate);

        double sumSq = 0;
        int rmsFrom = FftSize - 2048;
        for (int i = 0; i < FftSize; i++)
        {
            float s = samples[i];
            _re[i] = s * _window[i];
            _im[i] = 0f;
            if (i >= rmsFrom)
                sumSq += s * s;
        }
        Rms = (float)Math.Sqrt(sumSq / 2048.0);

        _fft.Transform(_re, _im);

        int nb = FftSize / 2;
        float norm = 4f / FftSize; // Hann 窓 + 片側スペクトルで、フルスケールの正弦波が 1.0 になる
        for (int k = 0; k < nb; k++)
            _mag[k] = (float)Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]) * norm;

        float attackK = 1f - (float)Math.Exp(-dt / 0.030f);
        float decayK = 1f - (float)Math.Exp(-dt / 0.160f);

        for (int b = 0; b < _bands; b++)
        {
            float lo = _lo[b];
            float hi = _hi[b];
            float m;

            if (hi - lo < 1f)
            {
                // 1ビンより細い帯域は、隣り合うビンの間を補間する。
                float pos = (lo + hi) * 0.5f;
                int i0 = Math.Min((int)pos, nb - 1);
                int i1 = Math.Min(i0 + 1, nb - 1);
                float fr = pos - i0;
                m = _mag[i0] * (1f - fr) + _mag[i1] * fr;
            }
            else
            {
                int a = Math.Max(1, (int)Math.Ceiling(lo));
                int c = Math.Min(nb - 1, (int)Math.Floor(hi));
                m = 0f;
                for (int k = a; k <= c; k++)
                {
                    if (_mag[k] > m)
                        m = _mag[k];
                }
            }

            float db = 20f * (float)Math.Log10(Math.Max(m, 1e-7f)) + _tilt[b] + GainDb;
            float v = Math.Clamp((db - FloorDb) / (CeilDb - FloorDb), 0f, 1f);
            Raw[b] = v;

            float cur = Levels[b];
            cur += (v - cur) * (v > cur ? attackK : decayK);
            Levels[b] = cur;

            // ピーク：少し保持してから加速しながら落ちる
            if (cur >= _peakHold[b])
            {
                _peakHold[b] = cur;
                _peakVel[b] = -0.25f; // 負の間は保持
            }
            else
            {
                _peakVel[b] += dt * 2.2f;
                if (_peakVel[b] > 0f)
                    _peakHold[b] = Math.Max(cur, _peakHold[b] - _peakVel[b] * dt);
            }
            Peaks[b] = _peakHold[b];
        }

        Bass = Average(0, _bands / 8);
        Mid = Average(_bands / 4, _bands * 5 / 8);
        Treble = Average(_bands * 5 / 8, _bands);
    }

    private float Average(int from, int to)
    {
        if (to <= from)
            return 0f;
        float sum = 0f;
        for (int i = from; i < to; i++)
            sum += Levels[i];
        return sum / (to - from);
    }

    /// <summary>バンド b の中心周波数(Hz)</summary>
    public float CenterHz(int b) =>
        MinHz * (float)Math.Pow(MaxHz / MinHz, (b + 0.5) / _bands);
}
