using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// ============================================================
// 設定ウィンドウ
//   トレイアイコンを左クリックで開く。JSON を直接触らなくても、ここですべて設定できる。
//   「適用」を押すまで壁紙には反映されない（天気プレビューだけは即時）。
// ============================================================

/// <summary>設定ウィンドウから TrayApp を操作するための窓口。</summary>
internal interface ISettingsHost
{
    /// <summary>現在の設定の複製（編集用）。</summary>
    AppSettings CurrentSettings { get; }

    string NowPlaying { get; }
    string LiveStatus { get; }

    /// <summary>不具合・「重い」ときの報告用に、環境と処理時間の内訳をまとめた文字列。</summary>
    string Diagnostics { get; }

    void ApplySettings(AppSettings settings);
    void SetWeatherPreview(WeatherData? data);
    void RefreshTrack();
    void RefreshWeather();
    void CopyTrack();
    void OpenLog();
    void OpenSettingsFolder();
}

internal sealed class SettingsForm : Form
{
    private sealed class Choice
    {
        public string Text { get; }
        public string Key { get; }
        public int Number { get; }
        public object? Tag { get; }

        public Choice(string text, string key, int number = 0, object? tag = null)
        {
            Text = text;
            Key = key;
            Number = number;
            Tag = tag;
        }

        public override string ToString() => Text;
    }

    private readonly ISettingsHost _host;
    private readonly TabControl _tabs = new TabControl();
    private readonly System.Windows.Forms.Timer _statusTimer = new System.Windows.Forms.Timer { Interval = 1000 };

    // 全般
    private readonly CheckBox _chkAutostart = new CheckBox();
    private readonly CheckBox _chkSmtc = new CheckBox();
    private readonly ComboBox _cmbFade = new ComboBox();

    // 負荷・省電力
    private readonly CheckBox _chkCover = new CheckBox();
    private readonly ComboBox _cmbBattery = new ComboBox();
    private readonly NumericUpDown _numCpu = new NumericUpDown();
    private readonly ComboBox _cmbDivisor = new ComboBox();

    // 天気
    private readonly CheckBox _chkWeather = new CheckBox();
    private readonly CheckBox _chkCurrentLocation = new CheckBox();
    private readonly TextBox _txtPlace = new TextBox();
    private readonly NumericUpDown _numLat = new NumericUpDown();
    private readonly NumericUpDown _numLon = new NumericUpDown();
    private readonly NumericUpDown _numWeatherFps = new NumericUpDown();
    private readonly ComboBox _cmbPreview = new ComboBox();
    private readonly List<WeatherData> _samples = new List<WeatherData>();

    // オーディオ
    private readonly CheckBox _chkAudio = new CheckBox();
    private readonly CheckBox _chkTrackInfo = new CheckBox();
    private readonly ComboBox _cmbAudioMode = new ComboBox();
    private readonly TrackBar _trkGain = new TrackBar();
    private readonly Label _lblGain = new Label();
    private readonly NumericUpDown _numAudioFps = new NumericUpDown();

    // モニター
    private readonly Dictionary<string, ComboBox> _roleCombos = new Dictionary<string, ComboBox>();

    // その他
    private readonly Label _lblNowPlaying = new Label();
    private readonly Label _lblStatus = new Label();

    public SettingsForm(ISettingsHost host)
    {
        _host = host;

        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;

        Text = "AuraBack の設定";
        if (Environment.ProcessPath is string exePath)
            Icon = Icon.ExtractAssociatedIcon(exePath);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = true;
        ShowInTaskbar = true;
        ClientSize = new Size(600, 560);

        BuildBottomBar();

        _tabs.Dock = DockStyle.Fill;
        Controls.Add(_tabs);
        _tabs.BringToFront();

        BuildGeneralTab();
        BuildPowerTab();
        BuildWeatherTab();
        BuildAudioTab();
        BuildMonitorTab();
        BuildToolsTab();

        Populate(_host.CurrentSettings, true);

        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();
        RefreshStatus();

        FormClosed += (_, _) =>
        {
            _statusTimer.Stop();
            _statusTimer.Dispose();
            // 天気プレビューは閉じたら実況に戻す。
            try { _host.SetWeatherPreview(null); } catch (Exception) { }
        };
    }

