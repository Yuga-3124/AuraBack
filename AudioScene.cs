using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

// ============================================================
// オーディオ壁紙（モニター3）
//
//   ・背景：時刻に合わせて色が変わる「ぼかしグラデーション」（朝焼け→昼→夕焼け→夜）
//   ・時計：音が出ていないときは画面中央に大きく表示
//   ・音が出ると：時計が左上へ小さく移動し、スペクトラム（バー）と
//                 曲情報パネル（ジャケット・曲名・アーティスト・アルバム）がフェードイン
//   ・バーの光はぼかし（低解像度で描いて拡大）、低音で背景が脈打つ
//
// 【v6 の方針】見た目（見ていて楽しい・おしゃれ）を最優先、低負荷は 2 番目。
//   見た目が変わらない軽量化だけを残してある：
//   1. 時計だけのとき、背景を毎フレーム作り直していたバグを直し、変化のないフレームは描画・転送ごと省く（NeedsRedraw）。
//      漂いは 1 秒ごとに描き直すので、動きの滑らかさは変わらない。
//   2. 時計だけの状態が 20 秒続いたら背景を 1/3 で描く（なめらかなグラデーションなので見分けがつかない）。
//   3. 背景の漂いの位相は実時間で進める（描画が間引かれても速さが狂わない）。
//   4. Brush / Pen / ImageAttributes を使い回し、Math.Pow は表引きにする（毎フレームの new・計算をなくす）。
//   5. 計測名を「clock.*」「audio.*」に分けた。
//   バーは 96 本・光 2 重・反射 3 段・ピークの光つき。fps は設定値のまま、背景の脈打ちは 20 回/秒。
// ============================================================

internal sealed class AmbientAudioScene : ILiveScene
{
    // バーの本数。見た目を優先して 96 本（軽くしたいときは 64 や 48 にできる）。
    private const int Bands = 96;

    private enum Mode { Auto, Spectrum, Clock }

    private readonly Mode _mode;
    private readonly LoopbackAudio? _audio;
    private readonly SpectrumAnalyzer _an = new SpectrumAnalyzer(Bands);
    private readonly float[] _samples = new float[SpectrumAnalyzer.FftSize];
    private readonly Bitmap _glowSprite;

    // 計測の名前（clock と audio で分ける）
    private readonly string _kAnalyze;
    private readonly string _kBg;
    private readonly string _kDrift;
    private readonly string _kUpscale;
    private readonly string _kCopy;
    private readonly string _kBars;
    private readonly string _kOverlay;

    // 音が出ているときの「小さい時計」（縮小・半透明を済ませた絵）。1 分に 1 回だけ作る。
    private Bitmap? _clockSmall;

    // 音が出ていない時間（秒）。しばらく無音なら FFT を止める。
    private float _quietFor;

    // ---- 描く解像度 ----
    // _size     = ぼかし系（1 面目）を描く大きさ。縮小しているときは画面より小さい
    // _fullSize = 実際の画面の大きさ。時計・曲情報パネルなど（2 面目）はこちらで描く
    private Size _fullSize = Size.Empty;
    private float _k = 1f;      // _fullSize.Height / _size.Height（縮小率）
    private float _vis;         // 直近の「スペクトラムの見え具合」(0..1)。2 面目が参照する
    private double _phase;      // 背景のゆっくりした漂いの位相。アイドル中は遅く進む
    private double _idleSince = double.NaN;  // 時計だけの状態になった時刻（音楽表示中は NaN）
    private double _phaseTime = double.NaN; // 位相を最後に進めた時刻（描画が間引かれても実時間で進めるため）

    // FFT を回す間隔の管理（描画フレームごとには回さない）
    private float _fftAcc;

    // ---- 曲情報パネル（旧スペクトログラムの場所）----
    private readonly bool _showTrackInfo;
    private NowPlayingInfo? _panelInfo;                         // 直近のフレームで見た曲情報（2 面目が参照する）
    private Bitmap? _panelBmp;                                  // 描画済みの内容（ジャケット・文字）。実解像度・透明背景
    private Rectangle[] _panelRects = Array.Empty<Rectangle>(); // 内容がある範囲（ここだけ合成する）
    private Size _panelFor = Size.Empty;
    private string? _panelKey;                                  // いま表示している曲（変わったらフェードインし直す）
    private bool _panelPlaying;
    private bool _panelDirty = true;
    private float _panelAlpha;                                  // 0..1

    // 曲が変わったときのクロスフェード（SMTC 壁紙の切り替えと同じ：古い内容が消えながら、新しい内容が現れる）
    private Bitmap? _panelOldBmp;                               // 切り替え前の内容（フェードアウト側）
    private Rectangle[] _panelOldRects = Array.Empty<Rectangle>();
    private bool _swapping;
    private float _swapT;                                       // 0..1（時間の進み。濃さには余弦のイーズをかける）
    private float _swapDur = 0.9f;                              // 切り替えにかける秒数
    private const float TrackSwapSec = 0.9f;                    // 曲が変わったとき
    private const float PlaySwapSec = 0.4f;                     // 再生 ⇔ 一時停止（ジャケットの暗さが変わるだけなので短く）

    // バッファ
    private Size _size = Size.Empty;
    private Bitmap? _bgLow;
    private Graphics? _bgLowG;
    private Bitmap? _bgDrift;                       // 色のにじみ（グラデーション＋漂う 4 つの光）だけを描いた低解像度の絵
    private Graphics? _bgDriftG;
    private double _bgDriftBuilt = double.NegativeInfinity;
    private Bitmap? _bg;
    private double _bgBuilt = double.NegativeInfinity;
    private Bitmap? _fxLow;
    private Graphics? _fxLowG;
    private Bitmap? _clockBmp;
    private int _clockStamp = -1;

    // 使い回す描画道具（毎フレーム new しない）
    private SolidBrush? _barBrush;
    private Pen? _barLine;
    private SolidBrush? _plateFill;
    private Pen? _plateEdge;
    private GraphicsPath? _platePath;
    private Size _platePathFor = Size.Empty;
    private Bitmap? _measureBmp;                    // 文字の大きさを測るためだけの 1×1 の絵（1 分に 1 回の時計作成で使う）
    private Graphics? _measureG;

    // 状態
    private float _act;                 // 0=時計だけ / 1=スペクトラム
    private double _lastLoud = double.NegativeInfinity;

    public AmbientAudioScene(string mode, double gainDb, bool showTrackInfo = true)
    {
        _showTrackInfo = showTrackInfo;
        switch ((mode ?? "auto").ToLowerInvariant())
        {
            case "spectrum": _mode = Mode.Spectrum; break;
            case "clock": _mode = Mode.Clock; break;
            default: _mode = Mode.Auto; break;
        }

        string tag = _mode == Mode.Clock ? "clock" : "audio";
        _kAnalyze = tag + ".analyze";
        _kBg = tag + ".bg";
        _kDrift = tag + ".drift";
        _kUpscale = tag + ".upscale";
        _kCopy = tag + ".copy";
        _kBars = tag + ".bars";
        _kOverlay = tag + ".overlay";

        _an.GainDb = (float)gainDb;
        _glowSprite = VisualKit.CreateGlowSprite(256);

        if (_mode != Mode.Clock)
        {
            try
            {
                _audio = new LoopbackAudio();
                _audio.Start();
            }
            catch (Exception ex)
            {
                AppLog.Write($"オーディオ取り込みの初期化に失敗（時計のみ表示します）: {ex.Message}");
                _audio = null;
            }
        }

        if (_mode == Mode.Spectrum)
            _act = 1f;
    }

