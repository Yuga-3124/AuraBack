using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;

// ============================================================
// 計測（どの処理が何ミリ秒かかっているかを、実機で確かめるための軽い仕組み）
//
//   using (Perf.Time("weather.sky")) { ... }   のように囲むだけ。
//   直近の平均(ms)が、設定ウィンドウ「その他」タブの「処理の内訳」と、
//   「診断情報をコピー」に出ます。
//
//   「重い」と感じたとき、推測ではなく数字で原因を見つけるためのものです。
//
// 【v6 の変更】（改善案：ChatGPT 1-③ / Claude #44 / DeepSeek F-5・H-3）
//   ・ロックなし：以前は 1 回の計測ごとに全体で 1 つの lock を取っていた。
//     3 つの描画スレッド × 15 か所 × 数〜数十 fps が同じ lock を取り合っていたので、
//     項目ごとの小さなオブジェクトを直接更新する方式にした（書き手は基本 1 スレッドなので競合しない）。
//   ・古い項目は出さない：5 秒以上更新のない項目は Report から外す。
//     「いま時計の画面なのに weather.* が出る」＝以前の天気表示の値が残っていただけ、という誤解を防ぐ。
//   ・回数/秒と直近 2 秒の最大値も出す。「平均 5ms だが 0.4 回/秒しか動いていない」のか
//     「平均 5ms で 20 回/秒」なのかで、CPU への効き方が全く違うため。
//   ・最初の 1 回は平均に入れない（JIT・初回確保で極端に大きくなり、平均がなかなか戻らないため）。
//   ・キー名は画面の役割ごとに分けて使うこと（例："clock.bg" と "audio.bg"）。
//     同じキーを複数の画面が使うと、別々の画面の値が混ざる。
// ============================================================

internal static class Perf
{
    /// <summary>この秒数以上更新されない項目は、報告から外す。</summary>
    private const double StaleSeconds = 5.0;

    /// <summary>回数/秒・最大値を集計する窓（秒）。</summary>
    private const double WindowSeconds = 2.0;

    private sealed class Stat
    {
        public double Avg;          // 指数移動平均（ms）
        public long Samples;        // 平均に入れた回数
        public long LastTicks;      // 最後に更新した時刻（Stopwatch tick）

        public long WinStartTicks;  // いまの集計窓の開始
        public int WinCount;
        public double WinMax;
        public double Rate;         // 直近の窓での 回/秒
        public double Max;          // 直近の窓での最大(ms)
    }

    private static readonly ConcurrentDictionary<string, Stat> Stats = new ConcurrentDictionary<string, Stat>();

    public readonly struct Scope : IDisposable
    {
        private readonly Stat _stat;
        private readonly long _start;

        public Scope(string key)
        {
            _stat = Stats.GetOrAdd(key, static _ => new Stat());
            _start = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            long end = Stopwatch.GetTimestamp();
            double ms = (end - _start) * 1000.0 / Stopwatch.Frequency;
            Stat s = _stat;

            // 最初の 1 回は捨てる（JIT・初回のバッファ確保で極端に長い）。
            if (s.Samples == 0 && s.LastTicks == 0)
            {
                s.LastTicks = end;
                s.WinStartTicks = end;
                s.Samples = -1; // 「1 回捨てた」印
                return;
            }

            if (s.Samples < 0)
                s.Samples = 0;

            // 最初は単純平均、慣れたら指数移動平均（直近を重く見る）
            s.Samples++;
            double a = Math.Max(0.1, 1.0 / s.Samples);
            s.Avg = s.Samples == 1 ? ms : s.Avg + (ms - s.Avg) * a;
            s.LastTicks = end;

            // 回数/秒と最大値の窓
            s.WinCount++;
            if (ms > s.WinMax)
                s.WinMax = ms;
            double winSec = (end - s.WinStartTicks) / (double)Stopwatch.Frequency;
            if (winSec >= WindowSeconds)
            {
                s.Rate = s.WinCount / winSec;
                s.Max = s.WinMax;
                s.WinCount = 0;
                s.WinMax = 0.0;
                s.WinStartTicks = end;
            }
        }
    }

    public static Scope Time(string key) => new Scope(key);

