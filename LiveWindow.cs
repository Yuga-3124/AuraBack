using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

// ============================================================
// デスクトップへの埋め込み（SMTC側・ライブ壁紙側で共通）
// ============================================================

internal sealed class DesktopEmbedder
{
    private IntPtr _parent = IntPtr.Zero;
    private IntPtr _insertAfter = IntPtr.Zero;
    private IntPtr _originalParent = IntPtr.Zero;
    private IntPtr _originalStyle = IntPtr.Zero;
    private bool _captured;

    public bool IsAttached { get; private set; }

    public bool Attach(Form form)
    {
        if (IsAttached)
            return true;

        try
        {
            IntPtr progman = Native.FindWindow("Progman", null);
            if (progman == IntPtr.Zero)
                throw new InvalidOperationException("Progman が見つかりません。");

            Native.SendMessageTimeout(
                progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 0, 1000, out _);

            IntPtr parent;
            IntPtr insertAfter = IntPtr.Zero;
            IntPtr defViewInProgman = Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);

            if (defViewInProgman != IntPtr.Zero)
            {
                // Windows 11 24H2 以降：DefView の背面に配置する。
                parent = progman;
                insertAfter = defViewInProgman;
            }
            else
            {
                IntPtr workerW = IntPtr.Zero;
                Native.EnumWindows((top, _) =>
                {
                    if (Native.FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                        workerW = Native.FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
                    return true;
                }, IntPtr.Zero);

                if (workerW == IntPtr.Zero)
                    throw new InvalidOperationException("WorkerW が見つかりません。");
                parent = workerW;
            }

            IntPtr hwnd = form.Handle;
            _originalParent = Native.GetParent(hwnd);
            _originalStyle = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE);
            _captured = true;

            long style = _originalStyle.ToInt64();
            style = (style & ~Native.WS_POPUP) | Native.WS_CHILD;
            Native.SetWindowLongPtr(hwnd, Native.GWL_STYLE, new IntPtr(style));
            Native.SetParent(hwnd, parent);

            _parent = parent;
            _insertAfter = insertAfter;
            IsAttached = true;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"埋め込み失敗: {ex}");
            return false;
        }
    }

    /// <summary>指定した画面領域(スクリーン座標)に、ウィンドウを配置する。</summary>
    public void Place(Form form, Rectangle screenBounds)
    {
        if (!IsAttached)
            return;

        var point = new Native.POINT { X = screenBounds.X, Y = screenBounds.Y };
        Native.ScreenToClient(_parent, ref point);

        Native.SetWindowPos(
            form.Handle,
            _insertAfter,
            point.X,
            point.Y,
            screenBounds.Width,
            screenBounds.Height,
            Native.SWP_NOACTIVATE);
    }

    public void Detach(Form form)
    {
        if (!IsAttached || !form.IsHandleCreated || !_captured)
            return;

        try
        {
            IntPtr hwnd = form.Handle;
            Native.SetWindowLongPtr(hwnd, Native.GWL_STYLE, _originalStyle);
            Native.SetParent(hwnd, _originalParent);
            Native.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER
                    | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
        }
        catch (Exception ex)
        {
            AppLog.Write($"デスクトップからの切り離しに失敗: {ex.Message}");
        }
        finally
        {
            IsAttached = false;
            _parent = IntPtr.Zero;
            _insertAfter = IntPtr.Zero;
        }
    }
}

// ============================================================
// ライブ壁紙のシーン
// ============================================================