    public void SetPaused(bool paused) => _audio?.SetActive(!paused);

    // --------------------------------------------------------
    // 「いま何 fps 必要か」「描き直す必要があるか」
    // --------------------------------------------------------

    private const int IdleFps = 2;          // 時計だけのとき（様子を見に来る頻度。実際に描くのは NeedsRedraw が true のときだけ）
    private const int SilentFps = 4;        // スペクトラム表示中の無音（同上）
    private const int SpectrumMaxFps = 120; // 音楽表示中は設定の fps をそのまま使う（見た目優先。実質的に上限なし）
    private const float QuietPeak = 0.005f; // これ以下の振幅は「無音」とみなす（約 -46 dBFS）
    private const int IdleDivisor = 3;      // 時計だけのときの縮小率の下限（背景はなめらかなグラデーションだけなので 1/4 で見分けがつかない）
    private const double IdleDivisorAfterSec = 20.0; // 時計だけの状態がこの秒数続いてから 1/4 にする（短い無音で作業面を作り直してカクつかないように）

    /// <summary>時計だけ／無音のとき、背景の漂いを描き直す間隔（秒）。この間は前回の絵がそのまま残る。</summary>
    private const double StillRedrawSec = 1.0;

    /// <summary>音楽表示中の背景（暗幕・低音の光）の再生成間隔（秒）。12 回/秒 → 8 回/秒。</summary>
    private const double ActiveBgSec = 1.0 / 20.0; // 低音の光をバーに遅れず追従させる（元は 12 回/秒。見た目優先で 20 回/秒）

    /// <summary>音楽表示中の「色のにじみ（漂う光）」の描き直し間隔（秒）。0.45 → 0.8。</summary>
    private const double ActiveDriftSec = 0.45;

    /// <summary>FFT を回す最短の間隔（秒）。fps が 25 以下なら毎フレーム回る。それより速く描いても FFT は 25Hz まで。</summary>
    private const float FftMinInterval = 0f;

    /// <summary>時計だけのときの漂いの速さ（位相/秒）。音楽表示中は 1.0 に近づく。以前は 0.25。</summary>
    private const double IdlePhaseSpeed = 0.25;

    /// <summary>いま実際に音が出ているか（振幅で判断。無音データを流し続けるアプリでも「無音」と判定できる）。</summary>
    private bool SoundNow() =>
        _audio != null && _mode != Mode.Clock && _audio.RecentPeak(1024) > QuietPeak;

    /// <summary>_act（0=時計 / 1=スペクトラム）が向かう先。</summary>
    private float ActTarget(double time)
    {
        if (_mode == Mode.Clock || _audio == null)
            return 0f;
        return _mode == Mode.Spectrum ? 1f : (time - _lastLoud < 6.0 ? 1f : 0f);
    }

    /// <summary>
    /// 見た目が「止まっている」状態か。次のどれかがあれば止まっていない：
    ///   ・時計 ⇔ スペクトラムの切り替わり中（またはその時刻が来た）
    ///   ・バーがまだ下がっている途中（無音になってから 3 秒以内）
    ///   ・曲情報パネルのフェード中、または曲・再生状態が変わった
    /// 止まっているときは、背景の漂いと時計の分の更新だけ描き直せばよい。
    /// </summary>
    private bool Settled(double time)
    {
        if (_swapping)
            return false; // 曲の切り替わり（クロスフェード）の最中

        if (Math.Abs(_act - ActTarget(time)) > 0.003f)
            return false;
        if (_act > 0.003f && _quietFor < 3f)
            return false;

        // 曲情報：スペクトラムが見えていない（時計だけ）間は、見に行かない
        if (_showTrackInfo && (_vis > 0.01f || _panelAlpha > 0.003f))
        {
            NowPlayingInfo? info = NowPlayingBoard.Current;
            float panelTarget = info != null && _vis > 0.01f ? 1f : 0f;
            if (Math.Abs(_panelAlpha - panelTarget) > 0.003f)
                return false;
            if (info != null && _vis > 0.01f
                && (!string.Equals(info.Key, _panelKey, StringComparison.Ordinal) || info.Playing != _panelPlaying))
                return false;
        }

        return true;
    }

    /// <summary>
    /// いま必要な fps。
    ///
    /// 【なぜ下げられるか】
    ///   ・時計だけの間に動くのは「背景のにじみの漂い」と「1分ごとの時計の更新」だけ。
    ///     漂いは毎秒数 px なので、数秒に 1 回描き直せば見分けがつかない。
    ///   ・「常にスペクトラム」でも、無音ならバーは 0 のまま動かない。
    ///   ここで返す fps は「様子を見に来る頻度」で、実際に描くかどうかは NeedsRedraw が決める。
    ///
    /// 【反応の速さ】
    ///   低 fps で待っている間も LiveWindow が 0.1〜0.2 秒ごとにここを呼ぶので、
    ///   音が鳴り始めたら（RecentPeak で検知）約 0.2 秒以内に通常の速さに戻る。
    ///
    /// 【v6】音楽表示中の上限を 20fps にした。切り替えのフェード中も SilentFps に落とさない（以前はカクついた）。
    /// </summary>
    public int GetDesiredFps(int configuredFps)
    {
        if (!SoundNow() && Settled(AppClock.Seconds))
            return Math.Min(configuredFps, _act < 0.003f ? IdleFps : SilentFps);

        return Math.Min(configuredFps, SpectrumMaxFps);
    }

    /// <summary>
    /// 前回描いた絵から見た目が変わるか（LiveWindow が描画の直前に呼ぶ）。false なら描画も転送も省かれる。
    ///   ・初回・サイズ変更の直後は描く
    ///   ・音が出ている／切り替わり中／バーが動いている間は描く
    ///   ・止まっているときは、「時計の分が変わった」か「背景の漂いを描き直す時刻」だけ描く
    /// </summary>
    public bool NeedsRedraw(double time)
    {
        if (_bg == null || _size.IsEmpty || _fullSize.IsEmpty || double.IsNegativeInfinity(_bgBuilt))
            return true;

        if (SoundNow() || !Settled(time))
            return true;

        DateTime now = DateTime.Now;
        if (now.Hour * 60 + now.Minute != _clockStamp)
            return true;

        return time - _bgBuilt >= StillRedrawSec;
    }

    /// <summary>
    /// 時計だけ（なめらかなグラデーションの背景だけ）のあいだは、最初から荒く（1/4）描いてよい。
    /// _act が 0 に落ち着いてから返す（音が鳴り始めたらすぐ 1 に戻る）。
    /// </summary>
    public int MinAutoDivisor =>
        _act < 0.003f && !double.IsNaN(_idleSince) && AppClock.Seconds - _idleSince > IdleDivisorAfterSec ? IdleDivisor : 1;

