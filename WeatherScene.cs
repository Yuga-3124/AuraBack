using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

// ============================================================
// 天気のライブ壁紙
//   ・空・太陽の光・雲は「低解像度で描いてから拡大」するので、自然にぼける（軽くて柔らかい）
//   ・雨粒・雪・星・テキストは実解像度で鮮明に重ねる
//   ・晴れ：太陽が強く輝き、ときどき薄い雲が流れる
//     くもり：雲がたくさん流れる
//     雨：雨量(mm/h)に応じて雨粒の数・速さが変わる
// ============================================================

internal sealed class WeatherScene : ILiveScene
{
    // v6：見た目優先のため、粒の上限・雲の数・更新頻度は元の値のまま（ペンの使い回しなど、見た目が変わらない軽量化だけ入れてある）。
    private const int MaxDrops = 2600;
    private const int MaxFlakes = 1300;
    private const int MaxRipples = 110;
    private const int StarCount = 150;
    private const int LowWidth = 480;

    private static readonly WeatherData Fallback = new WeatherData
    {
        Code = 2,
        CloudPct = 45,
        IsPlaceholder = true,
        TempC = 0,
        FetchedAt = DateTime.Now
    };

    private readonly WeatherService _service;
    private readonly string _place;
    private volatile WeatherData? _override;
    private readonly Random _rnd = new Random();

    // ---- バッファ ----
    private Size _size = Size.Empty;
    private int _lowW;
    private int _lowH;
    private Bitmap? _sky;
    private Graphics? _skyG;
    private readonly Bitmap _glow;
    private readonly Bitmap[] _cloudSprites;
    private Bitmap? _textLayer;
    private WeatherData? _textData;

    // ============================================================
    //  負荷を下げるための仕組み（このファイルの要点）
    //
    //  【二層描画】
    //    1 面目 Render        … 空・雲・光（ぼかし系）。縮小した面（_renderSize）に描き、LiveWindow が拡大する
    //    2 面目 RenderOverlay … 星・月・雨・雪・雷・文字。実解像度（_size）の上に重ねる
    //    ※ _size = 実際の画面の大きさ（2 面目の座標系）、_renderSize = 1 面目の大きさ
    //
    //  【更新頻度を分ける】（空は変化がゆっくりなので、全部を毎フレーム描き直さない）
    //    ・空の静的な部分（グラデーション・太陽・光の筋・月の光）… 1 秒に 4 回
    //    ・雲＋霧・暗さ・白飛び … 1 秒に約 12 回 → 縮小面へ拡大して _base に保存し、その間は使い回す
    //    ・雨・雪・雷・文字 … 描画のたび（雨が降っていなければ 10fps で十分）
    // ============================================================
    // 空・太陽・光の筋の更新間隔。フレーム間隔（24fps で約 42ms）より短くしてあるので、実質「毎フレーム描き直す」。
    // 以前は空 0.08 秒・太陽まわり 0.25 秒（4 回/秒）で、太陽の脈動や光の筋の回転がカクついて見えた。
    private const double BaseInterval = 0.025;
    private const double SkyStaticInterval = 0.025;
    private const int SmoothFps = 24;                // 太陽・月が見えているときの fps（動くものがあるので滑らかに）
    private const int CalmFps = 12;                  // 太陽も月も見えない（くもり・霧など）ときの fps
    private Size _renderSize = Size.Empty;
    private Bitmap? _base;                          // 拡大済みの空（縮小面と同じ大きさ）
    private Graphics? _baseG;
    private double _baseBuilt = double.NegativeInfinity;
    private Bitmap? _skyStatic;                     // 空の「ゆっくり変わる部分」（低解像度）
    private Graphics? _skyStaticG;
    private double _skyStaticBuilt = double.NegativeInfinity;
    private float _sunI;                            // 静的な部分で求めた日差しの強さ（雲の後の白飛びで使う）
    private Rectangle[] _textRects = Array.Empty<Rectangle>(); // 文字が実際にある範囲（ここだけ合成する）
    private readonly ImageAttributes _wrapAttrs = CreateWrapAttrs();
    private int _textStamp = -1;

    // ---- 滑らかに追従する状態 ----
    private bool _init;
    private float _cloud = 0.4f;
    private float _rain;
    private float _snow;
    private float _fog;
    private float _thunder;
    private float _wind = 8f;
    private float _day = 1f;
    private float _tw;
    private float _moonI;
    private float _moonX;
    private float _moonY;

    // ---- 雲 ----
    private sealed class Cloud
    {
        public int Sprite;
        public float X;
        public float Y;
        public float Scale;
        public float Alpha;
        public float Phase;
        public bool Wisp;
    }

    private readonly List<Cloud> _clouds = new List<Cloud>();
    private double _nextSpawn;
    private double _nextWisp = double.NaN;

    // ---- 星 ----
    private readonly float[] _sx = new float[StarCount];
    private readonly float[] _sy = new float[StarCount];
    private readonly float[] _ss = new float[StarCount];
    private readonly float[] _sa = new float[StarCount];
    private readonly float[] _sw = new float[StarCount];
    private readonly float[] _sp = new float[StarCount];

    // ---- 雨 ----
    private readonly float[] _dx = new float[MaxDrops];
    private readonly float[] _dy = new float[MaxDrops];
    private readonly float[] _dv = new float[MaxDrops];
    private readonly float[] _dl = new float[MaxDrops];
    private readonly byte[] _db = new byte[MaxDrops];
    private float _dropCount;

    private struct Ripple
    {
        public bool On;
        public float X;
        public float Y;
        public float Age;
        public float Life;
        public float MaxR;
    }

    private readonly Ripple[] _ripples = new Ripple[MaxRipples];
    private float _rippleAcc;

    // ---- 雪 ----
    private readonly float[] _fx = new float[MaxFlakes];
    private readonly float[] _fy = new float[MaxFlakes];
    private readonly float[] _fv = new float[MaxFlakes];
    private readonly float[] _fr = new float[MaxFlakes];
    private readonly float[] _fp = new float[MaxFlakes];
    private float _flakeCount;

    // ---- 雷 ----
    private float _boltAge = 99f;
    private float _nextBolt = 3f;
    private PointF[]? _boltPts;

