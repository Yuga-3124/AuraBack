using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// ============================================================
// ライブ壁紙の共通部品
// ============================================================

internal static class VisualKit
{
    public static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    public static float Lerp(float a, float b, float t) => a + (b - a) * t;

    public static float Smooth(float e0, float e1, float x)
    {
        float t = Clamp01((x - e0) / (e1 - e0));
        return t * t * (3f - 2f * t);
    }

    /// <summary>v を target へ指数的に近づける（tau 秒で約63%）。</summary>
    public static void Approach(ref float v, float target, float dt, float tau)
    {
        float k = 1f - (float)Math.Exp(-dt / Math.Max(0.0001f, tau));
        v += (target - v) * k;
    }

    public static Color Mix(Color a, Color b, float t)
    {
        t = Clamp01(t);
        return Color.FromArgb(
            (int)Math.Round(a.A + (b.A - a.A) * t),
            (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t),
            (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    public static Color Scale(Color c, float k) =>
        Color.FromArgb(
            c.A,
            Math.Clamp((int)Math.Round(c.R * k), 0, 255),
            Math.Clamp((int)Math.Round(c.G * k), 0, 255),
            Math.Clamp((int)Math.Round(c.B * k), 0, 255));

    public static Color WithAlpha(Color c, float alpha01) =>
        Color.FromArgb(Math.Clamp((int)Math.Round(alpha01 * 255f), 0, 255), c.R, c.G, c.B);

    public static Color FromHsv(float h, float s, float v, int alpha = 255)
    {
        h = ((h % 360f) + 360f) % 360f;
        float c = v * s;
        float x = c * (1f - Math.Abs((h / 60f) % 2f - 1f));
        float m = v - c;
        float r, g, b;
        switch ((int)(h / 60f))
        {
            case 0: r = c; g = x; b = 0; break;
            case 1: r = x; g = c; b = 0; break;
            case 2: r = 0; g = c; b = x; break;
            case 3: r = 0; g = x; b = c; break;
            case 4: r = x; g = 0; b = c; break;
            default: r = c; g = 0; b = x; break;
        }
        return Color.FromArgb(
            alpha,
            Math.Clamp((int)Math.Round((r + m) * 255f), 0, 255),
            Math.Clamp((int)Math.Round((g + m) * 255f), 0, 255),
            Math.Clamp((int)Math.Round((b + m) * 255f), 0, 255));
    }

    /// <summary>色とアルファだけを変えて描くための ImageAttributes（元画像は白のスプライト）。</summary>
    public static ImageAttributes TintAttributes(Color tint, float alpha)
    {
        var attrs = new ImageAttributes();
        var m = new ColorMatrix(new[]
        {
            new[] { tint.R / 255f, 0f, 0f, 0f, 0f },
            new[] { 0f, tint.G / 255f, 0f, 0f, 0f },
            new[] { 0f, 0f, tint.B / 255f, 0f, 0f },
            new[] { 0f, 0f, 0f, Clamp01(alpha), 0f },
            new[] { 0f, 0f, 0f, 0f, 1f }
        });
        attrs.SetColorMatrix(m, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
        attrs.SetWrapMode(System.Drawing.Drawing2D.WrapMode.Clamp);
        return attrs;
    }

    [ThreadStatic] private static ImageAttributes? t_sharedTint;
    [ThreadStatic] private static ColorMatrix? t_sharedMatrix;

    /// <summary>
    /// TintAttributes の「使い回し版」。スレッドごとに 1 組の ImageAttributes / ColorMatrix を持ち、
    /// 呼ぶたびに色とアルファだけ書き換えて返す。
    ///
    /// 【なぜ必要か】
    ///   TintAttributes は呼ぶたびに ImageAttributes（GDI+ のネイティブ資源）と ColorMatrix（5×5 の配列）を作る。
    ///   雲 11 個・光の円 4〜8 個ぶんを毎フレーム作って捨てると、GC とネイティブ資源の確保が地味に効く。
    ///
    /// 【使い方の約束】
    ///   ・戻り値は Dispose しない（using を付けない）。
    ///   ・次に TintShared を呼ぶまでの間だけ有効。取得したらすぐ DrawSprite / DrawImage に渡すこと。
    ///   ・描画スレッドごとに別のインスタンスなので、スレッド間で衝突しない。
    /// </summary>
    public static ImageAttributes TintShared(Color tint, float alpha)
    {
        ColorMatrix m = t_sharedMatrix ??= new ColorMatrix(new[]
        {
            new[] { 1f, 0f, 0f, 0f, 0f },
            new[] { 0f, 1f, 0f, 0f, 0f },
            new[] { 0f, 0f, 1f, 0f, 0f },
            new[] { 0f, 0f, 0f, 1f, 0f },
            new[] { 0f, 0f, 0f, 0f, 1f }
        });
        m.Matrix00 = tint.R / 255f;
        m.Matrix11 = tint.G / 255f;
        m.Matrix22 = tint.B / 255f;
        m.Matrix33 = Clamp01(alpha);

        ImageAttributes? attrs = t_sharedTint;
        if (attrs == null)
        {
            attrs = new ImageAttributes();
            attrs.SetWrapMode(System.Drawing.Drawing2D.WrapMode.Clamp);
            t_sharedTint = attrs;
        }
        attrs.SetColorMatrix(m, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
        return attrs;
    }

    /// <summary>スプライトを、小数座標のまま滑らかに描く（低解像度でも動きがカクつかない）。</summary>
    public static void DrawSprite(
        Graphics g, Bitmap sprite, float x, float y, float w, float h, ImageAttributes attrs)
    {
        var pts = new[] { new PointF(x, y), new PointF(x + w, y), new PointF(x, y + h) };
        g.DrawImage(sprite, pts, new RectangleF(0, 0, sprite.Width, sprite.Height), GraphicsUnit.Pixel, attrs);
    }

    public static Bitmap CreateBitmap(int w, int h, int[] argbPremultiplied)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        BitmapData data = bmp.LockBits(
            new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            for (int y = 0; y < h; y++)
                Marshal.Copy(argbPremultiplied, y * w, IntPtr.Add(data.Scan0, y * data.Stride), w);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    private static int Pack(float a01, float shade)
    {
        a01 = Clamp01(a01);
        int a = (int)Math.Round(a01 * 255f);
        int c = (int)Math.Round(Clamp01(shade) * a01 * 255f); // 乗算済みアルファ
        return (a << 24) | (c << 16) | (c << 8) | c;
    }

    /// <summary>中心が明るく、縁へなめらかに消える白い光（太陽・月・ボケ用）。</summary>
    public static Bitmap CreateGlowSprite(int size)
    {
        var px = new int[size * size];
        float half = size / 2f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x + 0.5f - half) / half;
                float dy = (y + 0.5f - half) / half;
                float d = (float)Math.Sqrt(dx * dx + dy * dy);
                float a = d >= 1f ? 0f : (float)Math.Pow(1f - d, 2.2);
                a += (float)Math.Exp(-d * d * 28f) * 0.55f; // 芯をさらに明るく
                px[y * size + x] = Pack(a, 1f);
            }
        }
        return CreateBitmap(size, size, px);
    }

    /// <summary>やわらかい雲（ぼかした楕円を重ねて作る。下側をわずかに暗くして立体感を出す）。</summary>
    public static Bitmap CreateCloudSprite(int w, int h, int seed)
    {
        var rnd = new Random(seed);
        const int body = 18;
        const int flat = 5;
        int n = body + flat;
        var cx = new float[n];
        var cy = new float[n];
        var rx = new float[n];
        var ry = new float[n];
        var amp = new float[n];

        for (int i = 0; i < body; i++)
        {
            float t = (i + (float)rnd.NextDouble() * 0.8f) / body;
            float env = (float)Math.Pow(Math.Sin(Math.PI * Math.Min(1f, t)), 0.8);
            cx[i] = w * (0.14f + 0.72f * t);
            ry[i] = h * (0.15f + 0.22f * env * (0.6f + 0.4f * (float)rnd.NextDouble()));
            rx[i] = ry[i] * (1.3f + (float)rnd.NextDouble() * 0.7f);
            cy[i] = h * 0.68f - env * h * 0.22f * (0.5f + 0.5f * (float)rnd.NextDouble());
            amp[i] = 0.55f + 0.35f * (float)rnd.NextDouble();
        }
        for (int i = body; i < n; i++)
        {
            float t = (i - body + 0.5f) / flat;
            cx[i] = w * (0.20f + 0.60f * t);
            cy[i] = h * 0.74f;
            ry[i] = h * 0.13f;
            rx[i] = w * 0.17f;
            amp[i] = 0.60f;
        }

        var px = new int[w * h];
        for (int y = 0; y < h; y++)
        {
            float shade = 0.80f + 0.20f * (float)Math.Pow(1f - (float)y / h, 0.8);
            for (int x = 0; x < w; x++)
            {
                float rest = 1f;
                for (int i = 0; i < n; i++)
                {
                    float dx = (x - cx[i]) / rx[i];
                    float dy = (y - cy[i]) / ry[i];
                    float d2 = dx * dx + dy * dy;
                    if (d2 >= 1f)
                        continue;
                    float b = amp[i] * (float)Math.Pow(1f - d2, 1.4);
                    rest *= 1f - b;
                }
                px[y * w + x] = Pack(1f - rest, shade);
            }
        }
        return CreateBitmap(w, h, px);
    }
}