    /// <summary>時計 ⇔ スペクトラムの切り替わり中か（設定画面の状況表示に「モード切替中…」を出すため）。</summary>
    public bool IsTransitioning => _act > 0.003f && _act < 0.997f;

    /// <summary>
    /// UI の大きさの係数。「フル解像度のときの px」を「いま描いている解像度の px」に直す。
    /// （縮小して描くときも、バーの幅や角丸が画面に対して同じ比率になるように）
    /// </summary>
    private float UiScale() => Math.Max(0.8f, _fullSize.Height / 1080f) / _k;

    public void Resize(Size renderSize, Size fullSize)
    {
        _size = renderSize;
        _fullSize = fullSize;
        _k = fullSize.Height / (float)Math.Max(1, renderSize.Height);

        // 以降の「ぼかし系」の面はすべて renderSize を基準に作る（縮小しているときは小さい）。
        _bgDriftG?.Dispose();
        _bgDrift?.Dispose();
        _bgLowG?.Dispose();
        _bgLow?.Dispose();
        int bw = Math.Max(64, renderSize.Width / 8);
        int bh = Math.Max(36, renderSize.Height / 8);
        _bgLow = new Bitmap(bw, bh, PixelFormat.Format32bppPArgb);
        _bgLowG = Graphics.FromImage(_bgLow);
        _bgLowG.SmoothingMode = SmoothingMode.AntiAlias;
        _bgLowG.InterpolationMode = InterpolationMode.Bilinear;

        _bgDrift = new Bitmap(bw, bh, PixelFormat.Format32bppPArgb);
        _bgDriftG = Graphics.FromImage(_bgDrift);
        _bgDriftG.SmoothingMode = SmoothingMode.AntiAlias;
        _bgDriftG.InterpolationMode = InterpolationMode.Bilinear;
        _bgDriftBuilt = double.NegativeInfinity;

        _bg?.Dispose();
        _bg = new Bitmap(renderSize.Width, renderSize.Height, PixelFormat.Format32bppPArgb);
        _bgBuilt = double.NegativeInfinity;

        // 板の輪郭は大きさが変わったので作り直す
        _platePath?.Dispose();
        _platePath = null;
        _platePathFor = Size.Empty;

        // 時計・目盛り（2 面目）は実解像度で作り直す。
        _clockBmp?.Dispose();
        _clockBmp = null;
        _clockStamp = -1;
        _panelDirty = true;
        EndSwap(); // 解像度が変わると古い内容の大きさが合わないので、切り替えは打ち切る
    }

    /// <summary>
    /// 切り替えを始める：いま表示している内容を「古い側」に移し、新しい内容は次の DrawPanel で作る。
    /// （ビットマップは移すだけで、コピーはしない）
    /// </summary>
    private void BeginSwap(float seconds)
    {
        if (_panelBmp != null)
        {
            _panelOldBmp?.Dispose();
            _panelOldBmp = _panelBmp;
            _panelOldRects = _panelRects;
            _panelBmp = null;
            _panelRects = Array.Empty<Rectangle>();
        }

        _swapT = 0f;
        _swapDur = seconds;
        _swapping = _panelOldBmp != null;
    }

    private void EndSwap()
    {
        _panelOldBmp?.Dispose();
        _panelOldBmp = null;
        _panelOldRects = Array.Empty<Rectangle>();
        _swapping = false;
        _swapT = 0f;
    }

    // --------------------------------------------------------
    // フレーム
    // --------------------------------------------------------

    /// <summary>
    /// 1 面目：背景（脈打つ光を含む）・バー・曲情報パネルの板（縮小して描いてよいもの）。
    ///
    /// 【ここでやっている軽量化】
    ///   ・全画面を触る処理（背景のコピー）は、縮小した面（renderSize）の上で行う。
    ///     縦横 1/2 なら塗る面積は 1/4。バーは長方形なので、拡大しても輪郭は崩れない。
    ///   ・背景の「漂い」は _phase で進める。位相は「前回からの実時間」で進めるので、
    ///     描画が数秒に 1 回に間引かれていても速さが狂わない。時計だけのときは 0.12 の速さ。
    ///   ・背景の再生成は、スペクトラム表示中だけ 1 秒に 8 回。
    ///     時計だけのときは、この関数が呼ばれた＝NeedsRedraw が「描き直す」と答えたときなので、毎回作り直す。
    ///     （以前は「間隔 0 秒」のまま毎フレーム作り直していて、時計だけで 1 フレーム 38ms かかっていた）
    /// </summary>
    public void Render(Graphics g, Size size, double time, double dt)
    {
        if (_bg == null || _size != size)
            Resize(size, _fullSize.IsEmpty ? size : _fullSize);

        float fdt = (float)dt;
        using (Perf.Time(_kAnalyze))
            UpdateAudio(time, fdt);

        float vis = _act * _act * (3f - 2f * _act);
        _vis = vis;

        if (_act < 0.003f)
        {
            if (double.IsNaN(_idleSince))
                _idleSince = time;
        }
        else
        {
            _idleSince = double.NaN;
        }

        UpdatePanelState(vis, fdt);

        // 漂いの位相は実時間で進める（描画が間引かれても、dt の上限で遅くならない）。
        double pdt = double.IsNaN(_phaseTime) ? 0.0 : Math.Min(time - _phaseTime, 10.0);
        _phaseTime = time;
        _phase += pdt * (IdlePhaseSpeed + (1.0 - IdlePhaseSpeed) * vis);

        double bgInterval = vis > 0.01f ? ActiveBgSec : 0.0;
        if (time - _bgBuilt >= bgInterval)
        {
            using (Perf.Time(_kBg))
                BuildBackground(time, vis);
        }

        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using (Perf.Time(_kCopy))
            g.DrawImage(_bg!, new Rectangle(0, 0, size.Width, size.Height), 0, 0, size.Width, size.Height, GraphicsUnit.Pixel);
        g.CompositingMode = CompositingMode.SourceOver;

        if (vis > 0.01f)
        {
            using (Perf.Time(_kBars))
                DrawBars(g, size, time, vis);
        }
    }

    /// <summary>
    /// 2 面目：時計と曲情報パネル（実解像度で重ねる）。
    /// 文字・ジャケットは縮小して拡大するとにじむので、ここだけ必ず実解像度で描く。
    /// どちらも「描いた絵を使い回す」だけなので軽い（時計は 1 分に 1 回、パネルは曲が変わったときだけ作り直し）。
    /// </summary>
    public void RenderOverlay(Graphics g, Size fullSize, double time, double dt)
    {
        float vis = _vis;
        using (Perf.Time(_kOverlay))
        {
            DrawPanel(g, fullSize, vis);
            DrawClock(g, fullSize, vis);
        }
    }