    public WeatherScene(WeatherService service, string placeName)
    {
        _service = service;
        _place = placeName;

        _glow = VisualKit.CreateGlowSprite(256);
        _cloudSprites = new Bitmap[6];
        for (int i = 0; i < _cloudSprites.Length; i++)
            _cloudSprites[i] = VisualKit.CreateCloudSprite(256, 128, 1000 + i * 37);

        for (int i = 0; i < StarCount; i++)
        {
            _sx[i] = (float)_rnd.NextDouble();
            _sy[i] = (float)Math.Pow(_rnd.NextDouble(), 1.3);
            _ss[i] = 1f + (float)_rnd.NextDouble() * 1.6f;
            _sa[i] = 0.35f + (float)_rnd.NextDouble() * 0.65f;
            _sw[i] = 0.6f + (float)_rnd.NextDouble() * 2.2f;
            _sp[i] = (float)(_rnd.NextDouble() * Math.PI * 2);
        }
    }

    /// <summary>プレビュー（null で実況に戻る）。どのスレッドからでも呼べる。</summary>
    public void SetPreview(WeatherData? data) => _override = data;

    public void SetPaused(bool paused)
    {
    }

    public void Resize(Size renderSize, Size fullSize)
    {
        Size size = fullSize;            // 雨・雪・文字など 2 面目の座標系
        _size = fullSize;
        _renderSize = renderSize;

        // 空は「低解像度で描いて拡大」。縮小面が小さいときは、低解像度も 320 幅に抑える（ぼかしなので差は出ない）。
        _lowW = Math.Min(renderSize.Width, renderSize.Width >= 1280 ? LowWidth : 256);
        _lowH = Math.Max(90, (int)Math.Round(_lowW * (double)renderSize.Height / Math.Max(1, renderSize.Width)));

        _skyG?.Dispose();
        _sky?.Dispose();
        _sky = new Bitmap(_lowW, _lowH, PixelFormat.Format32bppPArgb);
        _skyG = Graphics.FromImage(_sky);
        _skyG.SmoothingMode = SmoothingMode.AntiAlias;
        _skyG.InterpolationMode = InterpolationMode.Bilinear;
        _skyG.PixelOffsetMode = PixelOffsetMode.Half;

        _baseG?.Dispose();
        _base?.Dispose();
        _base = new Bitmap(renderSize.Width, renderSize.Height, PixelFormat.Format32bppPArgb);
        _baseG = Graphics.FromImage(_base);
        _baseG.SmoothingMode = SmoothingMode.AntiAlias;
        _baseBuilt = double.NegativeInfinity;

        _skyStaticG?.Dispose();
        _skyStatic?.Dispose();
        _skyStatic = new Bitmap(_lowW, _lowH, PixelFormat.Format32bppPArgb);
        _skyStaticG = Graphics.FromImage(_skyStatic);
        _skyStaticG.SmoothingMode = SmoothingMode.AntiAlias;
        _skyStaticG.InterpolationMode = InterpolationMode.Bilinear;
        _skyStaticG.PixelOffsetMode = PixelOffsetMode.Half;
        _skyStaticBuilt = double.NegativeInfinity;

        float s = size.Height / 1080f;
        for (int i = 0; i < MaxDrops; i++)
        {
            float depth = 0.45f + 0.55f * (float)_rnd.NextDouble();
            InitDrop(i, depth, s, true);
        }

        for (int i = 0; i < MaxFlakes; i++)
        {
            _fx[i] = (float)_rnd.NextDouble() * size.Width;
            _fy[i] = (float)_rnd.NextDouble() * size.Height;
            float depth = 0.4f + 0.6f * (float)_rnd.NextDouble();
            _fr[i] = (1.1f + 2.8f * depth) * Math.Max(0.8f, s);
            _fv[i] = (35f + 85f * depth) * Math.Max(0.8f, s);
            _fp[i] = (float)(_rnd.NextDouble() * Math.PI * 2);
        }

        _textLayer?.Dispose();
        _textLayer = null;
        _clouds.Clear();
        _init = false;
    }

    // 雨粒1つ分の初期化（depth: 奥行き 0.45〜1。手前ほど長く・速く・濃い）
    private void InitDrop(int i, float depth, float s, bool anywhere)
    {
        _dv[i] = (1000f + 750f * (float)_rnd.NextDouble()) * depth * Math.Max(0.8f, s);
        _dl[i] = (20f + 26f * (float)_rnd.NextDouble()) * depth * Math.Max(0.8f, s);
        _db[i] = (byte)Math.Clamp((int)((depth - 0.45f) / 0.55f * 3.99f), 0, 3);
        _dx[i] = (float)_rnd.NextDouble() * _size.Width * 1.3f - _size.Width * 0.15f;
        _dy[i] = anywhere
            ? (float)_rnd.NextDouble() * _size.Height
            : -_dl[i] * (float)_rnd.NextDouble();
    }

    // --------------------------------------------------------
    // フレーム
    // --------------------------------------------------------