/// <summary>
/// ライブ壁紙の1シーン（天気・オーディオ・時計）。
///
/// 【二層描画】
///   GDI+ は CPU だけで描くので、画面が大きいほど「全画面を塗る処理」が重くなる。
///   ところが壁紙の大半は、ぼかしたグラデーション・光・雲など、縮小して描いて拡大しても
///   見分けがつかないもの。そこでシーンの描画を 2 面に分ける。
///     1 面目 Render        : ぼかし系。縮小した面に描く（縦横 1/2 なら塗る面積は 1/4）。LiveWindow が画面サイズへ拡大する
///     2 面目 RenderOverlay : 文字・雨粒・時計など、くっきり見せたいもの。拡大後の実解像度の上に重ねる
///   等倍（縮小なし）のときは、同じ面に 1 面目 → 2 面目の順に描くだけなので、見た目は従来と同じ。
/// </summary>
internal interface ILiveScene : IDisposable
{
    /// <summary>
    /// 描く大きさが変わったときに、描画スレッドから呼ばれる。
    /// renderSize = 1 面目を描く大きさ（縮小しているときは画面より小さい）、
    /// fullSize   = 実際の画面の大きさ（2 面目はこちら）。等倍のときは同じ値。
    /// </summary>
    void Resize(Size renderSize, Size fullSize);

    /// <summary>1 面目（ぼかし系）。time は AppClock 秒、dt は前フレームからの経過秒。</summary>
    void Render(Graphics g, Size renderSize, double time, double dt);

    /// <summary>2 面目（くっきり系）。拡大後の画面(fullSize)の上に重ねて描く。</summary>
    void RenderOverlay(Graphics g, Size fullSize, double time, double dt);

    /// <summary>画面ロック中などの一時停止／再開。</summary>
    void SetPaused(bool paused);

    /// <summary>
    /// 今の状態で必要な fps（描画スレッドから呼ばれる）。
    /// configuredFps は設定された上限。動きが少ないときは小さい値を返して負荷を下げる。
    /// </summary>
    int GetDesiredFps(int configuredFps);

    /// <summary>
    /// 【v6】前回描いた絵から見た目が変わっていないなら false（描画スレッドから、描画の直前に呼ばれる）。
    /// false のとき LiveWindow は Render・拡大・重ね描き・ウィンドウへの転送をまるごと省く
    /// （ウィンドウには前回の絵が残っているので、そのまま見える）。
    /// 時計だけの画面は「分が変わったとき」と「背景の漂いを描き直す時刻」だけ true にすればよい。
    /// 既定は常に true（従来どおり、呼ばれるたびに描く）。
    /// </summary>
    bool NeedsRedraw(double time) => true;

    /// <summary>
    /// 【v6】描画の細かさが「自動」のとき、これより細かくは描かない縮小率の下限（1 = 指定なし）。
    /// 時計だけで背景がなめらかなグラデーションだけのときは、大きめ（4 など）を返すと拡大前の面が小さくなって軽い。
    /// 文字・時計は 2 面目で実解像度に描くので、荒くなるのは背景だけ。
    /// </summary>
    int MinAutoDivisor => 1;

    /// <summary>【v6】時計 ⇔ スペクトラムなど、モードの切り替わり中なら true（状況表示用）。</summary>
    bool IsTransitioning => false;
}

// ============================================================
// ライブ壁紙ウィンドウ（1モニター = 1ウィンドウ = 1描画スレッド）
//   UIスレッドが重くならないよう、描画は専用スレッドで行い、
//   完成したフレームをそのままウィンドウへ転送する。
//
//   負荷を抑える仕組み（効果の大きい順）
//     1. 他のウィンドウで隠れている間は、描画そのものをやめる
//     2. ぼかし系の面を縮小して描き、1 回の拡大コピーで画面サイズにする（自動：重いときだけ荒くする）
//     3. シーンが「今は動きが少ない」と答えたら fps を下げる（時計だけ 2fps など）
//     4. 1フレームにかかった実測時間から、CPU 使用が上限を超えない fps に自動調整する
//     5. バッテリー駆動中は fps を半分にする／止める（設定で選べる）
//     6. 【v6】シーンが「前回と同じ見た目」と答えたフレームは、描画も転送もしない（NeedsRedraw）
//     7. 【v6】時計だけなど背景が単純なときは、シーンの指定で最初からもっと荒く（1/4）描く（MinAutoDivisor）
// ============================================================