    private void UpdateAudio(double time, float dt)
    {
        if (_mode == Mode.Clock || _audio == null)
        {
            VisualKit.Approach(ref _act, 0f, dt, 0.7f);
            return;
        }

        // いま実際に音が出ているか。無音データを流し続けるアプリがあっても「無音」と判定できるよう、
        // データの有無ではなく振幅で見る。（RecentPeak は到着時に計算済みの値を読むだけ）
        bool flow = _audio.HasRecentData(0.30);
        bool loud = flow && _audio.RecentPeak(1024) > QuietPeak;
        if (loud)
            _quietFor = 0f;
        else
            _quietFor += dt;

        // 無音が 3 秒以上続いたら、バーはもう 0 まで落ちているので FFT は回さない。
        if (loud || _quietFor < 3f)
        {
            // FFT は最短 FftMinInterval（25Hz）の間隔でしか回さない。
            // 間引いた分は dt を足し込んで渡すので、バーの立ち上がり・減衰の速さは変わらない。
            _fftAcc += dt;
            if (_fftAcc >= FftMinInterval)
            {
                if (flow)
                    _audio.CopyLatest(_samples);
                else
                    Array.Clear(_samples, 0, _samples.Length);

                _an.Analyze(_samples, _audio.SampleRate, Math.Min(_fftAcc, 0.25f));
                _fftAcc = 0f;

                if (flow && _an.Rms > 0.002f)
                    _lastLoud = time;
            }
        }

        VisualKit.Approach(ref _act, ActTarget(time), dt, 0.7f);
    }

    // --------------------------------------------------------
    // 背景（時刻連動のぼかし）
    // --------------------------------------------------------

    private static readonly float[] KeyHours = { 0f, 5f, 6.5f, 9f, 13f, 16.5f, 18f, 19.5f, 24f };

    // 各キー：上, 下, アクセントA, アクセントB（R,G,B）
    private static readonly int[][] KeyColors =
    {
        new[] { 8, 10, 30,    24, 20, 60,     70, 60, 160,    160, 70, 170 },
        new[] { 16, 18, 52,   60, 46, 104,    90, 70, 170,    200, 90, 150 },
        new[] { 70, 70, 140,  250, 150, 110,  255, 170, 110,  220, 100, 170 },
        new[] { 60, 130, 210, 170, 215, 245,  120, 200, 255,  255, 240, 200 },
        new[] { 46, 138, 226, 190, 232, 252,  110, 210, 255,  200, 240, 255 },
        new[] { 86, 130, 200, 250, 192, 124,  255, 190, 110,  255, 120, 120 },
        new[] { 108, 70, 150, 255, 112, 84,   255, 120, 90,   190, 90, 200 },
        new[] { 30, 28, 82,   92, 52, 112,    120, 80, 200,   230, 90, 150 },
        new[] { 8, 10, 30,    24, 20, 60,     70, 60, 160,    160, 70, 170 }
    };

    private static void SkyColors(float hour, out Color top, out Color bottom, out Color accA, out Color accB)
    {
        int k = 0;
        while (k < KeyHours.Length - 2 && hour > KeyHours[k + 1])
            k++;

        float t = VisualKit.Smooth(KeyHours[k], KeyHours[k + 1], hour);
        int[] a = KeyColors[k];
        int[] b = KeyColors[k + 1];

        Color Pick(int offset) => VisualKit.Mix(
            Color.FromArgb(a[offset], a[offset + 1], a[offset + 2]),
            Color.FromArgb(b[offset], b[offset + 1], b[offset + 2]),
            t);

        top = Pick(0);
        bottom = Pick(3);
        accA = Pick(6);
        accB = Pick(9);
    }

    /// <summary>
    /// 背景（低解像度で描いて、自前の補間で拡大する）。
    ///
    /// 【実測で分かったこと】
    ///   以前は GDI+ の DrawImage（ラップ指定つき）で拡大していて、83 万ピクセルで 50ms かかっていた。
    ///   GDI+ の「色変換・ラップ指定つき」は SIMD の効かない遅い経路に落ちるため。
    ///   今は FastImage.UpscaleBilinear（整数演算＋SIMD の双一次補間）で拡大する。
    ///
    /// 【低音の脈打つ光もここに溶かし込む】
    ///   以前は「光の層」を別に作って、毎フレーム全画面へ拡大合成していた（1 フレーム約 27ms）。
    ///   光は大きくぼやけた円なので、背景と一緒に低解像度で描いて一緒に拡大すれば、全画面の合成は不要。
    ///   代わりに更新が 1 秒に 8 回になるが、低音のうねりは滑らかなので見分けがつかない。
    ///
    /// 【なぜ「二重の拡大」を残したか】（改善案 DeepSeek A-2 の検討結果）
    ///   「バーも低解像度側（_bgLow）に描いて、拡大を 1 回にまとめる」案は採用しなかった。
    ///   _bgLow は画面の 1/8 しかなく（例：96×60）、バー 1 本が 1px 未満になるので描けない。
    ///   バーは「_bg（縮小面と同じ大きさ）の上」に描く必要がある。
    ///   代わりに、拡大そのものを速く（SIMD 化）し、時計だけのときは縮小面自体を小さく（1/4）して軽くした。
    /// </summary>
    private void BuildBackground(double time, float vis)
    {
        _bgBuilt = time;

        Graphics lg = _bgLowG!;
        int w = _bgLow!.Width;
        int h = _bgLow.Height;

        // 色のにじみ（グラデーション＋漂う 4 つの光）は動きがごくゆっくりなので、たまにだけ描いて使い回す。
        //   ・音楽表示中：0.8 秒に 1 回（以前は 0.45 秒）
        //   ・時計だけ：この関数が呼ばれるのが 2.5 秒に 1 回なので、毎回描き直す
        // 毎回描くと、色変換つきの大きな円を 4 個ぶん描くことになり、それが背景の再生成のコストの半分以上を占めていた。
        double driftInterval = vis > 0.01f ? ActiveDriftSec : 0.0;
        if (_bgDrift == null || time - _bgDriftBuilt >= driftInterval)
        {
            using (Perf.Time(_kDrift))
                DrawDrift(w, h);
            _bgDriftBuilt = time;
        }

        lg.CompositingMode = CompositingMode.SourceCopy;
        lg.DrawImageUnscaled(_bgDrift!, 0, 0);
        lg.CompositingMode = CompositingMode.SourceOver;

        // 音が出ている間は暗くしてバーを際立たせる（低音ぶんだけ少し明るく脈打つ）
        float darken = 0.10f + 0.58f * vis - _an.Bass * 0.12f * vis;
        _darkBrush.Color = Color.FromArgb((int)(VisualKit.Clamp01(darken) * 255f), 4, 6, 14);
        lg.FillRectangle(_darkBrush, 0, 0, w, h);

        // 低音で脈打つ光（バーの根元あたりを中心にした大きなぼやけた円）。音楽表示が見えているときだけ。
        float bass = _an.Bass;
        float pulseAlpha = 0.55f * bass * vis + 0.08f * vis;
        if (vis > 0.01f && pulseAlpha > 0.01f)
        {
            float r = (0.30f + 0.65f * bass) * h;
            Color pulse = VisualKit.FromHsv(265f + 40f * bass + 15f * (float)Math.Sin(time * 0.07), 0.65f, 1f);
            ImageAttributes pa = VisualKit.TintShared(pulse, pulseAlpha);
            VisualKit.DrawSprite(lg, _glowSprite, w * 0.5f - r * 1.5f, h * 0.56f - r, r * 3f, r * 2f, pa);
        }

        using (Perf.Time(_kUpscale))
            FastImage.UpscaleBilinear(_bgLow, _bg!);

        // 曲情報パネルの「板」は、拡大が終わった背景の上に描く（輪郭をぼかさないため）
        DrawPanelPlate(vis);
    }

