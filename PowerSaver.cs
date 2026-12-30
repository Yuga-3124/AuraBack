using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

// ============================================================
// 負荷・省電力まわりの部品
//   ・Autostart       : Windows 起動時の自動開始（HKCU\...\Run）
//   ・LivePolicy      : ライブ壁紙の負荷に関するルール
//   ・DesktopCover    : 他のウィンドウでデスクトップが隠れているか／バッテリー駆動かを定期的に調べる
//   ・PrecisionWaiter : システム全体のタイマー精度を上げずに、正確なフレーム待ちをする
// ============================================================

internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AuraBack";
    private const string OldValueName = "SmtcWallpaper";

    // 旧名称で自動起動が登録されていたら、新しい名前に置き換える
    public static void MigrateOldName()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key?.GetValue(OldValueName) == null)
                return;

            if (Set(true))
                key.DeleteValue(OldValueName, false);
        }
        catch (Exception ex)
        {
            AppLog.Write($"自動起動の引き継ぎに失敗: {ex.Message}");
        }
    }

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool Set(bool enable)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe))
                    return false;
                key.SetValue(ValueName, "\"" + exe + "\"");
            }
            else
            {
                key.DeleteValue(ValueName, false);
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"自動起動の設定に失敗: {ex.Message}");
            return false;
        }
    }
}

/// <summary>ライブ壁紙の負荷に関するルール（LiveWindow が参照する）。</summary>
internal sealed class LivePolicy
{
    public bool PauseWhenCovered { get; init; } = true;

    /// <summary>"normal" / "reduce" / "pause"</summary>
    public string OnBattery { get; init; } = "reduce";

    /// <summary>1コア換算の CPU 使用の上限（0〜1）。</summary>
    public double MaxCpu { get; init; } = 0.25;

    /// <summary>描画の細かさ。0 = 自動 / 1 = 等倍 / 2 = 縦横 1/2 / 3 = 縦横 1/3 で描いて拡大。</summary>
    public int RenderDivisor { get; init; }

    public static LivePolicy From(AppSettings s) => new LivePolicy
    {
        PauseWhenCovered = s.PauseWhenCovered,
        OnBattery = s.OnBattery,
        MaxCpu = Math.Clamp(s.MaxCpuPercent, 5, 100) / 100.0,
        RenderDivisor = Math.Clamp(s.RenderDivisor, 0, 3)
    };
}

internal static class DesktopCover
{
    private const int Tolerance = 8;      // 作業領域とのずれ許容(px)
    private const int PollMs = 500;

    private static readonly object Gate = new object();
    private static List<Rectangle> _covers = new List<Rectangle>();
    private static System.Threading.Timer? _timer;
    private static int _polling;
    private static volatile bool _powerLimited;

    /// <summary>バッテリー駆動中、またはバッテリーセーバーが有効。</summary>
    public static bool PowerLimited => _powerLimited;

    public static void Start()
    {
        lock (Gate)
        {
            if (_timer != null)
                return;
            _timer = new System.Threading.Timer(_ => Poll(), null, 0, PollMs);
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _timer?.Dispose();
            _timer = null;
            _covers = new List<Rectangle>();
        }
    }