    /// <summary>
    /// 重い順（1 回あたりの平均 ms）に上位 top 件を並べた文字列。
    /// 各項目は「名前 平均ms(最大ms・回/秒)」。回/秒が小さい項目は、平均が大きくても CPU への影響は小さい。
    /// </summary>
    public static string Report(int top)
    {
        long now = Stopwatch.GetTimestamp();
        long staleTicks = (long)(StaleSeconds * Stopwatch.Frequency);

        return string.Join(
            " / ",
            Stats.Where(kv => kv.Value.Samples > 0 && now - kv.Value.LastTicks <= staleTicks)
                 .OrderByDescending(kv => kv.Value.Avg)
                 .Take(top)
                 .Select(kv =>
                 {
                     Stat s = kv.Value;
                     string detail = s.Rate > 0.0
                         ? $"(最大{s.Max:0}・{s.Rate:0.0}回/秒)"
                         : string.Empty;
                     return $"{kv.Key} {s.Avg:0.0}{detail}";
                 }));
    }
}

/// <summary>
/// このアプリと dwm.exe（Windows の画面合成）の CPU 使用率。
///
/// 壁紙は「毎フレーム全画面をウィンドウへ転送する」ので、描画そのものが軽くなっても、
/// 受け取る側の dwm.exe が重いことがある。タスクマネージャーの「CPU 全体」にはその分も入るので、
/// 「このアプリの分」と「dwm.exe の分」を切り分けて見られるようにする。
/// （数値は全論理コアに対する割合。1 コア換算にするには 論理プロセッサ数 を掛ける）
///
/// 【v6】GC の回数とメモリ確保量も一緒に出す（改善案：DeepSeek H-4 / ChatGPT 6）。
///   毎フレーム new されているオブジェクト（Brush・Graphics・配列など）が残っていないかの目安になる。
///   「割当 MB/秒」が大きいほど、描画ループの中で何かを作って捨てている。
/// </summary>
internal static class ProcessLoad
{
    private static readonly object Gate = new object();
    private static DateTime _at = DateTime.MinValue;
    private static double _selfCpu;
    private static double _dwmCpu = -1.0;
    private static double _selfPct = -1.0;
    private static double _dwmPct = -1.0;

    private static long _allocBytes;
    private static int _gc0;
    private static int _gc2;
    private static double _allocMbPerSec = -1.0;
    private static double _gc0PerSec = -1.0;
    private static double _gc2PerMin = -1.0;

    public static string Describe()
    {
        lock (Gate)
        {
            DateTime now = DateTime.UtcNow;
            if (_at == DateTime.MinValue || (now - _at).TotalSeconds >= 0.9)
            {
                double self = SelfSeconds();
                double dwm = DwmSeconds();
                long alloc = GC.GetTotalAllocatedBytes(false);
                int gc0 = GC.CollectionCount(0);
                int gc2 = GC.CollectionCount(2);

                if (_at != DateTime.MinValue)
                {
                    double wall = (now - _at).TotalSeconds;
                    if (wall > 0.2)
                    {
                        double cores = Environment.ProcessorCount;
                        _selfPct = (self - _selfCpu) / wall / cores * 100.0;
                        _dwmPct = dwm >= 0.0 && _dwmCpu >= 0.0 ? (dwm - _dwmCpu) / wall / cores * 100.0 : -1.0;

                        _allocMbPerSec = (alloc - _allocBytes) / wall / (1024.0 * 1024.0);
                        _gc0PerSec = (gc0 - _gc0) / wall;
                        _gc2PerMin = (gc2 - _gc2) / wall * 60.0;
                    }
                }

                _selfCpu = self;
                _dwmCpu = dwm;
                _allocBytes = alloc;
                _gc0 = gc0;
                _gc2 = gc2;
                _at = now;
            }

            string a = _selfPct < 0.0 ? "計測中" : $"{_selfPct:0.0}%";
            string b = _dwmPct < 0.0 ? "取得できません" : $"{_dwmPct:0.0}%";
            string gc = _allocMbPerSec < 0.0
                ? string.Empty
                : $" / メモリ確保 {_allocMbPerSec:0.00}MB/秒, GC gen0 {_gc0PerSec:0.0}回/秒・gen2 {_gc2PerMin:0.0}回/分";
            return $"CPU使用率（全コア比）: このアプリ {a} / dwm.exe（画面合成）{b}{gc}";
        }
    }

    private static double SelfSeconds()
    {
        try
        {
            using Process p = Process.GetCurrentProcess();
            return p.TotalProcessorTime.TotalSeconds;
        }
        catch (Exception)
        {
            return 0.0;
        }
    }

    private static double DwmSeconds()
    {
        try
        {
            double total = 0.0;
            foreach (Process p in Process.GetProcessesByName("dwm"))
            {
                try { total += p.TotalProcessorTime.TotalSeconds; }
                finally { p.Dispose(); }
            }
            return total;
        }
        catch (Exception)
        {
            return -1.0; // 権限などで読めない
        }
    }
}
