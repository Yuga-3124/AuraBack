using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// ============================================================
// 天気データ（Open-Meteo / APIキー不要）
// ============================================================

internal sealed class WeatherData
{
    public double TempC { get; set; }
    public double ApparentC { get; set; }
    public double HumidityPct { get; set; }
    public double PrecipMm { get; set; }       // 直前1時間の降水量(mm)
    public double CloudPct { get; set; }
    public double WindKmh { get; set; }
    public double WindDirDeg { get; set; }
    public int Code { get; set; }              // WMO weather code
    public bool IsDay { get; set; } = true;

    public double TodayMax { get; set; } = double.NaN;
    public double TodayMin { get; set; } = double.NaN;
    public int PrecipProbMax { get; set; } = -1;
    public double SunriseHour { get; set; } = 6.5;
    public double SunsetHour { get; set; } = 17.5;

    public DateTime FetchedAt { get; set; } = DateTime.Now;

    /// <summary>プレビュー用：この時刻(時)で表示する。</summary>
    public double? ForcedHour { get; set; }
    public string? PreviewName { get; set; }
    public bool IsPlaceholder { get; set; }

    public bool IsThunder => Code >= 95;
    public bool IsFog => Code == 45 || Code == 48;
    public bool IsSnowCode => Code == 71 || Code == 73 || Code == 75 || Code == 77 || Code == 85 || Code == 86;
    public bool IsRainCode =>
        (Code >= 51 && Code <= 67) || (Code >= 80 && Code <= 82) || Code >= 95;

    public double WindMs => WindKmh / 3.6;

    /// <summary>雨の強さ(mm/h)。天気コードと降水量の大きいほうを採用する。</summary>
    public double RainMmh
    {
        get
        {
            if (IsSnowCode)
                return 0.0;

            double byCode;
            switch (Code)
            {
                case 51: byCode = 0.4; break;
                case 53: byCode = 0.8; break;
                case 55: byCode = 1.5; break;
                case 56: byCode = 0.5; break;
                case 57: byCode = 1.2; break;
                case 61: byCode = 1.5; break;
                case 63: byCode = 5.0; break;
                case 65: byCode = 14.0; break;
                case 66: byCode = 2.0; break;
                case 67: byCode = 8.0; break;
                case 80: byCode = 3.0; break;
                case 81: byCode = 8.0; break;
                case 82: byCode = 20.0; break;
                case 95: byCode = 8.0; break;
                case 96: byCode = 12.0; break;
                case 99: byCode = 18.0; break;
                default: byCode = 0.0; break;
            }

            // コードは晴れでも降水量が出ているとき（予報の食い違い）は、弱い雨として扱う
            double byAmount = PrecipMm >= 0.2 ? PrecipMm : 0.0;
            return Math.Max(byCode, byAmount);
        }
    }

    /// <summary>雪の強さ（おおよその目安、0〜）。</summary>
    public double SnowLevel
    {
        get
        {
            if (!IsSnowCode)
                return 0.0;

            double byCode;
            switch (Code)
            {
                case 71: byCode = 0.6; break;
                case 73: byCode = 1.8; break;
                case 75: byCode = 4.5; break;
                case 77: byCode = 0.9; break;
                case 85: byCode = 1.8; break;
                default: byCode = 4.5; break;
            }
            return Math.Max(byCode, PrecipMm * 1.5);
        }
    }

    /// <summary>見た目用の雲量(0..1)。コードと雲量がちぐはぐなときは、コードを優先する。</summary>
    public double CloudAmount
    {
        get
        {
            double c = Math.Clamp(CloudPct / 100.0, 0.0, 1.0);
            switch (Code)
            {
                case 0: return Math.Min(c, 0.12);
                case 1: return Math.Clamp(c, 0.05, 0.30);
                case 2: return Math.Clamp(c, 0.35, 0.65);
                case 3: return Math.Max(c, 0.85);
                case 45:
                case 48: return Math.Max(c, 0.70);
                default: return Math.Max(c, 0.85);
            }
        }
    }