    /// <summary>
    /// area（そのモニターの作業領域）が、最大化／全画面のウィンドウですっぽり隠れているか。
    /// 隠れているときはデスクトップは見えないので、描画しなくてよい。
    /// </summary>
    public static bool IsCovered(Rectangle area)
    {
        if (area.Width <= 0 || area.Height <= 0)
            return false;

        Start();

        lock (Gate)
        {
            foreach (Rectangle r in _covers)
            {
                if (r.Left <= area.Left + Tolerance
                    && r.Top <= area.Top + Tolerance
                    && r.Right >= area.Right - Tolerance
                    && r.Bottom >= area.Bottom - Tolerance)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static void Poll()
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0)
            return;

        try
        {
            UpdatePower();

            var list = new List<Rectangle>();
            uint myPid = (uint)Environment.ProcessId;
            var cls = new StringBuilder(128);

            W.EnumWindows((hwnd, _) =>
            {
                try
                {
                    Inspect(hwnd, myPid, cls, list);
                }
                catch (Exception)
                {
                }
                return true;
            }, IntPtr.Zero);

            lock (Gate)
                _covers = list;
        }
        catch (Exception ex)
        {
            AppLog.WriteThrottled("cover-poll", $"画面の隠れ判定に失敗: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private static void UpdatePower()
    {
        if (W.GetSystemPowerStatus(out W.SYSTEM_POWER_STATUS st))
        {
            bool battery = st.ACLineStatus == 0;
            bool saver = (st.SystemStatusFlag & 1) != 0;
            _powerLimited = battery || saver;
        }
    }

    private static void Inspect(IntPtr hwnd, uint myPid, StringBuilder cls, List<Rectangle> list)
    {
        if (!W.IsWindowVisible(hwnd) || W.IsIconic(hwnd))
            return;

        // ツールウィンドウ・フォーカスを奪わないオーバーレイ・クリックが素通りするウィンドウは、
        // 「デスクトップを隠している」とは見なさない。
        long ex = W.GetWindowLongPtr(hwnd, W.GWL_EXSTYLE).ToInt64();
        if ((ex & (W.WS_EX_TOOLWINDOW | W.WS_EX_NOACTIVATE | W.WS_EX_TRANSPARENT)) != 0)
            return;

        W.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == myPid)
            return;

        // 仮想デスクトップ外／サスペンド中の UWP などは「cloaked」になっていて、実際には見えない。
        if (W.DwmGetWindowAttribute(hwnd, W.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return;

        cls.Clear();
        W.GetClassName(hwnd, cls, cls.Capacity);
        switch (cls.ToString())
        {
            case "Progman":
            case "WorkerW":
            case "Shell_TrayWnd":
            case "Shell_SecondaryTrayWnd":
                return;
        }

        W.RECT rc;
        if (W.DwmGetWindowAttributeRect(hwnd, W.DWMWA_EXTENDED_FRAME_BOUNDS, out rc, Marshal.SizeOf<W.RECT>()) != 0
            && !W.GetWindowRect(hwnd, out rc))
        {
            return;
        }

        int w = rc.Right - rc.Left;
        int h = rc.Bottom - rc.Top;
        if (w < 400 || h < 300)
            return; // 小さなウィンドウではモニターを隠せない

        list.Add(Rectangle.FromLTRB(rc.Left, rc.Top, rc.Right, rc.Bottom));
    }

    private static class W
    {
        public const int GWL_EXSTYLE = -20;
        public const long WS_EX_TRANSPARENT = 0x00000020L;
        public const long WS_EX_TOOLWINDOW = 0x00000080L;
        public const long WS_EX_NOACTIVATE = 0x08000000L;
        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        public const int DWMWA_CLOAKED = 14;

        public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        public static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int attribute, out RECT value, int size);

        [DllImport("kernel32.dll")]
        public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
    }
}

/// <summary>
/// フレーム間の待ち。高精度ウェイタブルタイマーを使うので、
/// timeBeginPeriod でシステム全体のタイマー精度を上げずに済む（待機中の消費電力が下がる）。
/// 使えない環境では Thread.Sleep に戻る。
/// </summary>
internal sealed class PrecisionWaiter : IDisposable
{
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;

    private IntPtr _handle = IntPtr.Zero;

    public PrecisionWaiter()
    {
        try
        {
            _handle = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        }
        catch (Exception)
        {
            _handle = IntPtr.Zero;
        }
    }

    public void Wait(double seconds)
    {
        if (seconds <= 0.0)
            return;

        if (_handle != IntPtr.Zero)
        {
            long due = -(long)(seconds * 10000000.0); // 負の値 = 相対時間(100ns 単位)
            if (due == 0)
                due = -1;

            if (SetWaitableTimer(_handle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                WaitForSingleObject(_handle, (uint)Math.Ceiling(seconds * 1000.0) + 100u);
                return;
            }
        }

        Thread.Sleep(Math.Max(1, (int)Math.Round(seconds * 1000.0)));
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr hTimer, ref long lpDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}