    private static ImageAttributes CreateWrapAttrs()
    {
        var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);
        return attrs;
    }

    /// <summary>雨・雪・雷など、速い動きがあるか。</summary>
    private bool IsBusy() =>
        _rain > 0.05f || _snow > 0.05f || _thunder > 0.1f
        || _dropCount > 1f || _flakeCount > 1f || _boltAge < 1.5f;

    /// <summary>
    /// 太陽・月が見えている間は、脈動する光や回る光の筋を滑らかに見せるため 24fps。
    /// 太陽も月も見えない曇り・霧は、雲がゆっくり流れるだけなので 12fps で足りる。
    /// 降水・雷のときは、設定の fps（既定 30）で描く。
    /// </summary>
    public int GetDesiredFps(int configuredFps)
    {
        if (IsBusy())
            return configuredFps;

        // 太陽の脈動・光の筋・月の動きがあるときは滑らかに（24fps）。何も動かない曇りなどは低めでよい。
        bool lit = _sunI > 0.02f || _moonI > 0.02f;
        return Math.Min(configuredFps, lit ? SmoothFps : CalmFps);
    }

    /// <summary>
    /// 1 面目：空と雲（縮小面）。
    /// 空は BaseInterval 秒ごとに作り直して _base に保存し、その間のフレームは保存した絵をコピーするだけ。
    /// </summary>
    public void Render(Graphics g, Size size, double time, double dt)
    {
        if (_sky == null || _skyG == null || _base == null || _baseG == null || _renderSize != size)
            Resize(size, _size.IsEmpty ? size : _size);

        WeatherData wd = _override ?? _service.Current ?? Fallback;
        float fdt = (float)dt;
        float hour = (float)(wd.ForcedHour ?? DateTime.Now.TimeOfDay.TotalHours);

        UpdateTargets(wd, hour, fdt);
        UpdateClouds(time, fdt);

        if (time - _baseBuilt >= BaseInterval)
        {
            using (Perf.Time("weather.sky"))
                BuildBase(wd, hour, time);
            _baseBuilt = time;
        }

        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using (Perf.Time("weather.copy"))
        g.DrawImage(
            _base!,
            new Rectangle(0, 0, size.Width, size.Height),
            0, 0, size.Width, size.Height,
            GraphicsUnit.Pixel);
        g.CompositingMode = CompositingMode.SourceOver;
    }

    /// <summary>
    /// 2 面目：星・月・雪・雨・雷・文字（実解像度）。
    /// 細い線や文字は、縮小して拡大するとにじんだりギザギザになるので、ここは常に実解像度で描く。
    /// </summary>
    public void RenderOverlay(Graphics g, Size fullSize, double time, double dt)
    {
        WeatherData wd = _override ?? _service.Current ?? Fallback;
        float fdt = (float)dt;

        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (Perf.Time("weather.stars"))
        {
            DrawStars(g, time);
            DrawMoon(g);
        }

        using (Perf.Time("weather.precip"))
        {
            DrawSnow(g, fdt, time);
            DrawRain(g, fdt, time);
            DrawRipples(g, fdt);
            DrawLightning(g, fdt);
        }

        using (Perf.Time("weather.text"))
            DrawTextLayer(g, wd);
    }

    /// <summary>
    /// 空を作り直して、縮小面の大きさへ拡大して _base に保存する。
    /// 【実測で分かったこと】以前は GDI+ の DrawImage（ラップ指定つき）で拡大していて、83 万ピクセルで約 30ms かかっていた。
    /// GDI+ の「ラップ指定つき」は SIMD の効かない遅い経路に落ちるため。自前の双一次補間（FastImage）なら数 ms。
    /// </summary>
    private void BuildBase(WeatherData wd, float hour, double time)
    {
        RenderSky(wd, hour, time);

        using (Perf.Time("weather.upscale"))
            FastImage.UpscaleBilinear(_sky!, _base!);
    }

    private static float Bell(float x, float center, float width)
    {
        float d = (x - center) / width;
        return (float)Math.Exp(-d * d);
    }

    private void UpdateTargets(WeatherData wd, float hour, float dt)
    {
        float tCloud = (float)wd.CloudAmount;
        float tRain = (float)wd.RainMmh;
        float tSnow = (float)wd.SnowLevel;
        float tFog = wd.IsFog ? 1f : 0f;
        float tThunder = wd.IsThunder ? 1f : 0f;
        float tWind = (float)wd.WindKmh;

        float sr = (float)wd.SunriseHour;
        float ss = (float)wd.SunsetHour;
        float tDay = VisualKit.Smooth(sr - 0.6f, sr + 0.6f, hour)
            * (1f - VisualKit.Smooth(ss - 0.6f, ss + 0.6f, hour));
        float tTw = Math.Max(Bell(hour, sr, 0.75f), Bell(hour, ss, 0.75f));

        if (!_init)
        {
            _cloud = tCloud;
            _rain = tRain;
            _snow = tSnow;
            _fog = tFog;
            _thunder = tThunder;
            _wind = tWind;
            _day = tDay;
            _tw = tTw;
            _init = true;
            PopulateClouds();
            return;
        }

        VisualKit.Approach(ref _cloud, tCloud, dt, 1.6f);
        VisualKit.Approach(ref _rain, tRain, dt, 1.6f);
        VisualKit.Approach(ref _snow, tSnow, dt, 1.6f);
        VisualKit.Approach(ref _fog, tFog, dt, 1.8f);
        VisualKit.Approach(ref _thunder, tThunder, dt, 1.2f);
        VisualKit.Approach(ref _wind, tWind, dt, 2.0f);
        VisualKit.Approach(ref _day, tDay, dt, 0.8f);
        VisualKit.Approach(ref _tw, tTw, dt, 0.8f);
    }

    // --------------------------------------------------------
    // 雲
    // --------------------------------------------------------

    private int DesiredClouds() => (int)Math.Round(_cloud * 11f); // 以前は 11（改善案：8 に）

    private Cloud NewCloud(bool wisp, bool anywhere)
    {
        float k = _lowH / 270f;
        var c = new Cloud
        {
            Sprite = _rnd.Next(_cloudSprites.Length),
            Wisp = wisp,
            Phase = (float)(_rnd.NextDouble() * Math.PI * 2)
        };
        c.Scale = wisp
            ? 0.50f + 0.50f * (float)_rnd.NextDouble()
            : 0.55f + 0.85f * (float)_rnd.NextDouble();
        c.Y = _lowH * (wisp
            ? 0.06f + 0.30f * (float)_rnd.NextDouble()
            : 0.02f + 0.55f * (float)_rnd.NextDouble());
        c.Alpha = wisp
            ? 0.30f + 0.25f * (float)_rnd.NextDouble()
            : 0.62f + 0.33f * (float)_rnd.NextDouble();

        float w = 256f * c.Scale * k;
        c.X = anywhere
            ? -w + (float)_rnd.NextDouble() * (_lowW + w)
            : -w;
        return c;
    }

    private void PopulateClouds()
    {
        _clouds.Clear();
        int n = DesiredClouds();
        for (int i = 0; i < n; i++)
            _clouds.Add(NewCloud(false, true));
        _clouds.Sort((a, b) => a.Scale.CompareTo(b.Scale));
    }

    private void UpdateClouds(double time, float dt)
    {
        if (_sky == null)
            return;

        if (double.IsNaN(_nextWisp))
            _nextWisp = time + 5.0;

        float k = _lowH / 270f;
        int desired = DesiredClouds();

        int regular = 0;
        foreach (Cloud c in _clouds)
        {
            if (!c.Wisp)
                regular++;
        }

        if (regular < desired && time >= _nextSpawn)
        {
            _clouds.Add(NewCloud(false, false));
            _clouds.Sort((a, b) => a.Scale.CompareTo(b.Scale));
            _nextSpawn = time + 2.5 + _rnd.NextDouble() * 5.0;
        }

        // 晴れの日も、ときどき薄い雲がすーっと流れる。
        if (desired <= 2 && _rain < 0.2f && _snow < 0.2f && time >= _nextWisp)
        {
            _clouds.Add(NewCloud(true, false));
            _clouds.Sort((a, b) => a.Scale.CompareTo(b.Scale));
            _nextWisp = time + 22.0 + _rnd.NextDouble() * 38.0;
        }

        float baseSpeed = (4f + _wind * 0.35f) * k;
        for (int i = _clouds.Count - 1; i >= 0; i--)
        {
            Cloud c = _clouds[i];
            c.X += baseSpeed * (0.5f + c.Scale * 0.6f) * dt;

            if (c.X > _lowW + 10f)
            {
                float w = 256f * c.Scale * k;
                if (!c.Wisp && regular <= desired)
                {
                    c.X = -w;
                    c.Y = _lowH * (0.02f + 0.55f * (float)_rnd.NextDouble());
                }
                else
                {
                    if (!c.Wisp)
                        regular--;
                    _clouds.RemoveAt(i);
                }
            }
        }
    }

    // --------------------------------------------------------
    // 空（低解像度）
    // --------------------------------------------------------

    private void GetPalette(out Color top, out Color bottom)
    {
        Color tN = Color.FromArgb(5, 9, 26), bN = Color.FromArgb(18, 28, 60);
        Color tD = Color.FromArgb(34, 112, 220), bD = Color.FromArgb(150, 206, 252);
        Color tT = Color.FromArgb(60, 62, 142), bT = Color.FromArgb(255, 150, 96);

        Color t = VisualKit.Mix(tN, tD, _day);
        Color b = VisualKit.Mix(bN, bD, _day);

        float twk = _tw * 0.75f * (1f - _cloud * 0.5f);
        t = VisualKit.Mix(t, tT, twk);
        b = VisualKit.Mix(b, bT, twk);

        float gray = VisualKit.Clamp01(_cloud * 0.85f + _fog * 0.35f + _snow * 0.1f);
        Color gT = VisualKit.Mix(Color.FromArgb(20, 26, 38), Color.FromArgb(120, 130, 144), _day);
        Color gB = VisualKit.Mix(Color.FromArgb(34, 42, 56), Color.FromArgb(186, 194, 204), _day);
        gT = VisualKit.Mix(gT, Color.FromArgb(120, 100, 120), _tw * 0.35f);
        gB = VisualKit.Mix(gB, Color.FromArgb(220, 160, 130), _tw * 0.45f);
        t = VisualKit.Mix(t, gT, gray);
        b = VisualKit.Mix(b, gB, gray);

        float dk = VisualKit.Clamp01(_rain / 8f + _thunder * 0.35f);
        top = VisualKit.Scale(t, 1f - dk * 0.45f);
        bottom = VisualKit.Scale(b, 1f - dk * 0.40f);
    }

    private void DrawGlow(Graphics g, float cx, float cy, float radius, Color tint, float alpha)
    {
        if (alpha <= 0.003f || radius < 1f)
            return;
        ImageAttributes attrs = VisualKit.TintShared(tint, alpha); // 使い回し（Dispose しない）
        VisualKit.DrawSprite(g, _glow, cx - radius, cy - radius, radius * 2f, radius * 2f, attrs);
    }

    /// <summary>
    /// 空（低解像度）を描く。
    /// 太陽・光の筋・月・グラデーションは変化がゆっくり（光の筋は 1 秒に数 px 回るだけ）なので、
    /// RenderSkyStatic が別の絵に描き、4 回/秒だけ更新する。ここではそれをコピーして、
    /// 毎回動く「雲」と、その上にかぶせる霧・暗さ・白飛びだけを重ねる。
    /// 以前は太陽の光（色変換つきの大きな光の円を 8 個）と光の筋（半透明の三角 14 枚）を、毎フレーム描いていた。
    /// </summary>
    private void RenderSky(WeatherData wd, float hour, double time)
    {
        if (_skyStatic == null || time - _skyStaticBuilt >= SkyStaticInterval)
        {
            using (Perf.Time("weather.static"))
                RenderSkyStatic(wd, hour, time);
            _skyStaticBuilt = time;
        }

        Graphics sg = _skyG!;
        int w = _lowW;
        int h = _lowH;
        float k = h / 270f;
        float sunI = _sunI;

        sg.CompositingMode = CompositingMode.SourceCopy;
        sg.DrawImageUnscaled(_skyStatic!, 0, 0);
        sg.CompositingMode = CompositingMode.SourceOver;

        // ---- 雲 ----
        using (Perf.Time("weather.clouds"))
            DrawClouds(sg, k);

        // ---- 霧・雨の暗さ・雪の白み ----
        if (_fog > 0.01f)
        {
            Color fogC = VisualKit.Mix(Color.FromArgb(40, 46, 58), Color.FromArgb(216, 222, 228), _day);
            using var fogBrush = new SolidBrush(VisualKit.WithAlpha(fogC, _fog * 0.78f));
            sg.FillRectangle(fogBrush, 0, 0, w, h);
            using var fogLow = new LinearGradientBrush(
                new Rectangle(0, 0, w, h + 1),
                Color.FromArgb(0, fogC),
                VisualKit.WithAlpha(fogC, _fog * 0.5f),
                90f);
            sg.FillRectangle(fogLow, 0, 0, w, h);
        }

        float dark = VisualKit.Clamp01(_rain / 8f + _thunder * 0.3f);
        if (dark > 0.01f)
        {
            using var darkBrush = new SolidBrush(Color.FromArgb((int)(dark * 0.42f * 255f), 14, 20, 34));
            sg.FillRectangle(darkBrush, 0, 0, w, h);
        }

        if (_snow > 0.2f)
        {
            float a = VisualKit.Clamp01(_snow / 3f) * 0.30f;
            using var snowGlow = new LinearGradientBrush(
                new Rectangle(0, 0, w, h + 1),
                Color.FromArgb(0, 255, 255, 255),
                Color.FromArgb((int)(a * 255f), 235, 242, 255),
                90f);
            sg.FillRectangle(snowGlow, 0, 0, w, h);
        }

        // ---- 強い日差しのときの白飛び ----
        if (sunI > 0.6f)
        {
            float bloom = 0.06f + 0.015f * (float)Math.Sin(time * 1.3);
            using var bloomBrush = new SolidBrush(Color.FromArgb((int)(sunI * bloom * 255f), 255, 244, 214));
            sg.FillRectangle(bloomBrush, 0, 0, w, h);
        }
    }

    /// <summary>空の「ゆっくり変わる部分」（グラデーション・太陽・光の筋・月）を _skyStatic に描く。</summary>
    private void RenderSkyStatic(WeatherData wd, float hour, double time)
    {
        Graphics sg = _skyStaticG!;
        int w = _lowW;
        int h = _lowH;
        float k = h / 270f;

        GetPalette(out Color top, out Color bottom);
        sg.CompositingMode = CompositingMode.SourceCopy;
        using (var br = new LinearGradientBrush(new Rectangle(0, -1, w, h + 2), top, bottom, 90f))
            sg.FillRectangle(br, 0, 0, w, h);
        sg.CompositingMode = CompositingMode.SourceOver;

        float sr = (float)wd.SunriseHour;
        float ss = (float)wd.SunsetHour;

        // ---- 太陽 ----
        float sunI = _day
            * VisualKit.Clamp01(1f - _cloud * 1.05f)
            * (1f - _fog * 0.7f)
            * (1f - VisualKit.Clamp01(_rain / 3f))
            * (1f - VisualKit.Clamp01(_snow / 2f));

        float sunT = VisualKit.Clamp01((hour - sr) / Math.Max(0.5f, ss - sr));
        float sx = w * (0.14f + 0.76f * sunT);
        float sy = h * (0.66f - 0.50f * (float)Math.Sin(Math.PI * sunT));

        if (sunI > 0.01f)
        {
            float pulse = 1f + 0.05f * (float)Math.Sin(time * 1.7) + 0.03f * (float)Math.Sin(time * 3.1);
            Color warm = VisualKit.Mix(Color.FromArgb(255, 238, 190), Color.FromArgb(255, 140, 70), _tw);
            Color white = VisualKit.Mix(Color.FromArgb(255, 252, 238), Color.FromArgb(255, 214, 160), _tw);
            float sizeMul = 1f + _tw * 0.35f; // 朝夕は大きく赤く

            DrawGlow(sg, sx, sy, h * 1.35f * pulse, warm, 0.50f * sunI);
            DrawGlow(sg, sx, sy, h * 0.62f * pulse, warm, 0.80f * sunI);
            DrawGlow(sg, sx, sy, h * 0.27f * sizeMul * pulse, white, 0.95f * sunI);
            DrawGlow(sg, sx, sy, h * 0.10f * sizeMul, Color.White, sunI);

            // 光の筋（ゆっくり回りながらゆらぐ）
            if (sunI > 0.3f)
            {
                using var rayBrush = new SolidBrush(Color.White);
                const int rays = 14;
                float len = h * 1.5f;
                for (int i = 0; i < rays; i++)
                {
                    float ang = (float)(time * 0.035 + i * Math.PI * 2 / rays);
                    float half = 0.030f + 0.018f * (i % 3);
                    float a = (0.075f + 0.05f * (float)Math.Sin(time * 0.9 + i * 1.7)) * sunI;
                    rayBrush.Color = VisualKit.WithAlpha(warm, VisualKit.Clamp01(a));
                    var pts = new[]
                    {
                        new PointF(sx, sy),
                        new PointF(sx + (float)Math.Cos(ang - half) * len, sy + (float)Math.Sin(ang - half) * len),
                        new PointF(sx + (float)Math.Cos(ang + half) * len, sy + (float)Math.Sin(ang + half) * len)
                    };
                    sg.FillPolygon(rayBrush, pts);
                }

                // レンズフレア（太陽と画面中央を結ぶ線上の淡い光）
                float cx0 = w * 0.5f;
                float cy0 = h * 0.5f;
                float[] ts = { 0.45f, 0.85f, 1.30f, 1.75f };
                float[] rs = { 0.05f, 0.09f, 0.04f, 0.07f };
                for (int i = 0; i < ts.Length; i++)
                {
                    float fx = sx + (cx0 - sx) * ts[i];
                    float fy = sy + (cy0 - sy) * ts[i];
                    Color fc = VisualKit.FromHsv(30 + i * 55, 0.45f, 1f);
                    DrawGlow(sg, fx, fy, h * rs[i], fc, 0.22f * sunI);
                }
            }
        }

        // ---- 月 ----
        _moonI = (1f - _day)
            * VisualKit.Clamp01(1f - _cloud * 0.95f)
            * (1f - _fog * 0.6f)
            * (1f - VisualKit.Clamp01(_rain / 4f));
        float nightLen = Math.Max(1f, 24f - (ss - sr));
        float since = hour >= ss ? hour - ss : hour + 24f - ss;
        float moonT = VisualKit.Clamp01(since / nightLen);
        _moonX = w * (0.14f + 0.76f * moonT);
        _moonY = h * (0.62f - 0.46f * (float)Math.Sin(Math.PI * moonT));
        if (_moonI > 0.01f)
        {
            Color moonTint = Color.FromArgb(190, 212, 255);
            DrawGlow(sg, _moonX, _moonY, h * 0.60f, moonTint, 0.30f * _moonI);
            DrawGlow(sg, _moonX, _moonY, h * 0.20f, moonTint, 0.55f * _moonI);
        }

        _sunI = sunI;
    }

    private void DrawClouds(Graphics sg, float k)
    {
        float dark = VisualKit.Clamp01(_rain / 6f + _thunder * 0.35f + Math.Max(0f, _cloud - 0.7f) * 0.6f);
        float shade = VisualKit.Lerp(1f, 0.46f, dark);

        Color dayC = VisualKit.Scale(Color.White, shade);
        Color twC = VisualKit.Scale(Color.FromArgb(255, 196, 160), VisualKit.Lerp(1f, 0.6f, dark));
        Color nightC = VisualKit.Scale(Color.FromArgb(78, 92, 130), 1f - dark * 0.4f);
        Color tint = VisualKit.Mix(nightC, dayC, _day);
        tint = VisualKit.Mix(tint, twC, _tw * 0.65f);

        float master = VisualKit.Lerp(0.55f, 1f, _cloud);

        foreach (Cloud c in _clouds)
        {
            float w = 256f * c.Scale * k;
            float h = 128f * c.Scale * k;
            float bob = (float)Math.Sin(c.Phase + c.X * 0.01f) * 1.5f * k;
            float alpha = c.Wisp ? c.Alpha : c.Alpha * master;

            ImageAttributes attrs = VisualKit.TintShared(tint, alpha); // 雲ごとに作らず使い回す（Dispose しない）
            VisualKit.DrawSprite(sg, _cloudSprites[c.Sprite], c.X, c.Y + bob, w, h, attrs);
        }
    }

    // --------------------------------------------------------
    // 実解像度のレイヤー
    // --------------------------------------------------------

    private void DrawStars(Graphics g, double time)
    {
        float vis = (1f - _day) * (float)Math.Pow(Math.Max(0f, 1f - _cloud), 1.5) * (1f - _fog);
        if (vis < 0.02f)
            return;

        float W = _size.Width;
        float H = _size.Height;
        float s = Math.Max(0.8f, H / 1080f);

        using var brush = new SolidBrush(Color.White);
        for (int i = 0; i < StarCount; i++)
        {
            float tw = 0.55f + 0.45f * (float)Math.Sin(time * _sw[i] + _sp[i]);
            float a = vis * tw * _sa[i];
            if (a < 0.02f)
                continue;

            brush.Color = Color.FromArgb((int)(a * 255f), 235, 240, 255);
            float size = _ss[i] * s;
            g.FillEllipse(brush, _sx[i] * W, _sy[i] * H * 0.72f, size, size);
        }
    }

    private void DrawMoon(Graphics g)
    {
        if (_moonI < 0.02f)
            return;

        float px = _moonX / _lowW * _size.Width;
        float py = _moonY / _lowH * _size.Height;
        float r = _size.Height * 0.045f;

        using (var disc = new SolidBrush(Color.FromArgb((int)(_moonI * 240f), 236, 242, 255)))
            g.FillEllipse(disc, px - r, py - r, r * 2f, r * 2f);

        using var crater = new SolidBrush(Color.FromArgb((int)(_moonI * 46f), 120, 135, 170));
        g.FillEllipse(crater, px - r * 0.45f, py - r * 0.35f, r * 0.50f, r * 0.50f);
        g.FillEllipse(crater, px + r * 0.12f, py + r * 0.18f, r * 0.62f, r * 0.62f);
        g.FillEllipse(crater, px - r * 0.18f, py + r * 0.40f, r * 0.30f, r * 0.30f);
    }

    private void DrawRain(Graphics g, float dt, double time)
    {
        float W = _size.Width;
        float H = _size.Height;
        float s = Math.Max(0.8f, H / 1080f);
        // 雨粒の数は画面の面積に比例させず、面積の平方根に比例させる（大きい画面ほど 1 本が太く長いので、見た目の密度は保てる）。
        float areaScale = (float)Math.Sqrt(W * H / (1920f * 1080f));

        int target = _rain < 0.05f
            ? 0
            : (int)Math.Min(MaxDrops, (80f + _rain * 95f) * areaScale);
        float diff = target - _dropCount;
        _dropCount += Math.Clamp(diff, -700f * dt, 700f * dt);
        int n = Math.Clamp((int)_dropCount, 0, MaxDrops);
        if (n <= 0)
            return;

        float slant = Math.Clamp(_wind / 55f, 0f, 0.45f) * (1f + 0.2f * (float)Math.Sin(time * 0.6));
        float speedMul = 0.85f + Math.Min(_rain, 25f) / 45f;
        float alphaMul = Math.Clamp(0.65f + _rain / 14f, 0.65f, 1f);
        float night = 1f - _day * 0.35f;

        int[] baseAlpha = RainAlpha;
        float[] width = RainWidth;

        // ペンは使い回す（毎フレーム 4 本作って捨てない）。色と太さだけ書き換える。
        for (int b = 0; b < 4; b++)
        {
            Pen pen = _rainPens[b] ??= new Pen(Color.White, 1f);
            pen.Color = Color.FromArgb((int)(baseAlpha[b] * alphaMul * night), 205, 225, 255);
            pen.Width = width[b] * s;
        }

        try
        {
            // 1) 位置の更新（描画とは分ける）
            for (int i = 0; i < n; i++)
            {
                float v = _dv[i] * speedMul * dt;
                _dy[i] += v;
                _dx[i] += v * slant;

                if (_dy[i] - _dl[i] > H || _dx[i] > W * 1.2f)
                {
                    float depth = 0.45f + 0.55f * (float)_rnd.NextDouble();
                    InitDrop(i, depth, s, false);
                    if (slant > 0.05f)
                        _dx[i] -= H * slant * 0.6f; // 風で流される分、左寄りから降らせる
                }
            }

            // 2) 太さごとにまとめて描く（GDI+ の描画モードの切り替えを 1 フレームに 1 回にする）。
            // 線の描画は GDI+ の中でも特に高い（アンチエイリアス付きで 1 本あたり数 µs）。
            // 細くて薄い雨（バケット 0〜2）は、アンチエイリアスなしでも動いている限り見分けがつかないので、
            // いちばん手前の太い雨（3）だけアンチエイリアスにする。
            for (int b = 0; b < 4; b++)
            {
                g.SmoothingMode = b >= 3 ? SmoothingMode.AntiAlias : SmoothingMode.HighSpeed;
                Pen pen = _rainPens[b]!;
                for (int i = 0; i < n; i++)
                {
                    if (_db[i] != b)
                        continue;
                    g.DrawLine(
                        pen,
                        _dx[i], _dy[i],
                        _dx[i] - slant * _dl[i], _dy[i] - _dl[i]);
                }
            }
        }
        finally
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; // 後続（波紋など）のために戻す
        }
    }

    private static readonly int[] RainAlpha = { 70, 100, 135, 175 };
    private static readonly float[] RainWidth = { 1.0f, 1.2f, 1.5f, 1.9f };
    private readonly Pen?[] _rainPens = new Pen?[4];

    private void DrawRipples(Graphics g, float dt)
    {
        float W = _size.Width;
        float H = _size.Height;
        float s = Math.Max(0.8f, H / 1080f);

        if (_rain > 0.15f)
        {
            _rippleAcc += Math.Min(70f, _rain * 6f + 2f) * dt;
            while (_rippleAcc >= 1f)
            {
                _rippleAcc -= 1f;
                for (int i = 0; i < MaxRipples; i++)
                {
                    if (_ripples[i].On)
                        continue;
                    float yy = 0.90f + 0.095f * (float)_rnd.NextDouble();
                    float persp = 0.5f + 0.5f * (yy - 0.90f) / 0.095f;
                    _ripples[i] = new Ripple
                    {
                        On = true,
                        X = (float)_rnd.NextDouble() * W,
                        Y = yy * H,
                        Age = 0f,
                        Life = 0.7f + 0.7f * (float)_rnd.NextDouble(),
                        MaxR = (10f + 26f * (float)_rnd.NextDouble()) * s * persp
                    };
                    break;
                }
            }
        }

        using var pen = new Pen(Color.White, Math.Max(1f, 1.2f * s));
        for (int i = 0; i < MaxRipples; i++)
        {
            if (!_ripples[i].On)
                continue;

            _ripples[i].Age += dt;
            if (_ripples[i].Age >= _ripples[i].Life)
            {
                _ripples[i].On = false;
                continue;
            }

            float t = _ripples[i].Age / _ripples[i].Life;
            float r = _ripples[i].MaxR * t;
            float a = (1f - t) * (1f - t) * 0.5f;
            pen.Color = Color.FromArgb((int)(a * 255f), 210, 228, 255);
            g.DrawEllipse(pen, _ripples[i].X - r, _ripples[i].Y - r * 0.3f, r * 2f, r * 0.6f);
        }
    }

    private void DrawSnow(Graphics g, float dt, double time)
    {
        float W = _size.Width;
        float H = _size.Height;
        float s = Math.Max(0.8f, H / 1080f);
        float areaScale = W * H / (1920f * 1080f);

        int target = _snow < 0.05f
            ? 0
            : (int)Math.Min(MaxFlakes, (70f + _snow * 160f) * areaScale);
        float diff = target - _flakeCount;
        _flakeCount += Math.Clamp(diff, -300f * dt, 300f * dt);
        int n = Math.Clamp((int)_flakeCount, 0, MaxFlakes);
        if (n <= 0)
            return;

        float drift = _wind * 0.6f * s;
        using var brush = new SolidBrush(Color.White);
        for (int i = 0; i < n; i++)
        {
            _fy[i] += _fv[i] * dt;
            _fx[i] += ((float)Math.Sin(time * 0.8 + _fp[i]) * 22f * s + drift) * dt;

            if (_fy[i] > H + 8f)
            {
                _fy[i] = -8f;
                _fx[i] = (float)_rnd.NextDouble() * W;
            }
            if (_fx[i] > W + 8f)
                _fx[i] -= W + 16f;
            else if (_fx[i] < -8f)
                _fx[i] += W + 16f;

            float r = _fr[i];
            brush.Color = Color.FromArgb((int)(Math.Min(1f, 0.45f + r / (4f * s)) * 215f), 255, 255, 255);
            g.FillEllipse(brush, _fx[i] - r, _fy[i] - r, r * 2f, r * 2f);
        }
    }

    private static float BoltBrightness(float age)
    {
        if (age < 0.07f) return 1f;
        if (age < 0.12f) return 0.25f;
        if (age < 0.20f) return 0.85f;
        return (float)Math.Exp(-(age - 0.20f) * 7f);
    }

    private void StartBolt()
    {
        float W = _size.Width;
        float H = _size.Height;
        float x = W * (0.2f + 0.6f * (float)_rnd.NextDouble());
        float endY = H * (0.45f + 0.30f * (float)_rnd.NextDouble());
        float step = H * 0.04f;

        var pts = new List<PointF> { new PointF(x, 0f) };
        float y = 0f;
        while (y < endY)
        {
            y += step * (0.6f + 0.8f * (float)_rnd.NextDouble());
            x += (float)(_rnd.NextDouble() - 0.5) * H * 0.07f;
            pts.Add(new PointF(x, y));
        }

        _boltPts = pts.ToArray();
        _boltAge = 0f;
    }

    private void DrawLightning(Graphics g, float dt)
    {
        if (_thunder > 0.5f)
        {
            _nextBolt -= dt;
            if (_nextBolt <= 0f)
            {
                StartBolt();
                _nextBolt = 2.5f + (float)_rnd.NextDouble() * 9f;
            }
        }

        if (_boltAge > 1.5f)
            return;

        _boltAge += dt;
        float f = BoltBrightness(_boltAge);
        if (f < 0.01f)
            return;

        float s = Math.Max(0.8f, _size.Height / 1080f);

        using (var flash = new SolidBrush(Color.FromArgb((int)(f * 0.50f * 255f), 190, 208, 255)))
            g.FillRectangle(flash, 0, 0, _size.Width, _size.Height);

        if (_boltAge < 0.25f && _boltPts != null && _boltPts.Length > 1)
        {
            using var wide = new Pen(Color.FromArgb((int)(f * 60f), 170, 190, 255), 16f * s) { LineJoin = LineJoin.Round };
            using var mid = new Pen(Color.FromArgb((int)(f * 140f), 190, 210, 255), 6f * s) { LineJoin = LineJoin.Round };
            using var core = new Pen(Color.FromArgb((int)(f * 255f), 255, 255, 255), 2.2f * s) { LineJoin = LineJoin.Round };
            g.DrawLines(wide, _boltPts);
            g.DrawLines(mid, _boltPts);
            g.DrawLines(core, _boltPts);
        }
    }

    // --------------------------------------------------------
    // テキスト（内容が変わる／分が変わったときだけ描き直す）
    // --------------------------------------------------------

    private void DrawTextLayer(Graphics g, WeatherData wd)
    {
        DateTime now = DateTime.Now;
        int stamp = now.Hour * 60 + now.Minute;
        if (_textLayer == null || !ReferenceEquals(_textData, wd) || stamp != _textStamp)
        {
            RebuildText(wd, now);
            _textData = wd;
            _textStamp = stamp;
        }

        // 文字の絵は「画面の左 62% × 全高」と大きいが、実際に文字があるのは一部だけ。
        // 全面を毎回アルファ合成すると無駄に重いので、文字がある範囲（_textRects）だけ合成する。
        g.CompositingMode = CompositingMode.SourceOver;
        foreach (Rectangle r in _textRects)
            g.DrawImage(_textLayer!, r, r.X, r.Y, r.Width, r.Height, GraphicsUnit.Pixel);
    }

    private static string Deg(double v)
    {
        if (double.IsNaN(v))
            return "--°";
        int t = (int)Math.Round(v);
        return t.ToString(CultureInfo.InvariantCulture) + "°";
    }

    private void RebuildText(WeatherData wd, DateTime now)
    {
        float W = _size.Width;
        float H = _size.Height;

        _textLayer?.Dispose();
        _textLayer = new Bitmap((int)(W * 0.62f), (int)H, PixelFormat.Format32bppPArgb);

        using Graphics tg = Graphics.FromImage(_textLayer);
        tg.Clear(Color.Transparent);
        tg.SmoothingMode = SmoothingMode.AntiAlias;
        tg.TextRenderingHint = TextRenderingHint.AntiAlias;

        using var sf = new StringFormat(StringFormat.GenericTypographic);
        sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;

        using Font placeFont = Fonts.Japanese(H * 0.027f, FontStyle.Bold);
        using Font tempFont = Fonts.Latin(H * 0.21f, FontStyle.Bold);
        using Font labelFont = Fonts.Japanese(H * 0.062f, FontStyle.Bold);
        using Font detailFont = Fonts.Japanese(H * 0.0225f, FontStyle.Regular);
        using Font smallFont = Fonts.Japanese(H * 0.0145f, FontStyle.Regular);

        float x = W * 0.06f;
        float shadow = Math.Max(1.5f, H * 0.003f);

        // 文字が実際にある範囲（影の分の余白つき）。メインの文字ブロックと、画面下のフッターに分けて持つ。
        Rectangle mainRect = Rectangle.Empty;
        Rectangle footerRect = Rectangle.Empty;

        void Draw(string text, Font font, float y, int alpha, float shadowK = 1f)
        {
            using var sb = new SolidBrush(Color.FromArgb((int)(120 * alpha / 255f), 0, 0, 0));
            using var sb2 = new SolidBrush(Color.FromArgb((int)(50 * alpha / 255f), 0, 0, 0));
            using var tb = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255));
            tg.DrawString(text, font, sb2, x + shadow * 2.4f * shadowK, y + shadow * 2.4f * shadowK, sf);
            tg.DrawString(text, font, sb, x + shadow * shadowK, y + shadow * shadowK, sf);
            tg.DrawString(text, font, tb, x, y, sf);

            SizeF measured = tg.MeasureString(text, font, PointF.Empty, sf);
            float pad = shadow * 2.4f * shadowK + 6f;
            Rectangle r = Rectangle.Ceiling(new RectangleF(x - 6f, y - 6f, measured.Width + pad + 6f, measured.Height + pad + 6f));
            if (y > H * 0.9f)
                footerRect = footerRect.IsEmpty ? r : Rectangle.Union(footerRect, r);
            else
                mainRect = mainRect.IsEmpty ? r : Rectangle.Union(mainRect, r);
        }

        string[] weekdays = { "日", "月", "火", "水", "木", "金", "土" };
        string date = now.ToString("M月d日", CultureInfo.InvariantCulture) + "(" + weekdays[(int)now.DayOfWeek] + ")";

        float y0 = H * 0.085f;
        Draw($"{_place}　{date}", placeFont, y0, 235);

        float y1 = y0 + placeFont.Height + H * 0.004f;
        Draw(wd.IsPlaceholder ? "--°" : Deg(wd.TempC), tempFont, y1, 250, 2f);

        float y2 = y1 + tempFont.Height * 0.92f;
        Draw(wd.IsPlaceholder ? "天気を取得中…" : wd.Label, labelFont, y2, 245);

        if (!wd.IsPlaceholder)
        {
            float y3 = y2 + labelFont.Height + H * 0.012f;
            float lh = detailFont.Height * 1.18f;

            Draw($"体感 {Deg(wd.ApparentC)}　湿度 {wd.HumidityPct.ToString("0", CultureInfo.InvariantCulture)}%", detailFont, y3, 220);

            string hiLo = $"最高 {Deg(wd.TodayMax)}　最低 {Deg(wd.TodayMin)}";
            if (wd.PrecipProbMax >= 0)
                hiLo += $"　降水確率 {wd.PrecipProbMax}%";
            Draw(hiLo, detailFont, y3 + lh, 220);

            Draw(
                $"風 {wd.WindDirLabel} {wd.WindMs.ToString("0.0", CultureInfo.InvariantCulture)} m/s"
                + $"　降水 {wd.PrecipMm.ToString("0.0", CultureInfo.InvariantCulture)} mm/h",
                detailFont, y3 + lh * 2f, 220);
        }

        string foot = wd.PreviewName != null
            ? $"プレビュー：{wd.PreviewName}"
            : wd.IsPlaceholder ? "" : $"Open-Meteo　{wd.FetchedAt:HH:mm} 更新";
        if (foot.Length > 0)
            Draw(foot, smallFont, H * 0.935f, 150, 0.7f);

        var layerBounds = new Rectangle(0, 0, _textLayer.Width, _textLayer.Height);
        var rects = new List<Rectangle>();
        if (!mainRect.IsEmpty)
            rects.Add(Rectangle.Intersect(mainRect, layerBounds));
        if (!footerRect.IsEmpty)
            rects.Add(Rectangle.Intersect(footerRect, layerBounds));
        _textRects = rects.Where(r => !r.IsEmpty).ToArray();
    }

    public void Dispose()
    {
        _skyG?.Dispose();
        _sky?.Dispose();
        _skyStaticG?.Dispose();
        _skyStatic?.Dispose();
        _baseG?.Dispose();
        _base?.Dispose();
        _wrapAttrs.Dispose();
        _glow.Dispose();
        foreach (Bitmap b in _cloudSprites)
            b.Dispose();
        _textLayer?.Dispose();
        foreach (Pen? p in _rainPens)
            p?.Dispose();
    }
}