internal sealed class LiveWindow : Form
{
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    /// <summary>
    /// CPU 上限による fps の自動調整で、これより低くはしない（滑らかさの下限）。
    /// 以前は 12。重い場面では「CPU 上限 25%」を守れず超えていたので、6 まで落とせるようにした。
    /// （先に解像度を落とすので、通常はここまで下がる前に収まる）
    /// </summary>
    private const int GovernorMinFps = 12;

    /// <summary>「自動」のとき、荒くしてよい最大の縮小率（縦横 1/4）。以前は 1/3。</summary>
    private const int MaxAutoDivisor = 3;

    private const int COLORONCOLOR = 3;

    private readonly DesktopEmbedder _embed = new DesktopEmbedder();
    private readonly ILiveScene _scene;
    private readonly int _fps;
    private readonly object _sizeLock = new object();

    private Size _targetSize = new Size(1920, 1080);
    private Rectangle _workArea = Rectangle.Empty;
    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _lockPaused;
    private volatile bool _userPaused;
    private volatile LivePolicy _policy;
    private IntPtr _hwnd = IntPtr.Zero;

    // 状況表示用（描画スレッドが書き、UI スレッドが読む）
    private volatile string _state = "起動中";
    private volatile int _shownFps;
    private volatile int _shownDiv = 1;
    private double _shownCostMs;
    private double _shownRps;           // 実際に描いた回数/秒（変化なしで省いたフレームは数えない）

    // WM_PAINT が来たら立てる。描画スレッドが気づいて、保持している最後の絵を転送し直す。
    private volatile bool _repaint;

    // 計測の名前。画面の役割ごとに分ける（同じ名前だと、別の画面の値が混ざる）。
    private readonly string _kRender;
    private readonly string _kStretch;
    private readonly string _kPresent;

    public string DeviceName { get; }
    public string Role { get; }

    public LiveWindow(string deviceName, string role, ILiveScene scene, int fps, LivePolicy policy)
    {
        DeviceName = deviceName;
        Role = role;
        _kRender = "frame.render:" + role;
        _kStretch = "frame.stretch:" + role;
        _kPresent = "frame.present:" + role;
        _scene = scene;
        _fps = Math.Clamp(fps, 5, 120);
        _policy = policy;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;

        // 描画は描画スレッドが直接行う。ここでは何も描かない。
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
    }