    // 暗幕用のブラシ（色だけ差し替えて使い回す）
    private readonly SolidBrush _darkBrush = new SolidBrush(Color.Black);

    /// <summary>空の色のグラデーションと、ゆっくり漂う 4 つの色のにじみを、低解像度の絵（_bgDrift）に描く。</summary>
    private void DrawDrift(int w, int h)
    {
        Graphics dg = _bgDriftG!;
        float hour = (float)DateTime.Now.TimeOfDay.TotalHours;
        SkyColors(hour, out Color top, out Color bottom, out Color accA, out Color accB);

        dg.CompositingMode = CompositingMode.SourceCopy;
        using (var br = new LinearGradientBrush(new Rectangle(0, -1, w, h + 2), top, bottom, 90f))
            dg.FillRectangle(br, 0, 0, w, h);
        dg.CompositingMode = CompositingMode.SourceOver;

        for (int i = 0; i < 4; i++)
        {
            double ang = _phase * 0.04 * (0.6 + 0.25 * i) + i * 1.7;
            float cx = w * (0.5f + 0.34f * (float)Math.Cos(ang));
            float cy = h * (0.5f + 0.30f * (float)Math.Sin(ang * 1.3 + i));
            float r = h * (0.62f + 0.15f * (float)Math.Sin(_phase * 0.1 + i));
            Color c = VisualKit.Mix(accA, accB, i / 3f);
            ImageAttributes attrs = VisualKit.TintShared(c, 0.42f); // 使い回し（Dispose しない）
            VisualKit.DrawSprite(dg, _glowSprite, cx - r, cy - r, r * 2f, r * 2f, attrs);
        }
    }

    // --------------------------------------------------------
    // 光（ぼかし）
    // --------------------------------------------------------

    // Math.Pow(level, 1.15) の表（バー 1 本ごとに毎フレーム Pow を呼ばない）。level は 0..1。
    private const int PowSteps = 1024;
    private static readonly float[] Pow115 = BuildPowTable();

    private static float[] BuildPowTable()
    {
        var table = new float[PowSteps + 1];
        for (int i = 0; i <= PowSteps; i++)
            table[i] = (float)Math.Pow(i / (double)PowSteps, 1.15);
        return table;
    }

    private static float PowLevel(float level)
    {
        int i = (int)(level * PowSteps + 0.5f);
        return Pow115[i < 0 ? 0 : (i > PowSteps ? PowSteps : i)];
    }

    // --------------------------------------------------------
    // バー
    // --------------------------------------------------------

    /// <summary>
    /// バーを描く（見た目優先。Brush / Pen は使い回し、色相の基準と Pow は表引きで安くしてあるが、描画の層は削らない）。
    ///
    ///   ・光のにじみ：太さの違う半透明の長方形を 2 枚重ねる（隣のバーと溶け合って光の帯になる）
    ///   ・反射：3 段階で薄くなっていく（水面に映ったような余韻）
    ///   ・本体：下を濃く、上を明るくした 2 層（縦のグラデーションに見える）
    ///   ・先端：白に近い明るい帯
    ///   ・ピーク：白い線と、そのまわりの淡い光
    /// </summary>
    private void DrawBars(Graphics g, Size size, double time, float vis)
    {
        float W = size.Width;
        float H = size.Height;
        float s = UiScale();

        float L = W * 0.06f;
        float step = (W * 0.88f) / Bands;
        float bw = step * 0.70f;
        float baseY = H * 0.56f;
        float maxH = H * 0.40f;
        float bass = _an.Bass;

        g.SmoothingMode = SmoothingMode.None;
        g.CompositingQuality = CompositingQuality.HighSpeed;

        SolidBrush brush = _barBrush ??= new SolidBrush(Color.White);

        float hueBase = 195f + 18f * (float)Math.Sin(time * 0.05) + bass * 20f;
        float hueSpan = 150f / (Bands - 1);

        for (int i = 0; i < Bands; i++)
        {
            float x = L + step * i;
            float level = _an.Levels[i];
            float hgt = Math.Max(2f * s, PowLevel(level) * maxH);
            float hue = hueBase + hueSpan * i;

            // 光のにじみ（2 重）
            if (hgt > 3f * s)
            {
                brush.Color = VisualKit.FromHsv(hue, 0.70f, 1f, (int)(24 * vis));
                g.FillRectangle(brush, x - 7f * s, baseY - hgt - 6f * s, bw + 14f * s, hgt + 12f * s);
                brush.Color = VisualKit.FromHsv(hue, 0.70f, 1f, (int)(40 * vis));
                g.FillRectangle(brush, x - 3.5f * s, baseY - hgt - 3f * s, bw + 7f * s, hgt + 6f * s);
            }

            // 反射（3 段階で薄く）
            float rh = hgt * 0.40f;
            float r3 = rh / 3f;
            float ry = baseY + 3f * s;
            brush.Color = VisualKit.FromHsv(hue, 0.60f, 1f, (int)(76 * vis));
            g.FillRectangle(brush, x, ry, bw, r3);
            brush.Color = VisualKit.FromHsv(hue, 0.60f, 1f, (int)(44 * vis));
            g.FillRectangle(brush, x, ry + r3, bw, r3);
            brush.Color = VisualKit.FromHsv(hue, 0.60f, 1f, (int)(18 * vis));
            g.FillRectangle(brush, x, ry + r3 * 2f, bw, r3);

            // 本体：下を濃く、上を明るく（2 層）
            brush.Color = VisualKit.FromHsv(hue, 0.68f, 0.96f, (int)(215 * vis));
            g.FillRectangle(brush, x, baseY - hgt, bw, hgt);
            brush.Color = VisualKit.FromHsv(hue, 0.42f, 1f, (int)(90 * vis));
            g.FillRectangle(brush, x, baseY - hgt, bw, hgt * 0.5f);

            // 先端を明るく
            brush.Color = VisualKit.FromHsv(hue, 0.20f, 1f, (int)(245 * vis));
            g.FillRectangle(brush, x, baseY - hgt, bw, Math.Min(hgt, 3f * s + hgt * 0.05f));

            // ピークホールド（白い線＋淡い光）
            float peak = _an.Peaks[i];
            if (peak > 0.05f)
            {
                float ph = PowLevel(peak) * maxH;
                if (ph > hgt + 3f * s)
                {
                    float py = baseY - ph - 4f * s;
                    brush.Color = Color.FromArgb((int)(40 * vis), 255, 255, 255);
                    g.FillRectangle(brush, x - 2f * s, py - 3f * s, bw + 4f * s, Math.Max(2f, 2.5f * s) + 6f * s);
                    brush.Color = Color.FromArgb((int)(210 * vis), 255, 255, 255);
                    g.FillRectangle(brush, x, py, bw, Math.Max(2f, 2.5f * s));
                }
            }
        }

        // ベースライン
        Pen line = _barLine ??= new Pen(Color.White, 1f);
        line.Color = Color.FromArgb((int)(60 * vis), 255, 255, 255);
        line.Width = Math.Max(1f, s);
        g.DrawLine(line, L, baseY, L + step * Bands - (step - bw), baseY);
        g.SmoothingMode = SmoothingMode.AntiAlias;
    }

