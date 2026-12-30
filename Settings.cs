using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

// ============================================================
// 設定（%APPDATA%\AuraBack\settings.json）
//   ふだんは「設定」ウィンドウ（トレイアイコンをクリック）から変更します。
//   JSON を直接編集したい人向けに、ファイル形式はそのまま残しています。
// ============================================================

internal sealed class AppSettings
{
    public const int CurrentVersion = 3;

    /// <summary>設定ファイルの世代。古い世代のファイルを読み込んだときの移行に使う。</summary>
    public int Version { get; set; } = CurrentVersion;

    // ---- 全般 ----

    /// <summary>メインモニターに曲のジャケットを出す（SMTC壁紙）。</summary>
    public bool EnableSmtc { get; set; } = true;

    /// <summary>曲が切り替わるときのクロスフェード時間(ms)。</summary>
    public int FadeMs { get; set; } = 1200;

    // ---- 負荷・省電力 ----

    /// <summary>他のウィンドウでデスクトップが隠れている間は描画を止める。</summary>
    public bool PauseWhenCovered { get; set; } = true;

    /// <summary>バッテリー駆動／バッテリーセーバー中の動作。"normal"（そのまま）/ "reduce"（fps を半分）/ "pause"（停止）</summary>
    public string OnBattery { get; set; } = "reduce";

    /// <summary>ライブ壁紙1枚あたりの CPU 使用の上限（1コア換算の %）。超えそうなら fps を自動で下げる。</summary>
    public int MaxCpuPercent { get; set; } = 40;

    /// <summary>
    /// 描画の細かさ。0 = 自動（重いときだけ荒くする）/ 1 = 等倍 / 2 = 縦横 1/2 / 3 = 縦横 1/3 で描いて拡大。
    /// ぼかし・グラデーションなどの背景だけを縮小して描き、文字や雨粒は常に実解像度で描きます。
    /// </summary>
    public int RenderDivisor { get; set; } = 0;

    // ---- ライブ壁紙 ----

    public bool EnableWeather { get; set; } = true;
    public bool EnableAudio { get; set; } = true;

    /// <summary>オーディオ壁紙の下部に、曲名・ジャケット・アーティスト・アルバムのパネルを出す。</summary>
    public bool AudioShowTrackInfo { get; set; } = true;

    // 天気の位置（既定は現在地。取得できないときは下の緯度・経度にフォールバック）。
    public bool UseCurrentLocation { get; set; } = true;
    public double Latitude { get; set; } = 35.6762;
    public double Longitude { get; set; } = 139.6503;
    public string PlaceName { get; set; } = "現在地";

    /// <summary>雨・雪・雷のときの最大 fps。晴れ・くもりは動きがゆっくりなので自動で低くなります。</summary>
    public int WeatherFps { get; set; } = 30;

    /// <summary>スペクトラム表示中の最大 fps。時計だけの間は自動で低くなります。</summary>
    public int AudioFps { get; set; } = 30;

    /// <summary>"auto"（音が出ている間だけスペクトラム）/ "spectrum"（常にスペクトラム）/ "clock"（時計のみ）</summary>
    public string AudioMode { get; set; } = "auto";

    /// <summary>スペクトラムの感度補正(dB)。バーが低すぎ／高すぎるときに調整。</summary>
    public double AudioGainDb { get; set; } = 0.0;

    /// <summary>
    /// モニターの役割を固定したいときに使う。キーはデバイス名（例 "\\\\.\\DISPLAY2"）、
    /// 値は "smtc" / "weather" / "audio" / "clock" / "off"。
    /// 未指定なら「メインモニター＝smtc、それ以外を左から順に 天気 → オーディオ → 時計」。
    /// </summary>
    public Dictionary<string, string> Roles { get; set; } = new Dictionary<string, string>();

    public static string FilePath =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AuraBack",
            "settings.json");

    public static string FolderPath =>
        System.IO.Path.GetDirectoryName(FilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    // 旧名称（SmtcWallpaper）の設定があれば、初回だけ引き継ぐ
    private static void CopyOldSettings()
    {
        string old = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SmtcWallpaper",
            "settings.json");

        if (File.Exists(FilePath) || !File.Exists(old))
            return;

        Directory.CreateDirectory(FolderPath);
        File.Copy(old, FilePath);
    }

    public static AppSettings Load()
    {
        AppSettings settings;
        bool migrated = false;
        try
        {
            CopyOldSettings();

            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();

                // 旧版のファイルには Version 自体が無い（読み込むと既定値が入ってしまう）ので、文字列でも確認する。
                bool hasVersion = json.Contains("\"Version\"", StringComparison.OrdinalIgnoreCase);
                if (!hasVersion || settings.Version < CurrentVersion)
                {
                    // v1 では fps の既定が高く（オーディオ 60）CPU を使いすぎていたので、新しい既定の上限に揃える。
                    settings.WeatherFps = Math.Min(settings.WeatherFps, 30);
                    settings.AudioFps = Math.Min(settings.AudioFps, 30);
                    settings.Version = CurrentVersion;
                    migrated = true;
                }
            }
            else
            {
                settings = new AppSettings();
                settings.Save();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"設定の読み込みに失敗（既定値を使用）: {ex.Message}");
            settings = new AppSettings();
        }

        settings.Normalize();
        if (migrated)
            settings.Save();
        return settings;
    }

    public void Save()
    {
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // 書き込み途中で落ちても壊れないよう、いったん別ファイルに書いてから置き換える。
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"設定の保存に失敗: {ex.Message}");
        }
    }

    /// <summary>設定ウィンドウで編集するための複製。</summary>
    public AppSettings Clone()
    {
        string json = JsonSerializer.Serialize(this, JsonOptions);
        AppSettings copy = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        copy.Normalize();
        return copy;
    }

    /// <summary>ライブ壁紙の「作り」が変わるか（変わったときだけウィンドウを作り直す）を調べるための文字列。</summary>
    public string LiveSignature()
    {
        string roles = string.Join(
            ",",
            Roles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                 .Select(kv => kv.Key + "=" + kv.Value));

        return string.Join(
            "|",
            EnableWeather, EnableAudio, AudioShowTrackInfo, PlaceName, WeatherFps, AudioFps, AudioMode,
            AudioGainDb.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), roles);
    }

    /// <summary>負荷・省電力まわり（ウィンドウを作り直さずに反映できるもの）の比較用。</summary>
    public string PolicySignature() => string.Join("|", PauseWhenCovered, OnBattery, MaxCpuPercent, RenderDivisor);

    public void Normalize()
    {
        FadeMs = Math.Clamp(FadeMs, 0, 5000);
        WeatherFps = Math.Clamp(WeatherFps, 10, 60);
        AudioFps = Math.Clamp(AudioFps, 10, 120);
        MaxCpuPercent = Math.Clamp(MaxCpuPercent, 5, 100);
        RenderDivisor = Math.Clamp(RenderDivisor, 0, 3);
        Latitude = Math.Clamp(Latitude, -90.0, 90.0);
        Longitude = Math.Clamp(Longitude, -180.0, 180.0);
        AudioGainDb = Math.Clamp(AudioGainDb, -30.0, 30.0);
        if (string.IsNullOrWhiteSpace(PlaceName))
            PlaceName = "現在地";

        string mode = (AudioMode ?? "auto").Trim().ToLowerInvariant();
        AudioMode = mode == "spectrum" || mode == "clock" ? mode : "auto";

        string battery = (OnBattery ?? "reduce").Trim().ToLowerInvariant();
        OnBattery = battery == "normal" || battery == "pause" ? battery : "reduce";

        Roles ??= new Dictionary<string, string>();
    }
}