    // ============================================================
    // 画面の部品づくり
    // ============================================================

    private void BuildBottomBar()
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 52,
            Padding = new Padding(10, 10, 10, 8)
        };

        var apply = new Button { Text = "適用", Width = 96, Height = 32 };
        apply.Click += (_, _) => ApplyNow();

        var cancel = new Button { Text = "閉じる", Width = 96, Height = 32 };
        cancel.Click += (_, _) => Close();

        var ok = new Button { Text = "OK", Width = 96, Height = 32 };
        ok.Click += (_, _) =>
        {
            if (ApplyNow())
                Close();
        };

        // RightToLeft なので、追加した順に右から並ぶ（左から OK / 閉じる / 適用）。
        bar.Controls.Add(apply);
        bar.Controls.Add(cancel);
        bar.Controls.Add(ok);
        Controls.Add(bar);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private TableLayoutPanel NewTab(string title)
    {
        var page = new TabPage(title)
        {
            UseVisualStyleBackColor = true,
            Padding = new Padding(10)
        };

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoScroll = true
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        page.Controls.Add(table);
        _tabs.TabPages.Add(page);
        return table;
    }

    private static int NextRow(TableLayoutPanel table)
    {
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowCount = table.RowStyles.Count;
        return table.RowCount - 1;
    }

    /// <summary>2列ぶち抜きで置く（チェックボックス・説明文・ボタンなど）。</summary>
    private static void AddWide(TableLayoutPanel table, Control control)
    {
        int row = NextRow(table);
        control.Margin = new Padding(3, 6, 3, 4);
        table.Controls.Add(control, 0, row);
        table.SetColumnSpan(control, 2);
    }

    /// <summary>「ラベル ／ 入力部品」の1行。</summary>
    private static void AddPair(TableLayoutPanel table, string label, Control control)
    {
        int row = NextRow(table);
        var l = new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 8, 14, 4)
        };
        control.Anchor = AnchorStyles.Left;
        control.Margin = new Padding(3, 4, 3, 4);
        table.Controls.Add(l, 0, row);
        table.Controls.Add(control, 1, row);
    }

    private static Label Note(string text)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = SystemColors.GrayText
        };
    }

    private static CheckBox Check(CheckBox box, string text)
    {
        box.Text = text;
        box.AutoSize = true;
        box.MaximumSize = new Size(540, 0);
        return box;
    }

    private static ComboBox Combo(ComboBox box, int width, params Choice[] items)
    {
        box.DropDownStyle = ComboBoxStyle.DropDownList;
        box.Width = width;
        foreach (Choice item in items)
            box.Items.Add(item);
        if (box.Items.Count > 0)
            box.SelectedIndex = 0;
        return box;
    }

    private static NumericUpDown Num(NumericUpDown n, int min, int max, int decimals = 0, int width = 90)
    {
        n.Minimum = min;
        n.Maximum = max;
        n.DecimalPlaces = decimals;
        n.Increment = decimals > 0 ? 0.01m : 1m;
        n.Width = width;
        return n;
    }

    // ---- 全般 ----

    private void BuildGeneralTab()
    {
        TableLayoutPanel t = NewTab("全般");

        AddWide(t, Check(_chkAutostart, "Windows を起動したとき、自動で開始する"));
        AddWide(t, Check(_chkSmtc, "ジャケット壁紙を使う（再生中の曲のジャケットを表示）"));

        Combo(_cmbFade, 220,
            new Choice("速い（0.7秒）", "", 700),
            new Choice("標準（1.2秒）", "", 1200),
            new Choice("ゆっくり（1.8秒）", "", 1800),
            new Choice("かなりゆっくり（2.6秒）", "", 2600));
        AddPair(t, "曲が切り替わるときのフェード", _cmbFade);

        AddWide(t, Note(
            "どのモニターに何を出すかは「モニター」タブで選べます（ジャケット壁紙は複数のモニターに同時に出せます）。"
            + "指定しなければ、メインモニターが ジャケット壁紙、それ以外は左から 天気 → オーディオ → 時計 になります。"));
    }

    // ---- 負荷・省電力 ----

    private void BuildPowerTab()
    {
        TableLayoutPanel t = NewTab("負荷・省電力");

        AddWide(t, Check(_chkCover, "他のウィンドウでデスクトップが隠れている間は、描画を止める（おすすめ）"));
        AddWide(t, Note("最大化したウィンドウやゲームの全画面表示で壁紙が見えないときは、CPU をまったく使わなくなります。"));

        Combo(_cmbBattery, 220,
            new Choice("そのまま動かす", "normal"),
            new Choice("滑らかさを半分に下げる", "reduce"),
            new Choice("止める", "pause"));
        AddPair(t, "バッテリー駆動・バッテリーセーバー中", _cmbBattery);

        Combo(_cmbDivisor, 300,
            new Choice("自動（おすすめ：重いときだけ荒くする）", "", 0),
            new Choice("高（等倍）", "", 1),
            new Choice("標準（縦横 1/2 で描いて拡大）", "", 2),
            new Choice("軽量（縦横 1/3 で描いて拡大）", "", 3));
        AddPair(t, "描画の細かさ", _cmbDivisor);
        AddWide(t, Note(
            "ぼかし・グラデーションなどの背景だけを小さく描いて拡大します。"
            + "文字・雨粒・時計などは常に実解像度でくっきり描くので、見た目はほとんど変わらず、"
            + "CPU の使用はおよそ 1/3〜1/4 になります。非力な CPU では「自動」か「標準」がおすすめです。"));

        Num(_numCpu, 5, 100);
        var cpuRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        cpuRow.Controls.Add(_numCpu);
        cpuRow.Controls.Add(new Label { Text = "%（1コア換算）", AutoSize = true, Margin = new Padding(4, 8, 0, 0) });
        AddPair(t, "ライブ壁紙1枚あたりの CPU 使用の上限", cpuRow);

        AddWide(t, Note(
            "上限を超えそうなときは、滑らかさ（fps）を自動で下げて収めます。"
            + "下げすぎたくない場合は数値を大きくしてください。"
            + "（目安：25% なら、4コア CPU 全体の約 6% ぶんまで）"));
    }

    // ---- 天気 ----

    private void BuildWeatherTab()
    {
        TableLayoutPanel t = NewTab("天気");

        AddWide(t, Check(_chkWeather, "天気のライブ壁紙を使う"));
        AddWide(t, Check(_chkCurrentLocation, "現在地の天気を表示する（既定）"));

        _txtPlace.Width = 220;
        var placeRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        placeRow.Controls.Add(_txtPlace);
        var search = new Button { Text = "地名から探す…", AutoSize = true, Margin = new Padding(8, 0, 0, 0) };
        search.Click += (_, _) => SearchPlace();
        placeRow.Controls.Add(search);
        AddPair(t, "表示する地名", placeRow);

        Num(_numLat, -90, 90, 4, 110);
        AddPair(t, "緯度", _numLat);
        Num(_numLon, -180, 180, 4, 110);
        AddPair(t, "経度", _numLon);

        Num(_numWeatherFps, 10, 60);
        AddPair(t, "雨・雪・雷のときの滑らかさ (fps)", _numWeatherFps);
        AddWide(t, Note("晴れ・くもりは動きがゆっくりなので、自動で低い fps になります。"));

        // プレビュー（見た目の確認用。適用を押さなくても即座に反映）
        _cmbPreview.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbPreview.Width = 260;
        _cmbPreview.Items.Add(new Choice("実況（自動）", "live"));
        try
        {
            foreach (WeatherData sample in WeatherData.Samples())
            {
                _samples.Add(sample);
                _cmbPreview.Items.Add(new Choice(sample.PreviewName ?? "プレビュー", "sample", 0, sample));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"天気プレビューの一覧を作れませんでした: {ex.Message}");
        }
        _cmbPreview.SelectedIndex = 0;
        _cmbPreview.SelectedIndexChanged += (_, _) =>
        {
            var item = _cmbPreview.SelectedItem as Choice;
            _host.SetWeatherPreview(item?.Tag as WeatherData);
        };
        AddPair(t, "天気の見た目を試す", _cmbPreview);

        var refresh = new Button { Text = "天気を今すぐ更新", AutoSize = true };
        refresh.Click += (_, _) => _host.RefreshWeather();
        AddWide(t, refresh);
    }

    // ---- オーディオ ----

    private void BuildAudioTab()
    {
        TableLayoutPanel t = NewTab("オーディオ");

        AddWide(t, Check(_chkAudio, "オーディオのライブ壁紙を使う（スペクトラム／時計）"));
        AddWide(t, Check(_chkTrackInfo, "スペクトラムの下に、曲名・ジャケット・アーティスト・アルバムを表示する"));

        Combo(_cmbAudioMode, 320,
            new Choice("自動（音が出ている間だけスペクトラム）", "auto"),
            new Choice("常にスペクトラム", "spectrum"),
            new Choice("時計のみ", "clock"));
        AddPair(t, "表示", _cmbAudioMode);

        _trkGain.Minimum = -30;
        _trkGain.Maximum = 30;
        _trkGain.TickFrequency = 5;
        _trkGain.SmallChange = 1;
        _trkGain.LargeChange = 5;
        _trkGain.Width = 260;
        _trkGain.ValueChanged += (_, _) => UpdateGainLabel();
        _lblGain.AutoSize = true;
        _lblGain.Margin = new Padding(6, 8, 0, 0);
        var gainRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        gainRow.Controls.Add(_trkGain);
        gainRow.Controls.Add(_lblGain);
        AddPair(t, "スペクトラムの感度", gainRow);
        AddWide(t, Note("バーが低すぎるときは右（＋）、振り切れるときは左（－）へ動かします。"));

        Num(_numAudioFps, 10, 120);
        AddPair(t, "スペクトラム表示中の滑らかさ (fps)", _numAudioFps);
        AddWide(t, Note("時計だけを表示している間は、自動で 4fps まで下がります。"));
    }

    // ---- モニター ----

    private static Screen[] SortedScreens()
    {
        Screen[] screens = Screen.AllScreens;
        Array.Sort(screens, (a, b) => a.Bounds.X != b.Bounds.X
            ? a.Bounds.X.CompareTo(b.Bounds.X)
            : a.Bounds.Y.CompareTo(b.Bounds.Y));
        return screens;
    }

    private void BuildMonitorTab()
    {
        TableLayoutPanel t = NewTab("モニター");

        AddWide(t, Note(
            "モニターごとに出す内容を選べます。「自動」は、メインモニターが ジャケット壁紙、"
            + "それ以外は左のモニターから順に 天気 → オーディオ → 時計 です。"
            + "ジャケット壁紙は、複数のモニターに同時に出すこともできます。"));

        Screen[] screens = SortedScreens();
        for (int i = 0; i < screens.Length; i++)
        {
            Screen s = screens[i];
            string label = $"モニター {i + 1}　{s.Bounds.Width}×{s.Bounds.Height}" + (s.Primary ? "（メイン）" : "");

            string autoText = s.Primary ? "自動（ジャケット壁紙）" : "自動（天気 → オーディオ → 時計の順）";
            var combo = Combo(new ComboBox(), 280,
                new Choice(autoText, "auto"),
                new Choice("ジャケット壁紙（曲のジャケット）", "smtc"),
                new Choice("天気", "weather"),
                new Choice("オーディオ", "audio"),
                new Choice("時計", "clock"),
                new Choice("何も出さない（元の壁紙）", "off"));
            _roleCombos[s.DeviceName] = combo;
            AddPair(t, label, combo);
        }

        var identify = new Button { Text = "モニターの番号を画面に表示", AutoSize = true };
        identify.Click += (_, _) => IdentifyMonitors();
        AddWide(t, identify);
    }

    private static void IdentifyMonitors()
    {
        Screen[] screens = SortedScreens();
        for (int i = 0; i < screens.Length; i++)
        {
            Rectangle b = screens[i].Bounds;
            var f = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual,
                ShowInTaskbar = false,
                TopMost = true,
                BackColor = Color.Black,
                Opacity = 0.85,
                Size = new Size(240, 240),
                Location = new Point(b.X + 60, b.Y + 60)
            };
            f.Controls.Add(new Label
            {
                Text = (i + 1).ToString(),
                Dock = DockStyle.Fill,
                ForeColor = Color.White,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 96f, FontStyle.Bold, GraphicsUnit.Point)
            });

            var timer = new System.Windows.Forms.Timer { Interval = 1800 };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                timer.Dispose();
                f.Close();
                f.Dispose();
            };
            f.Show();
            timer.Start();
        }
    }

    // ---- その他 ----

    private void BuildToolsTab()
    {
        TableLayoutPanel t = NewTab("その他");

        _lblNowPlaying.AutoSize = true;
        _lblNowPlaying.MaximumSize = new Size(540, 0);
        AddPair(t, "再生中", _lblNowPlaying);

        var refreshTrack = new Button { Text = "曲の表示を今すぐ更新", AutoSize = true };
        refreshTrack.Click += (_, _) => _host.RefreshTrack();
        AddWide(t, refreshTrack);

        var copyTrack = new Button { Text = "再生中の曲情報をコピー", AutoSize = true };
        copyTrack.Click += (_, _) => _host.CopyTrack();
        AddWide(t, copyTrack);

        var copyDiag = new Button { Text = "診断情報をコピー（「重い」ときの報告用）", AutoSize = true };
        copyDiag.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(_host.Diagnostics);
                MessageBox.Show(this, "診断情報をクリップボードにコピーしました。", "AuraBack",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "コピーできませんでした：" + ex.Message, "AuraBack",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        AddWide(t, copyDiag);

        var openLog = new Button { Text = "ログファイルを開く", AutoSize = true };
        openLog.Click += (_, _) => _host.OpenLog();
        AddWide(t, openLog);

        var openFolder = new Button { Text = "設定ファイルの場所を開く", AutoSize = true };
        openFolder.Click += (_, _) => _host.OpenSettingsFolder();
        AddWide(t, openFolder);

        var reset = new Button { Text = "すべて初期設定に戻す（適用で確定）", AutoSize = true };
        reset.Click += (_, _) =>
        {
            DialogResult answer = MessageBox.Show(
                this,
                "設定を初期値に戻します（まだ適用はされません）。よろしいですか？",
                "AuraBack",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question);
            if (answer == DialogResult.OK)
                Populate(new AppSettings(), false);
        };
        AddWide(t, reset);

        _lblStatus.AutoSize = true;
        _lblStatus.MaximumSize = new Size(540, 0);
        _lblStatus.ForeColor = SystemColors.GrayText;
        AddPair(t, "ライブ壁紙の動作状況", _lblStatus);
    }

    private void RefreshStatus()
    {
        try
        {
            _lblNowPlaying.Text = _host.NowPlaying;
            _lblStatus.Text = _host.LiveStatus;
        }
        catch (Exception)
        {
        }
    }

    // ============================================================
    // 値の出し入れ
    // ============================================================

    private static void SelectBy(ComboBox box, Func<Choice, bool> match)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is Choice c && match(c))
            {
                box.SelectedIndex = i;
                return;
            }
        }
        if (box.Items.Count > 0 && box.SelectedIndex < 0)
            box.SelectedIndex = 0;
    }

    private static void SetNum(NumericUpDown n, double value)
    {
        decimal v;
        try { v = Convert.ToDecimal(value); }
        catch (Exception) { v = n.Minimum; }
        n.Value = Math.Clamp(v, n.Minimum, n.Maximum);
    }

    private void UpdateGainLabel()
    {
        int v = _trkGain.Value;
        _lblGain.Text = (v > 0 ? "+" : "") + v + " dB";
    }

    private void Populate(AppSettings s, bool readAutostart)
    {
        if (readAutostart)
            _chkAutostart.Checked = Autostart.IsEnabled();

        _chkSmtc.Checked = s.EnableSmtc;
        SelectBy(_cmbFade, c => c.Number == s.FadeMs);
        if (_cmbFade.SelectedItem is Choice fadeChoice && fadeChoice.Number != s.FadeMs)
        {
            // 設定ファイルに手書きされた中途半端な値は、いちばん近い選択肢に寄せる。
            Choice? nearest = _cmbFade.Items.OfType<Choice>().OrderBy(c => Math.Abs(c.Number - s.FadeMs)).FirstOrDefault();
            if (nearest != null)
                _cmbFade.SelectedItem = nearest;
        }

        _chkCover.Checked = s.PauseWhenCovered;
        SelectBy(_cmbBattery, c => c.Key == s.OnBattery);
        SetNum(_numCpu, s.MaxCpuPercent);
        SelectBy(_cmbDivisor, c => c.Number == s.RenderDivisor);

        _chkWeather.Checked = s.EnableWeather;
        _chkCurrentLocation.Checked = s.UseCurrentLocation;
        _txtPlace.Text = s.PlaceName;
        SetNum(_numLat, s.Latitude);
        SetNum(_numLon, s.Longitude);
        SetNum(_numWeatherFps, s.WeatherFps);

        _chkAudio.Checked = s.EnableAudio;
        _chkTrackInfo.Checked = s.AudioShowTrackInfo;
        SelectBy(_cmbAudioMode, c => c.Key == s.AudioMode);
        _trkGain.Value = Math.Clamp((int)Math.Round(s.AudioGainDb), _trkGain.Minimum, _trkGain.Maximum);
        UpdateGainLabel();
        SetNum(_numAudioFps, s.AudioFps);

        foreach (KeyValuePair<string, ComboBox> pair in _roleCombos)
        {
            string role = "auto";
            if (s.Roles.TryGetValue(pair.Key, out string? custom) && !string.IsNullOrWhiteSpace(custom))
                role = custom.Trim().ToLowerInvariant();
            SelectBy(pair.Value, c => c.Key == role);
        }
    }

    private AppSettings Collect()
    {
        // 今つながっていないモニターの割り当てを消してしまわないよう、現在の設定を土台にする。
        AppSettings s = _host.CurrentSettings;

        s.EnableSmtc = _chkSmtc.Checked;
        if (_cmbFade.SelectedItem is Choice fade)
            s.FadeMs = fade.Number;

        s.PauseWhenCovered = _chkCover.Checked;
        if (_cmbBattery.SelectedItem is Choice battery)
            s.OnBattery = battery.Key;
        s.MaxCpuPercent = (int)_numCpu.Value;
        if (_cmbDivisor.SelectedItem is Choice divisor)
            s.RenderDivisor = divisor.Number;

        s.EnableWeather = _chkWeather.Checked;
        s.UseCurrentLocation = _chkCurrentLocation.Checked;
        s.PlaceName = _txtPlace.Text.Trim();
        s.Latitude = (double)_numLat.Value;
        s.Longitude = (double)_numLon.Value;
        s.WeatherFps = (int)_numWeatherFps.Value;

        s.EnableAudio = _chkAudio.Checked;
        s.AudioShowTrackInfo = _chkTrackInfo.Checked;
        if (_cmbAudioMode.SelectedItem is Choice mode)
            s.AudioMode = mode.Key;
        s.AudioGainDb = _trkGain.Value;
        s.AudioFps = (int)_numAudioFps.Value;

        foreach (KeyValuePair<string, ComboBox> pair in _roleCombos)
        {
            string key = (pair.Value.SelectedItem as Choice)?.Key ?? "auto";
            if (key == "auto")
                s.Roles.Remove(pair.Key);
            else
                s.Roles[pair.Key] = key;
        }

        s.Normalize();
        return s;
    }

    private bool ApplyNow()
    {
        try
        {
            if (Autostart.IsEnabled() != _chkAutostart.Checked && !Autostart.Set(_chkAutostart.Checked))
            {
                MessageBox.Show(
                    this,
                    "自動起動の設定を変更できませんでした。",
                    "AuraBack",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                _chkAutostart.Checked = Autostart.IsEnabled();
            }

            _host.ApplySettings(Collect());
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"設定の適用に失敗: {ex}");
            MessageBox.Show(this, "設定を適用できませんでした：" + ex.Message, "AuraBack",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private void SearchPlace()
    {
        using var dialog = new PlaceSearchForm(_txtPlace.Text.Trim());
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _chkCurrentLocation.Checked = false;
            _txtPlace.Text = dialog.PlaceName;
            SetNum(_numLat, dialog.Latitude);
            SetNum(_numLon, dialog.Longitude);
        }
    }
}

// ============================================================
// 地名検索（Open-Meteo の Geocoding API。天気と同じ提供元・キー不要）
// ============================================================

internal sealed class PlaceSearchForm : Form
{
    private sealed class Hit
    {
        public string Display = string.Empty;
        public string Name = string.Empty;
        public double Lat;
        public double Lon;

        public override string ToString() => Display;
    }

    private static readonly HttpClient Http = CreateClient();

    private readonly TextBox _query = new TextBox();
    private readonly Button _search = new Button();
    private readonly ListBox _list = new ListBox();
    private readonly Label _status = new Label();
    private readonly Button _ok = new Button();

    public string PlaceName { get; private set; } = string.Empty;
    public double Latitude { get; private set; }
    public double Longitude { get; private set; }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AuraBack/1.0");
        return c;
    }

    public PlaceSearchForm(string initialQuery)
    {
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;

        Text = "地名から探す";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(440, 340);

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8, 8, 8, 0), WrapContents = false };
        _query.Width = 290;
        _query.Text = initialQuery;
        _search.Text = "検索";
        _search.AutoSize = true;
        _search.Click += async (_, _) => await RunSearchAsync();
        top.Controls.Add(_query);
        top.Controls.Add(_search);

        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 48,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(8, 8, 8, 6)
        };
        var cancel = new Button { Text = "キャンセル", Width = 96, Height = 30, DialogResult = DialogResult.Cancel };
        _ok.Text = "この場所を使う";
        _ok.Width = 130;
        _ok.Height = 30;
        _ok.Enabled = false;
        _ok.Click += (_, _) => Accept();
        bottom.Controls.Add(cancel);
        bottom.Controls.Add(_ok);

        _status.Dock = DockStyle.Bottom;
        _status.Height = 24;
        _status.Padding = new Padding(10, 2, 0, 0);
        _status.ForeColor = SystemColors.GrayText;
        _status.Text = "市区町村名などを入れて検索してください（例：東京、札幌、Osaka）";

        _list.Dock = DockStyle.Fill;
        _list.IntegralHeight = false;
        _list.SelectedIndexChanged += (_, _) => _ok.Enabled = _list.SelectedItem is Hit;
        _list.DoubleClick += (_, _) =>
        {
            if (_list.SelectedItem is Hit)
                Accept();
        };

        Controls.Add(_list);
        Controls.Add(_status);
        Controls.Add(bottom);
        Controls.Add(top);
        AcceptButton = _search;
        CancelButton = cancel;
    }

    private void Accept()
    {
        if (_list.SelectedItem is not Hit hit)
            return;

        PlaceName = hit.Name;
        Latitude = hit.Lat;
        Longitude = hit.Lon;
        DialogResult = DialogResult.OK;
        Close();
    }

    private async Task RunSearchAsync()
    {
        string q = _query.Text.Trim();
        if (q.Length == 0)
            return;

        _search.Enabled = false;
        _ok.Enabled = false;
        _list.Items.Clear();
        _status.Text = "検索中…";

        try
        {
            string url = "https://geocoding-api.open-meteo.com/v1/search?name="
                + Uri.EscapeDataString(q) + "&count=10&language=ja&format=json";
            string json = await Http.GetStringAsync(url);
            if (IsDisposed)
                return;

            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("results", out JsonElement results)
                && results.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement r in results.EnumerateArray())
                {
                    if (!r.TryGetProperty("name", out JsonElement nameEl)
                        || !r.TryGetProperty("latitude", out JsonElement latEl)
                        || !r.TryGetProperty("longitude", out JsonElement lonEl))
                    {
                        continue;
                    }

                    string name = nameEl.GetString() ?? q;
                    string admin = r.TryGetProperty("admin1", out JsonElement a) ? (a.GetString() ?? "") : "";
                    string country = r.TryGetProperty("country", out JsonElement c) ? (c.GetString() ?? "") : "";
                    string area = string.Join(" / ", new[] { admin, country }.Where(x => x.Length > 0));

                    _list.Items.Add(new Hit
                    {
                        Name = name,
                        Lat = latEl.GetDouble(),
                        Lon = lonEl.GetDouble(),
                        Display = area.Length > 0 ? $"{name}（{area}）" : name
                    });
                }
            }

            if (_list.Items.Count > 0)
            {
                _list.SelectedIndex = 0;
                _status.Text = $"{_list.Items.Count} 件見つかりました。使う場所を選んでください。";
            }
            else
            {
                _status.Text = "見つかりませんでした。別の書き方（ひらがな・英語など）でも試してください。";
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                _status.Text = "検索に失敗しました：" + ex.Message;
        }
        finally
        {
            if (!IsDisposed)
                _search.Enabled = true;
        }
    }
}