    // --------------------------------------------------------
    // 曲情報パネル（旧スペクトログラムの場所）
    //
    //   SMTC壁紙と同じ見た目（角丸のジャケット＋影＋縁取り、曲名・アーティスト・アルバム）を、横長に並べる。
    //     ・板（半透明の暗いガラス）… 背景（縮小面）に描く。背景の再生成（1 秒 12 回）のときだけ描き直す
    //     ・内容（ジャケット・文字）… 実解像度で一度だけ作って使い回す。曲が変わったときだけ作り直す
    //   毎フレームやるのは「内容がある範囲だけ」を 1:1 で重ねることだけなので、ほとんど負荷にならない。
    //   （以前のスペクトログラムは、列を足して拡大して…と毎フレーム手間がかかっていた）
    // --------------------------------------------------------

    /// <summary>パネルの位置（実解像度の座標）。旧スペクトログラムと同じ場所。</summary>
    private static RectangleF PanelRect(Size full) =>
        new RectangleF(full.Width * 0.06f, full.Height * 0.70f, full.Width * 0.88f, full.Height * 0.23f);

    /// <summary>毎フレーム（1 面目の中で）：曲が変わったか、再生／一時停止が変わったか、フェードの進み具合。</summary>
    private void UpdatePanelState(float vis, float dt)
    {
        NowPlayingInfo? info = _showTrackInfo ? NowPlayingBoard.Current : null;
        _panelInfo = info;

        string? key = info?.Key;
        if (!string.Equals(key, _panelKey, StringComparison.Ordinal))
        {
            _panelKey = key;
            if (info != null)
            {
                _panelDirty = true;
                _panelPlaying = info.Playing;

                if (_panelBmp != null && _panelAlpha > 0.05f)
                    BeginSwap(TrackSwapSec); // いま表示中の曲があるなら、クロスフェードで入れ替える
                else
                    _panelAlpha = 0f;        // 何も出ていなかったなら、0 からフェードイン
            }
        }
        else if (info != null && info.Playing != _panelPlaying)
        {
            _panelPlaying = info.Playing;
            _panelDirty = true; // 一時停止の見た目（ジャケットを暗く）に作り直す
            BeginSwap(PlaySwapSec);
        }

        // クロスフェードの進み
        if (_swapping)
        {
            _swapT += dt / Math.Max(0.05f, _swapDur);
            if (_swapT >= 1f)
                EndSwap();
        }

        VisualKit.Approach(ref _panelAlpha, info != null && vis > 0.01f ? 1f : 0f, dt, 0.18f);
    }

    /// <summary>
    /// 板（背景に描く半透明の暗いガラス）。縮小面の座標で描く。
    /// 輪郭（GraphicsPath）・Brush・Pen は使い回す（背景の再生成のたびに作り直していた）。
    /// </summary>
    private void DrawPanelPlate(float vis)
    {
        float a = vis * _panelAlpha;
        if (a < 0.01f || _fullSize.IsEmpty || _bg == null)
            return;

        if (_platePath == null || _platePathFor != _fullSize)
        {
            RectangleF f = PanelRect(_fullSize);
            float kx = _fullSize.Width / (float)Math.Max(1, _size.Width);
            float ky = _fullSize.Height / (float)Math.Max(1, _size.Height);
            var r = new RectangleF(f.X / kx, f.Y / ky, f.Width / kx, f.Height / ky);

            _platePath?.Dispose();
            _platePath = ArtLayout.RoundedRect(r, 16f * UiScale());
            _platePathFor = _fullSize;
        }

        // _bg の LockBits（拡大）と同時に Graphics を持たないよう、描くときだけ作る（板が見えているときだけなので軽い）
        using Graphics pg = Graphics.FromImage(_bg);
        pg.SmoothingMode = SmoothingMode.AntiAlias;

        SolidBrush fill = _plateFill ??= new SolidBrush(Color.Black);
        fill.Color = Color.FromArgb((int)(120 * a), 6, 8, 18);
        pg.FillPath(fill, _platePath);

        Pen edge = _plateEdge ??= new Pen(Color.White, 1f);
        edge.Color = Color.FromArgb((int)(46 * a), 255, 255, 255);
        edge.Width = Math.Max(1f, UiScale());
        pg.DrawPath(edge, _platePath);
    }

    /// <summary>
    /// 2 面目：作成済みの内容を、実解像度の上に（内容がある範囲だけ）重ねる。
    /// 曲が変わった直後は、古い内容を薄くしながら新しい内容を濃くして重ねる（クロスフェード）。
    /// 透明な 2 枚を単純に半々で重ねると途中で少し暗くなるので、新しい側を少し早めに立ち上げて補う。
    /// </summary>
    private void DrawPanel(Graphics g, Size full, float vis)
    {
        if (_panelFor != full && _swapping)
            EndSwap();

        NowPlayingInfo? info = _panelInfo;
        if (info != null && (_panelBmp == null || _panelDirty || _panelFor != full))
        {
            RebuildPanel(info, full);
            _panelFor = full;
            _panelDirty = false;
        }

        float a = vis * _panelAlpha;
        if (a < 0.01f || (_panelBmp == null && _panelOldBmp == null))
            return;

        Rectangle origin = Rectangle.Round(PanelRect(full));
        g.CompositingMode = CompositingMode.SourceOver;

        if (_swapping && _panelOldBmp != null)
        {
            // 余弦のイーズ（SMTC 壁紙のフェードと同じ曲線）
            float e = (float)((1.0 - Math.Cos(Math.PI * Math.Clamp(_swapT, 0f, 1f))) * 0.5);
            DrawPanelLayer(g, origin, _panelOldBmp, _panelOldRects, a * (1f - e));
            if (_panelBmp != null)
                DrawPanelLayer(g, origin, _panelBmp, _panelRects, a * Math.Min(1f, e * 1.25f));
            return;
        }

        if (_panelBmp != null)
            DrawPanelLayer(g, origin, _panelBmp, _panelRects, a);
    }