    public string Label
    {
        get
        {
            switch (Code)
            {
                case 0: return "晴れ";
                case 1: return "おおむね晴れ";
                case 2: return "晴れ時々くもり";
                case 3: return "くもり";
                case 45:
                case 48: return "霧";
                case 51:
                case 53:
                case 55: return "霧雨";
                case 56:
                case 57: return "凍る霧雨";
                case 61: return "弱い雨";
                case 63: return "雨";
                case 65: return "強い雨";
                case 66:
                case 67: return "凍雨";
                case 71: return "弱い雪";
                case 73: return "雪";
                case 75: return "強い雪";
                case 77: return "霧雪";
                case 80: return "にわか雨";
                case 81: return "強いにわか雨";
                case 82: return "激しいにわか雨";
                case 85:
                case 86: return "にわか雪";
                case 95: return "雷雨";
                case 96:
                case 99: return "ひょうを伴う雷雨";
                default: return "—";
            }
        }
    }

    public string WindDirLabel
    {
        get
        {
            string[] names = { "北", "北東", "東", "南東", "南", "南西", "西", "北西" };
            int i = (int)Math.Round(((WindDirDeg % 360.0) + 360.0) % 360.0 / 45.0) % 8;
            return names[i];
        }
    }

    // --------------------------------------------------------
    // Open-Meteo の JSON を解析する
    // --------------------------------------------------------

    public static WeatherData? Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        if (!root.TryGetProperty("current", out JsonElement cur))
            return null;

        var d = new WeatherData
        {
            TempC = Num(cur, "temperature_2m"),
            ApparentC = Num(cur, "apparent_temperature"),
            HumidityPct = Num(cur, "relative_humidity_2m"),
            PrecipMm = Num(cur, "precipitation"),
            CloudPct = Num(cur, "cloud_cover"),
            WindKmh = Num(cur, "wind_speed_10m"),
            WindDirDeg = Num(cur, "wind_direction_10m"),
            Code = (int)Math.Round(Num(cur, "weather_code")),
            IsDay = Num(cur, "is_day", 1.0) >= 0.5,
            FetchedAt = DateTime.Now
        };

        if (root.TryGetProperty("daily", out JsonElement daily))
        {
            d.TodayMax = First(daily, "temperature_2m_max", double.NaN);
            d.TodayMin = First(daily, "temperature_2m_min", double.NaN);
            d.PrecipProbMax = (int)Math.Round(First(daily, "precipitation_probability_max", -1.0));

            double sr = FirstHour(daily, "sunrise");
            double ss = FirstHour(daily, "sunset");
            if (!double.IsNaN(sr) && !double.IsNaN(ss) && ss > sr)
            {
                d.SunriseHour = sr;
                d.SunsetHour = ss;
            }
        }

        return d;
    }

    private static double Num(JsonElement e, string name, double fallback = 0.0)
    {
        if (e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number)
            return v.GetDouble();
        return fallback;
    }

    private static double First(JsonElement daily, string name, double fallback)
    {
        if (daily.TryGetProperty(name, out JsonElement arr)
            && arr.ValueKind == JsonValueKind.Array
            && arr.GetArrayLength() > 0
            && arr[0].ValueKind == JsonValueKind.Number)
        {
            return arr[0].GetDouble();
        }
        return fallback;
    }

    private static double FirstHour(JsonElement daily, string name)
    {
        if (daily.TryGetProperty(name, out JsonElement arr)
            && arr.ValueKind == JsonValueKind.Array
            && arr.GetArrayLength() > 0
            && arr[0].ValueKind == JsonValueKind.String
            && DateTime.TryParse(arr[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t))
        {
            return t.TimeOfDay.TotalHours;
        }
        return double.NaN;
    }

    // --------------------------------------------------------
    // プレビュー用のサンプル（トレイメニューから切り替える）
    // --------------------------------------------------------

    private static WeatherData Sample(
        string name, int code, double cloud, double precip, double temp, double wind, double hour)
    {
        return new WeatherData
        {
            PreviewName = name,
            Code = code,
            CloudPct = cloud,
            PrecipMm = precip,
            TempC = temp,
            ApparentC = temp - 1.5,
            HumidityPct = precip > 0 ? 88 : 48,
            WindKmh = wind,
            WindDirDeg = 315,
            IsDay = hour >= 6.5 && hour <= 17.5,
            TodayMax = temp + 3,
            TodayMin = temp - 6,
            PrecipProbMax = precip > 0 ? 80 : 10,
            ForcedHour = hour,
            FetchedAt = DateTime.Now
        };
    }

    public static List<WeatherData> Samples()
    {
        return new List<WeatherData>
        {
            Sample("晴れ（昼）", 0, 3, 0, 24, 8, 12.0),
            Sample("晴れ時々くもり", 2, 50, 0, 20, 14, 14.0),
            Sample("くもり", 3, 95, 0, 15, 12, 13.0),
            Sample("小雨", 61, 90, 1.2, 13, 10, 15.0),
            Sample("大雨", 65, 100, 18, 14, 28, 15.0),
            Sample("雷雨", 95, 100, 14, 22, 30, 16.0),
            Sample("雪", 73, 95, 2.0, -2, 8, 12.0),
            Sample("霧", 45, 100, 0, 9, 3, 8.0),
            Sample("夕焼け", 1, 20, 0, 18, 6, 17.2),
            Sample("晴れ（夜）", 0, 4, 0, 10, 5, 22.5),
            Sample("雨（夜）", 63, 100, 5, 9, 14, 22.0)
        };
    }
}