    /// <summary>
    /// 描画は描画スレッドが行うので、ここでは何も描かない。
    /// ただし【v6】変化のないフレームは転送を省くので、Windows が「再描画して」と言ってきたとき
    /// （最小化からの復帰、画面構成の変更など）に絵が欠けないよう、印だけ立てる。
    /// 描画スレッドが 0.1〜0.2 秒以内に気づいて、保持している最後の絵を転送し直す。
    /// </summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        _repaint = true;
    }

    private Screen? FindScreen()
    {
        foreach (Screen s in Screen.AllScreens)
        {
            if (string.Equals(s.DeviceName, DeviceName, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        return Screen.PrimaryScreen;
    }

    public Rectangle ResolveBounds() =>
        FindScreen()?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

    private Rectangle ResolveWorkArea() =>
        FindScreen()?.WorkingArea ?? new Rectangle(0, 0, 1920, 1040);

    /// <summary>描画スレッドが見に行く情報（サイズ・作業領域）を更新する。UIスレッドから。</summary>
    private void RefreshGeometry(Rectangle bounds)
    {
        Rectangle work = ResolveWorkArea();
        lock (_sizeLock)
        {
            _targetSize = bounds.Size;
            _workArea = work;
        }
    }

    /// <summary>UIスレッドから。デスクトップへ埋め込み、描画を開始する。</summary>
    public bool Begin()
    {
        _hwnd = Handle;
        if (!_embed.Attach(this))
            return false;

        Rectangle bounds = ResolveBounds();
        RefreshGeometry(bounds);

        Show();
        _embed.Place(this, bounds);

        _stop = false;
        _thread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "Live-" + Role,
            Priority = ThreadPriority.BelowNormal
        };
        _thread.Start();
        return true;
    }

    /// <summary>UIスレッドから。モニター構成が変わったときの再配置。</summary>
    public void Relayout()
    {
        Rectangle bounds = ResolveBounds();
        RefreshGeometry(bounds);
        _embed.Place(this, bounds);
    }

    /// <summary>画面ロック中などの一時停止（セッションの状態）。</summary>
    public void SetPaused(bool paused)
    {
        _lockPaused = paused;
        ApplyScenePause();
    }

    /// <summary>ユーザーがトレイメニューから止めた状態。</summary>
    public void SetUserPaused(bool paused)
    {
        _userPaused = paused;
        ApplyScenePause();
    }

    private void ApplyScenePause()
    {
        try { _scene.SetPaused(_lockPaused || _userPaused); } catch (Exception) { }
    }

    /// <summary>負荷ルールの差し替え（ウィンドウを作り直さずに反映できる）。</summary>
    public void UpdatePolicy(LivePolicy policy) => _policy = policy;

    /// <summary>設定画面の「動作状況」用。</summary>
    public string StatusText
    {
        get
        {
            string name = Role == "weather" ? "天気"
                : Role == "audio" ? "オーディオ"
                : "時計";
            string device = DeviceName.TrimStart('\\', '.');
            string state = _state;
            if (state != "描画中")
                return $"{name}（{device}）: {state}";

            string res = _shownDiv <= 1 ? "等倍" : $"1/{_shownDiv}で描いて拡大";
            string trans = SceneIsTransitioning() ? "　モード切替中…" : string.Empty;
            return $"{name}（{device}）: 描画中{trans}　目標 {_shownFps} fps（実描画 {_shownRps:0.0} 回/秒）　{res}　1フレーム {_shownCostMs:0.0} ms";
        }
    }

    /// <summary>コンソール制御ハンドラーなど UI スレッド以外から呼ぶ即時非表示。</summary>
    public void HideImmediatelyFromAnyThread()
    {
        try
        {
            _stop = true;
            if (_hwnd != IntPtr.Zero)
                Native.ShowWindow(_hwnd, Native.SW_HIDE);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>UIスレッドから。描画を止め、隠してデスクトップから切り離す。</summary>
    public void End()
    {
        _stop = true;
        try { _thread?.Join(1500); } catch (Exception) { }
        _thread = null;

        try
        {
            if (!IsDisposed && IsHandleCreated)
            {
                Native.ShowWindow(Handle, Native.SW_HIDE);
                _embed.Detach(this);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"ライブ壁紙の終了処理に失敗: {ex.Message}");
        }
    }

    /// <summary>描画をやめるべき理由があれば、その説明を返す（なければ null）。</summary>
    private string? GetSkipReason()
    {
        if (_lockPaused)
            return "停止中（画面ロック）";
        if (_userPaused)
            return "停止中（一時停止）";

        LivePolicy policy = _policy;
        if (policy.OnBattery == "pause" && DesktopCover.PowerLimited)
            return "停止中（バッテリー駆動）";

        if (policy.PauseWhenCovered)
        {
            Rectangle area;
            lock (_sizeLock)
                area = _workArea;
            if (DesktopCover.IsCovered(area))
                return "停止中（他のウィンドウで隠れている）";
        }

        return null;
    }

    /// <summary>「自動」の出だしの縮小率。非力な CPU（4 スレッド以下）で大きな画面なら、最初から 1/2 で始める。</summary>
    private static int AutoStartDivisor(Size size) =>
        (long)size.Width * size.Height > 1500000L && Environment.ProcessorCount <= 4 ? 2 : 1;

    private bool SceneNeedsRedraw(double time)
    {
        try
        {
            return _scene.NeedsRedraw(time);
        }
        catch (Exception)
        {
            return true; // 判断できないときは描く（欠けるより安全）
        }
    }

    private bool SceneIsTransitioning()
    {
        try { return _scene.IsTransitioning; }
        catch (Exception) { return false; }
    }

    private int SceneMinDivisor()
    {
        try
        {
            return Math.Clamp(_scene.MinAutoDivisor, 1, 8);
        }
        catch (Exception)
        {
            return 1;
        }
    }

    private int SceneDesiredFps()
    {
        try
        {
            return Math.Min(_fps, Math.Max(1, _scene.GetDesiredFps(_fps)));
        }
        catch (Exception)
        {
            return _fps;
        }
    }

    private void RenderLoop()
    {
        using var waiter = new PrecisionWaiter();

        Surface? full = null;   // 実際の画面と同じ大きさ（ウィンドウへ転送するもの）
        Surface? low = null;    // 縮小して描くときの作業面（等倍のときは使わない）
        Size fullSize = Size.Empty;
        Size renderSize = Size.Empty;

        int div = 1;            // 負荷から決めた縮小率（自動のとき。1 = 等倍）
        int appliedDiv = 0;     // 面を作った時点の縮小率（シーンの下限を含む）
        int divSetting = -1;    // 設定値（0 = 自動）

        double last = AppClock.Seconds;
        double cost = 0.0;          // 1フレームの描画にかかる時間(秒)の移動平均（実際に描いたフレームだけ）
        double prevInterval = 0.1;
        double overSince = 0.0;     // 「重すぎる」状態が続き始めた時刻
        double underSince = 0.0;    // 「余裕がある」状態が続き始めた時刻

        bool wasSkipping = false;   // 直前まで「描画を止める理由」があった（再開した最初のフレームは必ず描く）
        bool hasFrame = false;      // 1 枚でも描いて転送した（それまでは必ず描く）

        int rpsCount = 0;           // 状況表示用：実際に描いた回数
        double rpsSince = AppClock.Seconds;

        try
        {
            while (!_stop)
            {
                double frameStart = AppClock.Seconds;

                string? skip = GetSkipReason();
                if (skip != null)
                {
                    _state = skip;
                    wasSkipping = true;
                    waiter.Wait(0.25);
                    last = AppClock.Seconds; // 再開した最初のフレームで dt が跳ねないように
                    continue;
                }

                LivePolicy policy = _policy;
                Size want;
                lock (_sizeLock)
                    want = _targetSize;

                // ---- 描画の細かさ ----
                if (policy.RenderDivisor != divSetting)
                {
                    divSetting = policy.RenderDivisor;
                    div = divSetting == 0 ? AutoStartDivisor(want) : divSetting;
                    overSince = 0.0;
                    underSince = 0.0;
                }

                // 「自動」のとき、シーンが「背景が単純だから最初から荒くてよい」と言えば、その下限まで荒くする。
                // （時計だけの画面など。負荷の判断とは別に、いつでもその細かさで描く）
                int floorDiv = divSetting == 0 ? SceneMinDivisor() : 1;
                int effDiv = divSetting == 0 ? Math.Max(div, floorDiv) : div;

                // ---- 今回の目標 fps ----
                int desired = SceneDesiredFps();
                if (policy.OnBattery == "reduce" && DesktopCover.PowerLimited)
                {
                    // 半分にする。以前は Math.Max(5, desired / 2) で、時計の 2fps がバッテリー時にかえって 5fps に増えていた。
                    desired = Math.Max(1, desired / 2);
                }

                // ---- 「自動」：重いときは先に解像度を落とす（fps を落とすより滑らかさを保てる） ----
                // シーンが下限（floorDiv）を指定している間は、負荷の判断をしない（もともと軽い画面なので）。
                if (divSetting == 0 && floorDiv <= 1 && cost > 0.0005)
                {
                    double wantLoad = cost * desired; // 目標 fps のまま描いたときの CPU 使用（1コア換算）

                    if (wantLoad > policy.MaxCpu * 1.15 && div < MaxAutoDivisor)
                    {
                        if (overSince == 0.0)
                        {
                            overSince = frameStart;
                        }
                        else if (frameStart - overSince > 1.5)
                        {
                            div++;
                            overSince = 0.0;
                            underSince = 0.0;
                            cost = 0.0; // 新しい解像度でのコストを測り直す
                        }
                    }
                    else
                    {
                        overSince = 0.0;
                    }

                    // 余裕がずっと続くなら、1 段階だけ細かくする（戻した後の負荷を見込んで判断するので行き来しない）。
                    if (div > 1)
                    {
                        double ratio = (double)div / (div - 1);
                        if (wantLoad * ratio * ratio < policy.MaxCpu * 0.7)
                        {
                            if (underSince == 0.0)
                            {
                                underSince = frameStart;
                            }
                            else if (frameStart - underSince > 20.0)
                            {
                                div--;
                                underSince = 0.0;
                                overSince = 0.0;
                                cost = 0.0;
                            }
                        }
                        else
                        {
                            underSince = 0.0;
                        }
                    }
                }

                effDiv = divSetting == 0 ? Math.Max(div, floorDiv) : div;

                // ---- CPU 上限：実測コストから、収まる fps を逆算 ----
                int fps = desired;
                if (cost > 0.0005)
                {
                    int cap = (int)Math.Floor(policy.MaxCpu / cost);
                    fps = Math.Min(fps, Math.Max(GovernorMinFps, cap));
                }
                fps = Math.Max(1, fps);
                double interval = 1.0 / fps;

                // WM_PAINT が来ていたら、保持している最後の絵をそのまま転送し直す（再描画はしない）。
                if (_repaint)
                {
                    _repaint = false;
                    if (full != null && hasFrame)
                    {
                        using (Perf.Time(_kPresent))
                            Present(full);
                    }
                }

                try
                {
                    // ---- 作業面の用意（画面サイズ・縮小率が変わったときだけ作り直す） ----
                    // 画面と同じ大きさの面（full）は、画面サイズが変わったときだけ作り直す。
                    // 縮小率だけが変わったとき（時計 ⇔ 音楽の切り替わりなど）は、小さい面（low）だけ作り直す。
                    bool mustRender = false;
                    bool sizeChanged = full == null || want != fullSize;
                    if (sizeChanged)
                    {
                        full?.Dispose();
                        full = new Surface(want.Width, want.Height);
                        fullSize = want;
                    }

                    if (sizeChanged || effDiv != appliedDiv)
                    {
                        low?.Dispose();
                        low = null;

                        renderSize = effDiv <= 1
                            ? fullSize
                            : new Size((fullSize.Width + effDiv - 1) / effDiv, (fullSize.Height + effDiv - 1) / effDiv);
                        if (effDiv > 1)
                            low = new Surface(renderSize.Width, renderSize.Height);

                        appliedDiv = effDiv;
                        _shownDiv = effDiv;
                        cost = 0.0; // 新しい解像度でのコストを測り直す
                        _scene.Resize(renderSize, fullSize);
                        mustRender = true;
                    }

                    // ---- 変化がなければ、描画も転送もしない ----
                    // 時計だけの画面では、見た目が変わるのは 1 分に 1 回と背景の漂いの描き直し時だけ。
                    // それ以外のフレームでは、ウィンドウに残っている前回の絵がそのまま見えている。
                    bool redraw = mustRender || wasSkipping || !hasFrame || SceneNeedsRedraw(frameStart);
                    wasSkipping = false;

                    if (redraw)
                    {
                        double now = AppClock.Seconds;
                        // 低 fps（時計など）のときは 1 フレームの間隔が長いので、dt の上限も間隔に合わせて広げる。
                        double dt = Math.Clamp(now - last, 0.0, Math.Max(0.1, prevInterval * 2.0));
                        last = now;

                        double renderStart = AppClock.Seconds;

                        using (Perf.Time(_kRender))
                        {
                            if (low == null)
                            {
                                // 等倍：同じ面に 1 面目 → 2 面目の順に描く
                                using Graphics g = full!.CreateGraphics();
                                _scene.Render(g, fullSize, now, dt);
                                _scene.RenderOverlay(g, fullSize, now, dt);
                            }
                            else
                            {
                                // 縮小：1 面目を小さい面に描く → 1 回の拡大コピーで画面サイズへ → 2 面目を実解像度で重ねる
                                using (Graphics gl = low.CreateGraphics())
                                    _scene.Render(gl, renderSize, now, dt);

                                using (Perf.Time(_kStretch))
                                {
                                    Native.GdiFlush();
                                    Native.SetStretchBltMode(full!.Dc, COLORONCOLOR);
                                    Native.StretchBlt(
                                        full.Dc, 0, 0, fullSize.Width, fullSize.Height,
                                        low.Dc, 0, 0, renderSize.Width, renderSize.Height,
                                        Native.SRCCOPY);
                                    Native.GdiFlush(); // GDI の書き込みが終わってから GDI+ で重ね描きする
                                }

                                using (Graphics gf = full.CreateGraphics())
                                    _scene.RenderOverlay(gf, fullSize, now, dt);
                            }
                        }

                        using (Perf.Time(_kPresent))
                            Present(full!);

                        hasFrame = true;
                        rpsCount++;

                        // 1 回ぶんの描画にかかった時間だけを移動平均に入れる（待ち時間・省いたフレームは含めない）。
                        double spent = AppClock.Seconds - renderStart;
                        cost = cost <= 0.0 ? spent : cost * 0.9 + spent * 0.1;
                        _shownCostMs = cost * 1000.0;
                    }

                    _shownFps = fps;
                    _state = "描画中";

                    double nowT = AppClock.Seconds;
                    if (nowT - rpsSince >= 2.0)
                    {
                        _shownRps = rpsCount / (nowT - rpsSince);
                        rpsCount = 0;
                        rpsSince = nowT;
                    }
                }
                catch (Exception ex)
                {
                    AppLog.WriteThrottled("live-" + Role, $"ライブ壁紙({Role})の描画エラー: {ex}");
                    waiter.Wait(0.25);
                }

                // ---- 次のフレームまで待つ ----
                // 低 fps のときも 0.1〜0.2 秒ごとに目を覚まし、音が鳴り始めたなど「速く描くべき状況」になったらすぐ再開する。
                // （1〜2fps のときは 0.2 秒刻み。起床回数が半分になり、反応は 0.2 秒以内で変わらない）
                prevInterval = interval;
                double deadline = frameStart + interval;
                double step = fps <= 2 ? 0.2 : 0.1;
                while (!_stop)
                {
                    double remaining = deadline - AppClock.Seconds;
                    if (remaining <= 0.001)
                        break;

                    waiter.Wait(Math.Min(remaining, step));

                    if (_repaint)
                        break; // 再描画の要求が来た

                    if (remaining > 0.15 && SceneDesiredFps() > fps)
                        break;
                }

                // 描画が間に合わなかったときも、最低 1ms は CPU を譲る。
                if (AppClock.Seconds >= deadline - 0.001)
                    waiter.Wait(0.001);
            }
        }
        finally
        {
            low?.Dispose();
            full?.Dispose();
        }
    }

    private void Present(Surface surface)
    {
        IntPtr hwnd = _hwnd;
        if (hwnd == IntPtr.Zero)
            return;

        IntPtr hdc = Native.GetDC(hwnd);
        if (hdc == IntPtr.Zero)
            return;

        try
        {
            // 転送の前の GdiFlush は不要（直前に StretchBlt の後で済ませてある。GDI+ の描画は GDI のキューに入らない）。
            // 代わりに、転送が済んだことを確かめる GdiFlush を 1 回だけ後ろに置く。
            Native.BitBlt(hdc, 0, 0, surface.Width, surface.Height, surface.Dc, 0, 0, Native.SRCCOPY);
            Native.GdiFlush();
        }
        finally
        {
            Native.ReleaseDC(hwnd, hdc);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop = true;
            try { _thread?.Join(1500); } catch (Exception) { }
            try { _scene.Dispose(); } catch (Exception) { }
        }
        base.Dispose(disposing);
    }
}