    private static void DrawPanelLayer(Graphics g, Rectangle origin, Bitmap bmp, Rectangle[] rects, float a)
    {
        if (a < 0.004f)
            return;

        if (a >= 0.98f)
        {
            // 安定した状態：1:1 でそのまま重ねる（拡大縮小・色変換なし）
            foreach (Rectangle r in rects)
            {
                g.DrawImage(
                    bmp,
                    new Rectangle(origin.X + r.X, origin.Y + r.Y, r.Width, r.Height),
                    r.X, r.Y, r.Width, r.Height,
                    GraphicsUnit.Pixel);
            }
            return;
        }

        // フェードの途中だけ、半透明で重ねる
        ImageAttributes attrs = VisualKit.TintShared(Color.White, a); // 使い回し（Dispose しない）
        foreach (Rectangle r in rects)
        {
            g.DrawImage(
                bmp,
                new Rectangle(origin.X + r.X, origin.Y + r.Y, r.Width, r.Height),
                r.X, r.Y, r.Width, r.Height,
                GraphicsUnit.Pixel,
                attrs);
        }
    }

    /// <summary>
    /// パネルの内容（ジャケット・文字）を実解像度で作る。曲が変わったときと画面サイズが変わったときだけ。
    /// レイアウトは SMTC壁紙に合わせる：角丸のジャケット（影・白い縁）、曲名は太字、
    /// アーティスト・アルバムは少し小さく淡く、文字には黒い影。それを「ジャケットは左、文字は右」の横長に並べる。
    /// </summary>
    private void RebuildPanel(NowPlayingInfo info, Size full)
    {
        RectangleF pr = PanelRect(full);
        int pw = Math.Max(16, (int)Math.Round(pr.Width));
        int ph = Math.Max(16, (int)Math.Round(pr.Height));

        _panelBmp?.Dispose();
        _panelBmp = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);

        float H = full.Height;
        float pad = ph * 0.12f;
        var artBox = new RectangleF(pad, pad, ph - pad * 2f, ph - pad * 2f);
        var bounds = new Rectangle(0, 0, pw, ph);
        var rects = new List<Rectangle>();

        using Graphics g = Graphics.FromImage(_panelBmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        // ---- ジャケット ----
        RectangleF artRect;
        MemoryStream? ms = null;
        Image? art = null;
        try
        {
            if (info.Art != null)
            {
                try
                {
                    ms = new MemoryStream(info.Art);
                    art = Image.FromStream(ms);
                }
                catch (Exception)
                {
                    art?.Dispose();
                    art = null;
                }
            }

            artRect = DrawPanelArt(g, art, artBox, !info.Playing);
        }
        finally
        {
            art?.Dispose();
            ms?.Dispose();
        }

        rects.Add(Rectangle.Intersect(bounds, Rectangle.Ceiling(RectangleF.Inflate(artRect, 16f, 20f))));

        // ---- 文字（ラベル / 曲名 / アーティスト / アルバム）----
        float textX = artRect.Right + pad * 1.3f;
        float textW = Math.Max(40f, pw - pad - textX);

        string artist = TrackMetadata.IsUnknown(info.Artist) ? string.Empty : info.Artist;
        string album = TrackMetadata.IsUnknown(info.Album) ? string.Empty : info.Album;

        using Font labelFont = Fonts.Latin(Math.Max(10f, H * 0.0125f), FontStyle.Bold);
        using Font titleFont = Fonts.ForText(info.Title, H * 0.034f, FontStyle.Bold);
        using Font artistFont = Fonts.ForText(artist, H * 0.022f, FontStyle.Regular);
        using Font albumFont = Fonts.ForText(album, H * 0.019f, FontStyle.Regular);

        // はみ出す長さの文字は「…」で省略する（SMTC壁紙はスクロールするが、パネルは静止画として使い回すため）
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Trimming = StringTrimming.EllipsisCharacter,
            LineAlignment = StringAlignment.Near
        };
        sf.FormatFlags |= StringFormatFlags.NoWrap;

        var lines = new List<(string text, Font font, Color color, float gapBefore, int shadowDy)>
        {
            (info.Playing ? "NOW PLAYING" : "PAUSED", labelFont, Color.FromArgb(info.Playing ? 160 : 125, 200, 210, 255), 0f, 1),
            (info.Title, titleFont, Color.FromArgb(248, 255, 255, 255), H * 0.008f, 3)
        };
        if (artist.Length > 0)
            lines.Add((artist, artistFont, Color.FromArgb(210, 235, 235, 240), H * 0.006f, 2));
        if (album.Length > 0)
            lines.Add((album, albumFont, Color.FromArgb(165, 220, 220, 225), H * 0.004f, 2));

        var heights = new float[lines.Count];
        float total = 0f;
        for (int i = 0; i < lines.Count; i++)
        {
            heights[i] = lines[i].font.GetHeight(g);
            total += heights[i] + (i > 0 ? lines[i].gapBefore : 0f);
        }

        float y = (ph - total) / 2f; // パネルの縦中央に文字ブロックを置く
        float top = y;
        float maxW = 0f;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (i > 0)
                y += line.gapBefore;

            var layout = new RectangleF(textX, y, textW, heights[i] + 2f);
            using (var shadow = new SolidBrush(Color.FromArgb(150, 0, 0, 0)))
            {
                g.DrawString(
                    line.text, line.font, shadow,
                    new RectangleF(layout.X + 2f, layout.Y + line.shadowDy, layout.Width, layout.Height), sf);
            }
            using (var brush = new SolidBrush(line.color))
                g.DrawString(line.text, line.font, brush, layout, sf);