// ============================================================
// 取得サービス（10分＋0〜60秒のジッターで更新。失敗したら約90秒後に再試行）
// ============================================================

internal sealed class WeatherService : IDisposable
{
    private static readonly HttpClient Http = CreateClient();

    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly SemaphoreSlim _wake = new SemaphoreSlim(0, 8);
    private volatile WeatherData? _current;
    private double _lat;
    private double _lon;
    private bool _started;

    public WeatherData? Current => _current;

    /// <summary>新しいデータを取得したとき（スレッドプール上で発生）。</summary>
    public event Action? Updated;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AuraBack/1.0");
        return c;
    }

    public void Start(double latitude, double longitude)
    {
        _lat = latitude;
        _lon = longitude;
        if (_started)
            return;

        _started = true;
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    /// <summary>自動更新の間隔（10分）。これに 0〜60 秒のランダムなジッターを足す。</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
    private const int JitterMaxSeconds = 60;

    /// <summary>手動更新の連打制限（秒）。</summary>
    public const int ManualCooldownSeconds = 30;

    private readonly Random _jitter = new Random();
    private readonly object _manualLock = new object();
    private double _lastManualAt = double.NegativeInfinity;

    public void SetLocation(double latitude, double longitude)
    {
        _lat = latitude;
        _lon = longitude;
        Wake();
    }

    /// <summary>
    /// 手動で今すぐ更新する。前回の手動更新から 30 秒以内なら実行せず、残り秒数を返す。
    /// </summary>
    public bool TryRefreshNow(out int secondsLeft)
    {
        lock (_manualLock)
        {
            double now = AppClock.Seconds;
            double elapsed = now - _lastManualAt;
            if (elapsed < ManualCooldownSeconds)
            {
                secondsLeft = (int)Math.Ceiling(ManualCooldownSeconds - elapsed);
                return false;
            }

            _lastManualAt = now;
        }

        secondsLeft = 0;
        Wake();
        return true;
    }

    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        catch (Exception)
        {
        }
    }

    private TimeSpan NextInterval(bool success)
    {
        // 規則正しすぎるアクセスにならないよう、0〜60秒のジッターを足す。
        double jitter = _jitter.NextDouble() * JitterMaxSeconds;
        return success
            ? RefreshInterval + TimeSpan.FromSeconds(jitter)
            : TimeSpan.FromSeconds(90 + jitter);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                string url = BuildUrl(_lat, _lon);
                string json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
                WeatherData? data = WeatherData.Parse(json);
                if (data != null)
                {
                    _current = data;
                    AppLog.Write($"天気を更新: code={data.Code}, {data.TempC:0.#}℃, cloud={data.CloudPct:0}%, precip={data.PrecipMm:0.0}mm");
                    Updated?.Invoke();
                    wait = NextInterval(true);
                }
                else
                {
                    wait = NextInterval(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Write($"天気の取得に失敗: {ex.Message}");
                wait = NextInterval(false);
            }

            try
            {
                await _wake.WaitAsync(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public static string BuildUrl(double lat, double lon)
    {
        string la = lat.ToString("0.####", CultureInfo.InvariantCulture);
        string lo = lon.ToString("0.####", CultureInfo.InvariantCulture);
        return "https://api.open-meteo.com/v1/forecast"
            + $"?latitude={la}&longitude={lo}"
            + "&current=temperature_2m,relative_humidity_2m,apparent_temperature,is_day,precipitation,weather_code,cloud_cover,wind_speed_10m,wind_direction_10m"
            + "&daily=temperature_2m_max,temperature_2m_min,sunrise,sunset,precipitation_probability_max"
            + "&timezone=auto&forecast_days=1";
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch (Exception) { }
    }
}