            SizeF measured = g.MeasureString(line.text, line.font, new SizeF(textW, layout.Height + 8f), sf);
            maxW = Math.Max(maxW, Math.Min(measured.Width, textW));
            y += heights[i];
        }

        rects.Add(Rectangle.Intersect(
            bounds,
            Rectangle.Ceiling(new RectangleF(textX - 8f, top - 8f, maxW + 24f, y - top + 20f))));

        _panelRects = rects.Where(r => !r.IsEmpty).ToArray();
    }

    /// <summary>SMTC壁紙と同じ作りのジャケット（縦横比を保って枠に収め、影・角丸・縁取り）。描いた範囲を返す。</summary>
    private static RectangleF DrawPanelArt(Graphics g, Image? art, RectangleF box, bool paused)
    {
        float srcW = art?.Width ?? 1f;
        float srcH = art?.Height ?? 1f;
        float fit = Math.Min(box.Width / srcW, box.Height / srcH);
        float aw = srcW * fit;
        float ah = srcH * fit;
        var rect = new RectangleF(box.X + (box.Width - aw) / 2f, box.Y + (box.Height - ah) / 2f, aw, ah);
        float radius = Math.Min(aw, ah) * 0.045f;

        Renderer.DrawArtShadow(g, rect, radius);

        using (GraphicsPath path = ArtLayout.RoundedRect(rect, radius))
        {
            g.SetClip(path);

            if (art != null)
            {
                using var attrs = new ImageAttributes();
                attrs.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(art, Rectangle.Round(rect), 0, 0, art.Width, art.Height, GraphicsUnit.Pixel, attrs);
            }
            else
            {
                Renderer.DrawPlaceholderArt(g, rect);
            }

            if (paused)
            {
                using var dim = new SolidBrush(Color.FromArgb(112, 5, 7, 12));
                g.FillPath(dim, path);
            }

            g.ResetClip();

            using var border = new Pen(Color.FromArgb(paused ? 42 : 75, 255, 255, 255), 1.5f);
            g.DrawPath(border, path);
        }

        return rect;
    }

    // --------------------------------------------------------
    // 時計
    // --------------------------------------------------------

    private void RebuildClock(DateTime now, Size size)
    {
        float H = size.Height;
        using Font timeFont = Fonts.Latin(H * 0.22f, FontStyle.Bold);
        using Font dateFont = Fonts.Japanese(H * 0.042f, FontStyle.Regular);
        using var sf = new StringFormat(StringFormat.GenericTypographic);
        sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;

        string[] weekdays = { "日", "月", "火", "水", "木", "金", "土" };
        string timeText = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        string dateText = now.ToString("M月d日", CultureInfo.InvariantCulture)
            + "(" + weekdays[(int)now.DayOfWeek] + ")";

        // 文字の大きさを測るための Graphics は使い回す（毎分作って捨てない）
        _measureG ??= Graphics.FromImage(_measureBmp ??= new Bitmap(1, 1));
        SizeF ts = _measureG.MeasureString(timeText, timeFont, PointF.Empty, sf);
        SizeF ds = _measureG.MeasureString(dateText, dateFont, PointF.Empty, sf);

        int pad = (int)(H * 0.02f);
        int w = (int)Math.Ceiling(Math.Max(ts.Width, ds.Width)) + pad * 2;
        int h = (int)Math.Ceiling(ts.Height + ds.Height) + pad * 2;

        _clockBmp?.Dispose();
        _clockBmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(_clockBmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        float shadow = Math.Max(2f, H * 0.004f);
        float tx = (w - ts.Width) / 2f;
        float dx = (w - ds.Width) / 2f;
        float ty = pad;
        float dy = pad + ts.Height * 0.96f;

        using (var s2 = new SolidBrush(Color.FromArgb(45, 0, 0, 0)))
        using (var s1 = new SolidBrush(Color.FromArgb(105, 0, 0, 0)))
        using (var white = new SolidBrush(Color.FromArgb(250, 255, 255, 255)))
        using (var soft = new SolidBrush(Color.FromArgb(215, 255, 255, 255)))
        {
            g.DrawString(timeText, timeFont, s2, tx + shadow * 2.4f, ty + shadow * 2.4f, sf);
            g.DrawString(timeText, timeFont, s1, tx + shadow, ty + shadow, sf);
            g.DrawString(timeText, timeFont, white, tx, ty, sf);
            g.DrawString(dateText, dateFont, s1, dx + shadow * 0.6f, dy + shadow * 0.6f, sf);
            g.DrawString(dateText, dateFont, soft, dx, dy, sf);
        }

        // 音が出ているときの「小さい時計」を、縮小・半透明を済ませた絵として一度だけ用意しておく。
        // （毎フレーム拡大縮小＋色変換で描くと、1 フレーム約 20ms かかっていた）
        int sw = Math.Max(1, (int)Math.Round(w * 0.30f));
        int sh = Math.Max(1, (int)Math.Round(h * 0.30f));
        _clockSmall?.Dispose();
        _clockSmall = new Bitmap(sw, sh, PixelFormat.Format32bppPArgb);
        using (Graphics sg = Graphics.FromImage(_clockSmall))
        using (ImageAttributes sa = VisualKit.TintAttributes(Color.White, 0.85f))
        {
            sg.Clear(Color.Transparent);
            sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
            sg.PixelOffsetMode = PixelOffsetMode.Half;
            VisualKit.DrawSprite(sg, _clockBmp, 0, 0, sw, sh, sa);
        }
    }

    /// <summary>
    /// 時計を描く。
    /// 「中央に大きく」と「左上に小さく」の安定した 2 状態では、用意しておいた絵を 1:1 で置くだけにする
    /// （拡大縮小・色変換なし）。以前は常に拡大縮小＋色変換で描いていて、時計だけの状態で 1 フレーム約 20ms かかっていた。
    /// 2 状態の切り替わり（約 1 秒）の間だけ、従来どおりの描き方で滑らかに動かす。
    /// </summary>
    private void DrawClock(Graphics g, Size size, float vis)
    {
        DateTime now = DateTime.Now;
        int stamp = now.Hour * 60 + now.Minute;
        if (_clockBmp == null || stamp != _clockStamp)
        {
            RebuildClock(now, size);
            _clockStamp = stamp;
        }

        float W = size.Width;
        float H = size.Height;
        Bitmap big = _clockBmp!;
        float bw = big.Width;
        float bh = big.Height;

        g.CompositingMode = CompositingMode.SourceOver;

        if (vis <= 0.002f)
        {
            // 時計だけ：中央に大きく（等倍）
            int x = (int)Math.Round(W * 0.5f - bw * 0.5f);
            int y = (int)Math.Round(H * 0.46f - bh * 0.5f);
            g.DrawImage(big, new Rectangle(x, y, big.Width, big.Height), 0, 0, big.Width, big.Height, GraphicsUnit.Pixel);
            return;
        }

        if (vis >= 0.998f && _clockSmall != null)
        {
            // スペクトラム表示中：左上に小さく（縮小・半透明は作成済み）
            int x = (int)Math.Round(W * 0.06f);
            int y = (int)Math.Round(H * 0.045f);
            Bitmap small = _clockSmall;
            g.DrawImage(small, new Rectangle(x, y, small.Width, small.Height), 0, 0, small.Width, small.Height, GraphicsUnit.Pixel);
            return;
        }

        // 切り替わりの途中：音が出ているときは左上へ小さく、無音のときは中央に大きく
        float e = vis;
        float scale = VisualKit.Lerp(1f, 0.30f, e);
        float cx = VisualKit.Lerp(W * 0.5f, W * 0.06f + bw * 0.30f * 0.5f, e);
        float cy = VisualKit.Lerp(H * 0.46f, H * 0.045f + bh * 0.30f * 0.5f, e);
        float alpha = VisualKit.Lerp(1f, 0.85f, e);

        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        ImageAttributes attrs = VisualKit.TintShared(Color.White, alpha); // 使い回し（Dispose しない）
        VisualKit.DrawSprite(
            g, big,
            cx - bw * scale * 0.5f, cy - bh * scale * 0.5f,
            bw * scale, bh * scale,
            attrs);
    }

    public void Dispose()
    {
        _audio?.Dispose();
        _bgLowG?.Dispose();
        _bgLow?.Dispose();
        _bg?.Dispose();
        _fxLowG?.Dispose();
        _fxLow?.Dispose();
        _clockBmp?.Dispose();
        _glowSprite.Dispose();
        _panelBmp?.Dispose();
        _panelOldBmp?.Dispose();
        _clockSmall?.Dispose();
        _bgDriftG?.Dispose();
        _bgDrift?.Dispose();
        _barBrush?.Dispose();
        _barLine?.Dispose();
        _plateFill?.Dispose();
        _plateEdge?.Dispose();
        _platePath?.Dispose();
        _darkBrush.Dispose();
        _measureG?.Dispose();
        _measureBmp?.Dispose();
    }
}