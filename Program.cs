using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Devices.Geolocation;
using Windows.Media.Control;

// ============================================================
// AuraBack（全面書き直し版）
//
// ・タスクトレイ常駐。再生中の曲のジャケットをデスクトップ背面に表示
// ・曲の切り替えは「画面全体の1回のクロスフェード」
// ・終了時は壁紙ウィンドウを即座に隠す（元の壁紙は変更しない）
//
// 設計メモ
//  1. すべてのフレームは「DIBセクション + それを直接指すGDI+ Bitmap」(Surface)。
//     描画した内容がそのままGDIの合成元になるので、
//     「描く前の空画像をコピーしてしまう」ことが構造上起こらない。
//  2. 画面に出す前に、合成結果を1枚のバックバッファ(Surface)に作る。
//     途中で次の曲が来ても、そのバックバッファを起点に切り替えられる。
//  3. 時計・バッテリーは測定したフォント高さから配置を計算する（重ならない）。
// ============================================================

internal static class Program
{
    private static volatile TrayApp? _app;
    private static readonly Native.ConsoleCtrlHandler ConsoleHandler = HandleConsoleControl;

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(
            true,
            @"Local\AuraBack.SingleInstance",
            out bool createdNew);

        if (!createdNew)
            return;

        Autostart.MigrateOldName();

        // 壁紙は「見えれば十分」なアプリ。前面のアプリ（ブラウザやゲーム）と CPU を取り合わないよう、
        // プロセスの優先度を一段下げておく（2 コアの非力な CPU ほど効く）。
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception)
        {
        }

        // ターミナルから起動した場合は親コンソールの Ctrl+C / 閉じるを拾う。
        // デスクトップから起動した場合は AttachConsole が失敗するだけなので問題ない。
        bool consoleAttached = false;
        bool controlHandlerRegistered = false;
        int consoleAttachError = 0;
        int handlerRegisterError = 0;
        try
        {
            consoleAttached = Native.AttachConsole(Native.ATTACH_PARENT_PROCESS);
            if (!consoleAttached)
                consoleAttachError = Marshal.GetLastWin32Error();

            controlHandlerRegistered = Native.SetConsoleCtrlHandler(ConsoleHandler, true);
            if (!controlHandlerRegistered)
                handlerRegisterError = Marshal.GetLastWin32Error();
        }
        catch
        {
            // コンソールがない環境では通常どおりトレイから終了できる。
        }

        AppLog.Reset();
        AppLog.Write($"Console attach={consoleAttached} (error={consoleAttachError}), ctrl-handler={controlHandlerRegistered} (error={handlerRegisterError})");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            AppLog.Write($"ThreadException: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Write($"UnhandledException: {e.ExceptionObject}");

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            _app?.RequestExitFromExternalSignal();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            var app = new TrayApp();
            _app = app;
            Application.Run(app);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            Native.SetConsoleCtrlHandler(ConsoleHandler, false);
            _app = null;
        }
    }

    private static bool HandleConsoleControl(uint controlType)
    {
        // CTRL_C / CTRL_BREAK / コンソールウィンドウの× / ログオフ / シャットダウン
        if (controlType != Native.CTRL_C_EVENT
            && controlType != Native.CTRL_BREAK_EVENT
            && controlType != Native.CTRL_CLOSE_EVENT
            && controlType != Native.CTRL_LOGOFF_EVENT
            && controlType != Native.CTRL_SHUTDOWN_EVENT)
        {
            return false;
        }

        AppLog.Write($"Win32 console control received: type={controlType}");
        TrayApp? app = _app;
        if (app != null)
            app.RequestExitFromExternalSignal();
        else
            AppLog.Write("Win32 console control received before TrayApp initialization");
        return true;
    }
}

// ============================================================
// 簡易ログ（%TEMP%\AuraBack.log）
// ============================================================

internal static class AppLog
{
    private static readonly object Gate = new object();
    private static readonly Dictionary<string, double> LastThrottled = new Dictionary<string, double>();

    public static readonly string FilePath =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AuraBack.log");

    public static void Reset()
    {
        try
        {
            // 大きくなりすぎていたら作り直す
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 512 * 1024)
                File.Delete(FilePath);
        }
        catch (Exception)
        {
        }

        Write("---- start ----");
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(
                    FilePath,
                    $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>描画ループなど高頻度の場所用。同じキーは5秒に1回だけ記録する。</summary>
    public static void WriteThrottled(string key, string message)
    {
        double now = AppClock.Seconds;
        lock (Gate)
        {
            if (LastThrottled.TryGetValue(key, out double last) && now - last < 5.0)
                return;
            LastThrottled[key] = now;
        }

        Write(message);
    }
}

internal static class AppClock
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();

    public static double Seconds => Watch.Elapsed.TotalSeconds;
}

// ============================================================
// Win32
// ============================================================

internal static class Native
{
    public const int GWL_STYLE = -16;
    public const long WS_POPUP = 0x80000000L;
    public const long WS_CHILD = 0x40000000L;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint WM_SETTINGCHANGE = 0x001A;
    public const uint SMTO_ABORTIFHUNG = 0x0002;
    public static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);

    public const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;
    public const uint CTRL_C_EVENT = 0;
    public const uint CTRL_BREAK_EVENT = 1;
    public const uint CTRL_CLOSE_EVENT = 2;
    public const uint CTRL_LOGOFF_EVENT = 5;
    public const uint CTRL_SHUTDOWN_EVENT = 6;
    public const int SW_HIDE = 0;

    public const uint BI_RGB = 0;
    public const uint DIB_RGB_COLORS = 0;
    public const int SRCCOPY = 0x00CC0020;
    public const int HALFTONE = 4;
    public const byte AC_SRC_OVER = 0;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate bool ConsoleCtrlHandler(uint controlType);

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint usage,
        out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    public static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool BitBlt(
        IntPtr hdcDest, int xDest, int yDest, int width, int height,
        IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int widthDest, int heightDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int widthSrc, int heightSrc, int rop);

    [DllImport("msimg32.dll", SetLastError = true)]
    public static extern bool AlphaBlend(
        IntPtr hdcDest, int xDest, int yDest, int widthDest, int heightDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int widthSrc, int heightSrc,
        BLENDFUNCTION blendFunction);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler handler, bool add);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(
        IntPtr hWndParent,
        IntPtr hWndChildAfter,
        string? lpszClass,
        string? lpszWindow);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    public static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll")]
    public static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("winmm.dll")]
    public static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    public static extern uint timeEndPeriod(uint uPeriod);
}

// ============================================================
// Surface
//   DIBセクションと、そのピクセルを直接指す GDI+ Bitmap を一体にしたもの。
//   ・GDI+ で描いた内容は、そのまま GDI(BitBlt / AlphaBlend) の合成元になる
//   ・別途コピーを持たないので「コピー時点の内容が古い」問題が起きない
//   ・内容は常に不透明(alpha=255)として扱う
// ============================================================

internal sealed class Surface : IDisposable
{
    private IntPtr _bitmapHandle;
    private IntPtr _previousObject;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public IntPtr Dc { get; private set; }

    /// <summary>同じピクセルを指す GDI+ Bitmap（描画用）。</summary>
    public Bitmap Bmp { get; private set; } = null!;

    public Size Size => new Size(Width, Height);

    public Surface(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);

        Dc = Native.CreateCompatibleDC(IntPtr.Zero);
        if (Dc == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC failed");

        try
        {
            var info = new Native.BITMAPINFO
            {
                bmiHeader = new Native.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                    biWidth = Width,
                    biHeight = -Height, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = Native.BI_RGB
                }
            };

            _bitmapHandle = Native.CreateDIBSection(
                Dc, ref info, Native.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (_bitmapHandle == IntPtr.Zero || bits == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateDIBSection failed");

            _previousObject = Native.SelectObject(Dc, _bitmapHandle);

            // DIB のメモリを直接 GDI+ Bitmap として使う（stride = width * 4）。
            Bmp = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppPArgb, bits);

            using var g = Graphics.FromImage(Bmp);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.Black);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Graphics CreateGraphics() => Graphics.FromImage(Bmp);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // GDI+ Bitmap は DIB のメモリを参照しているので、必ず先に解放する。
        Bmp?.Dispose();

        if (Dc != IntPtr.Zero && _previousObject != IntPtr.Zero
            && _previousObject != new IntPtr(-1))
        {
            Native.SelectObject(Dc, _previousObject);
        }
        if (_bitmapHandle != IntPtr.Zero)
            Native.DeleteObject(_bitmapHandle);
        if (Dc != IntPtr.Zero)
            Native.DeleteDC(Dc);

        _bitmapHandle = IntPtr.Zero;
        _previousObject = IntPtr.Zero;
        Dc = IntPtr.Zero;
    }
}

// ============================================================
// 文字行（影つき文字を描いた透過画像。長い場合は時間ベースでスクロール）
// ============================================================

internal sealed class TextLine : IDisposable
{
    private const double HoldSec = 2.0;   // スクロール開始前・1周ごとの停止時間

    public Bitmap Strip { get; }      // 文字（影つき）を描いた透過画像
    public int Pad { get; }           // Strip の余白（影・にじみ用）
    public Rectangle Box { get; }     // 画面上の表示枠（クリップ領域）
    public int TextWidth { get; }     // 文字の実幅
    public int Gap { get; }           // ループ時の文字間の空き
    public float Speed { get; }       // px/秒

    public bool Overflow => TextWidth > Box.Width;

    public TextLine(Bitmap strip, int pad, Rectangle box, int textWidth, int gap, float speed)
    {
        Strip = strip;
        Pad = pad;
        Box = box;
        TextWidth = textWidth;
        Gap = gap;
        Speed = speed;
    }

    /// <summary>経過秒 t におけるスクロール量(px)</summary>
    public float GetOffset(double t)
    {
        if (!Overflow || t <= 0)
            return 0f;

        double cycleLen = TextWidth + Gap;
        double period = HoldSec + cycleLen / Speed;
        double phase = t % period;

        if (phase < HoldSec)
            return 0f;

        return (float)((phase - HoldSec) * Speed);
    }

    public void Dispose() => Strip.Dispose();
}

// ============================================================
// 1画面ぶんのフレーム
//   Surface : 背景・ジャケット・固定の装飾（完成済みの不透明画像）
//   Lines   : 曲名など。クロスフェード・スクロールのため別レイヤーで持つ
// ============================================================

internal sealed class Frame : IDisposable
{
    public Surface Surface { get; }
    public List<TextLine> Lines { get; } = new List<TextLine>();

    /// <summary>Windows 本来の壁紙を表すフレーム（時計・バッテリーは出さない）。</summary>
    public bool IsOriginal { get; }

    /// <summary>このフレームが表示されているときの時計・バッテリーの不透明度。</summary>
    public float HudOpacity { get; set; }

    /// <summary>スクロールの基準時刻（AppClock 秒）。フェード完了後から動き出す。</summary>
    public double MarqueeStart { get; set; }

    /// <summary>設定されている間、文字のスクロールをこの時刻で止める。</summary>
    public double? FreezeAt { get; set; }

    public Frame(Surface surface, bool isOriginal = false)
    {
        Surface = surface;
        IsOriginal = isOriginal;
        HudOpacity = isOriginal ? 0f : 1f;
    }

    /// <summary>スクロールする行がある領域（無ければ Empty）</summary>
    public Rectangle MarqueeArea
    {
        get
        {
            Rectangle area = Rectangle.Empty;
            foreach (TextLine line in Lines)
            {
                if (!line.Overflow)
                    continue;

                area = area.IsEmpty ? line.Box : Rectangle.Union(area, line.Box);
            }
            return area;
        }
    }

    public void Dispose()
    {
        foreach (TextLine line in Lines)
            line.Dispose();
        Lines.Clear();
        Surface.Dispose();
    }
}

// ============================================================
// フォント
// ============================================================

internal static class Fonts
{
    private static readonly string JapaneseFamily;
    private static readonly string LatinFamily;

    static Fonts()
    {
        JapaneseFamily = Resolve(new[] { "Noto Sans JP", "Noto Sans CJK JP", "Yu Gothic UI", "Meiryo UI" });
        LatinFamily = Resolve(new[] { "Inter", "Segoe UI" });
        AppLog.Write($"Fonts: Latin={LatinFamily}, Japanese={JapaneseFamily}");
    }

    private static string Resolve(string[] preferred)
    {
        try
        {
            using var installed = new InstalledFontCollection();
            FontFamily[] families = installed.Families;
            try
            {
                foreach (string name in preferred)
                {
                    foreach (FontFamily family in families)
                    {
                        if (string.Equals(family.Name, name, StringComparison.OrdinalIgnoreCase))
                            return family.Name;
                    }
                }
            }
            finally
            {
                foreach (FontFamily family in families)
                    family.Dispose();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"フォント検索に失敗: {ex.Message}");
        }
        return preferred[preferred.Length - 1];
    }

    public static Font Japanese(float px, FontStyle style) => Create(JapaneseFamily, px, style);

    public static Font Latin(float px, FontStyle style) => Create(LatinFamily, px, style);

    /// <summary>日本語を含む文字列は日本語フォント、それ以外は英数字フォント。</summary>
    public static Font ForText(string text, float px, FontStyle style) =>
        ContainsJapanese(text) ? Japanese(px, style) : Latin(px, style);

    private static Font Create(string familyName, float px, FontStyle requested)
    {
        px = Math.Max(1f, px);
        try
        {
            using var family = new FontFamily(familyName);
            FontStyle style = family.IsStyleAvailable(requested)
                ? requested
                : (family.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular : FontStyle.Bold);
            return new Font(family, px, style, GraphicsUnit.Pixel);
        }
        catch
        {
            return new Font("Segoe UI", px, requested, GraphicsUnit.Pixel);
        }
    }

    private static bool ContainsJapanese(string value)
    {
        foreach (char c in value)
        {
            if ((c >= '\u3040' && c <= '\u30ff')
                || (c >= '\u3400' && c <= '\u9fff')
                || (c >= '\uff66' && c <= '\uff9d'))
                return true;
        }
        return false;
    }
}

// ============================================================
// ジャケットの配置（描画側と時計・バッテリー側で共有する）
// ============================================================

internal static class ArtLayout
{
    public const float RightMarginRatio = 0.10f;

    /// <summary>ジャケットを収める最大サイズ。一時停止中は少し小さくする。</summary>
    public static void GetArtBox(int width, int height, bool paused, out float maxW, out float maxH)
    {
        maxW = width * (paused ? 0.265f : 0.34f);
        maxH = height * (paused ? 0.35f : 0.45f);
    }

    public static float GetAreaTop(int height, float maxArtH) =>
        (height - maxArtH) / 2f - height * 0.07f;

    /// <summary>再生中にジャケットの上端が来る最小のY（これより上に時計を置けば重ならない）。</summary>
    public static float GetPlayingArtTop(int width, int height)
    {
        GetArtBox(width, height, false, out _, out float maxH);
        return GetAreaTop(height, maxH);
    }

    public static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();

        radius = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
        if (radius < 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }

        float d = radius * 2f;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

// ============================================================
// フレームの描画
// ============================================================

internal static class Renderer
{
    /// <summary>曲のフレームを作る。art が null の場合はプレースホルダーのジャケット。</summary>
    public static Frame RenderTrack(
        Image? art,
        string title,
        string artist,
        string album,
        int width,
        int height,
        bool paused)
    {
        var surface = new Surface(width, height);
        var frame = new Frame(surface);

        try
        {
            using (Graphics g = surface.CreateGraphics())
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                DrawBackground(g, art, width, height);

                // ------------------------------------------------
                // ジャケット（縦横比を保って配置）
                // ------------------------------------------------
                float srcW = art?.Width ?? 1f;
                float srcH = art?.Height ?? 1f;

                ArtLayout.GetArtBox(width, height, paused, out float maxArtW, out float maxArtH);
                float fit = Math.Min(maxArtW / srcW, maxArtH / srcH);
                float artW = srcW * fit;
                float artH = srcH * fit;

                float artX = width - artW - width * ArtLayout.RightMarginRatio;
                float areaTop = ArtLayout.GetAreaTop(height, maxArtH);
                float artY = areaTop + (maxArtH - artH) / 2f;

                float cornerRadius = Math.Min(artW, artH) * 0.045f;
                var artRect = new RectangleF(artX, artY, artW, artH);

                DrawArtShadow(g, artRect, cornerRadius);

                using (GraphicsPath artPath = ArtLayout.RoundedRect(artRect, cornerRadius))
                {
                    g.SetClip(artPath);

                    if (art != null)
                    {
                        using var attrs = new ImageAttributes();
                        attrs.SetWrapMode(WrapMode.TileFlipXY);
                        g.DrawImage(
                            art,
                            Rectangle.Round(artRect),
                            0, 0, art.Width, art.Height,
                            GraphicsUnit.Pixel,
                            attrs);
                    }
                    else
                    {
                        DrawPlaceholderArt(g, artRect);
                    }

                    // 停止中はジャケット全体を暗くして、再生中との違いをはっきりさせる。
                    if (paused)
                    {
                        using var dimBrush = new SolidBrush(Color.FromArgb(112, 5, 7, 12));
                        g.FillPath(dimBrush, artPath);
                    }

                    g.ResetClip();

                    using var borderPen = new Pen(
                        Color.FromArgb(paused ? 42 : 75, 255, 255, 255), 1.5f);
                    g.DrawPath(borderPen, artPath);
                }

                if (paused)
                    DrawPausedOverlay(g, artRect, height);

                // ------------------------------------------------
                // 文字行（はみ出す行はスクロール対象）
                // ------------------------------------------------
                float textLeft = artX + 4f;
                float boxW = Math.Max(artW - 8f, height * 0.30f);
                float maxRight = width * 0.97f;
                if (textLeft + boxW > maxRight)
                    boxW = maxRight - textLeft;
                boxW = Math.Max(40f, boxW);

                float titleY = artY + artH + height * 0.025f;

                using Font titleFont = Fonts.ForText(title, height * 0.029f, FontStyle.Bold);
                using Font artistFont = Fonts.ForText(artist, height * 0.019f, FontStyle.Regular);
                using Font albumFont = Fonts.ForText(album, height * 0.017f, FontStyle.Regular);

                using var measureBmp = new Bitmap(1, 1);
                using Graphics mg = Graphics.FromImage(measureBmp);
                mg.TextRenderingHint = TextRenderingHint.AntiAlias;

                TextLine titleLine = CreateTextLine(
                    mg, title, titleFont, Color.FromArgb(248, 255, 255, 255),
                    3, textLeft, titleY, boxW, height);
                frame.Lines.Add(titleLine);

                float artistY = titleY + titleLine.Strip.Height - titleLine.Pad * 2 + height * 0.006f;
                TextLine artistLine = CreateTextLine(
                    mg, artist, artistFont, Color.FromArgb(210, 235, 235, 240),
                    2, textLeft, artistY, boxW, height);
                frame.Lines.Add(artistLine);

                float albumY = artistY + artistLine.Strip.Height - artistLine.Pad * 2 + height * 0.004f;
                TextLine albumLine = CreateTextLine(
                    mg, album, albumFont, Color.FromArgb(165, 220, 220, 225),
                    2, textLeft, albumY, boxW, height);
                frame.Lines.Add(albumLine);
            }

            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    // 画面いっぱいのぼかし背景 + 暗いグラデーション
    private static void DrawBackground(Graphics g, Image? art, int width, int height)
    {
        const int smallW = 36;
        int smallH = Math.Max(1, (int)Math.Round(smallW * (float)height / width));

        using (var tiny = new Bitmap(smallW, smallH, PixelFormat.Format24bppRgb))
        {
            using (Graphics tg = Graphics.FromImage(tiny))
            {
                tg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                tg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                tg.Clear(Color.FromArgb(38, 44, 70));

                if (art != null)
                {
                    // 全体を覆うように拡大して中央配置
                    float scale = Math.Max((float)smallW / art.Width, (float)smallH / art.Height);
                    float dw = art.Width * scale;
                    float dh = art.Height * scale;
                    tg.DrawImage(art, (smallW - dw) / 2f, (smallH - dh) / 2f, dw, dh);
                }
                else
                {
                    using var grad = new LinearGradientBrush(
                        new Rectangle(0, 0, smallW, smallH),
                        Color.FromArgb(70, 86, 140),
                        Color.FromArgb(20, 26, 50),
                        45f);
                    tg.FillRectangle(grad, 0, 0, smallW, smallH);
                }
            }

            using var attrs = new ImageAttributes();
            attrs.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(
                tiny,
                new Rectangle(0, 0, width, height),
                0, 0, smallW, smallH,
                GraphicsUnit.Pixel,
                attrs);
        }

        using var bgGrad = new LinearGradientBrush(
            new Point(0, 0),
            new Point(0, height),
            Color.FromArgb(115, 10, 10, 14),
            Color.FromArgb(215, 5, 5, 8));
        g.FillRectangle(bgGrad, 0, 0, width, height);
    }

    internal static void DrawArtShadow(Graphics g, RectangleF artRect, float cornerRadius)
    {
        const int steps = 22;
        for (int i = steps; i >= 1; i--)
        {
            int alpha = (int)(130 * (1.0 - (double)i / steps) * 0.25);
            if (alpha <= 0)
                continue;

            using var brush = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));

            float spread = i * 2.6f;
            float offsetY = i * 2.6f;
            var rect = new RectangleF(
                artRect.X - spread / 2f,
                artRect.Y - spread / 2f + offsetY,
                artRect.Width + spread,
                artRect.Height + spread);

            using GraphicsPath path = ArtLayout.RoundedRect(rect, cornerRadius + spread * 0.2f);
            g.FillPath(brush, path);
        }
    }

    // ジャケットが取れないときの代替表示
    internal static void DrawPlaceholderArt(Graphics g, RectangleF rect)
    {
        using (var grad = new LinearGradientBrush(
            rect,
            Color.FromArgb(255, 74, 90, 150),
            Color.FromArgb(255, 20, 26, 52),
            45f))
        {
            g.FillRectangle(grad, rect);
        }

        float size = Math.Min(rect.Width, rect.Height) * 0.34f;
        var noteBox = new RectangleF(
            rect.X + (rect.Width - size) / 2f,
            rect.Y + (rect.Height - size) / 2f,
            size,
            size);
        using var noteBrush = new SolidBrush(Color.FromArgb(235, 245, 247, 255));
        DrawMusicNote(g, noteBox, noteBrush);
    }

    private static void DrawMusicNote(Graphics g, RectangleF box, Brush brush)
    {
        float stemW = Math.Max(3f, box.Width * 0.07f);
        float stemH = box.Height * 0.62f;
        float stemX = box.X + box.Width * 0.58f;
        float stemY = box.Y + box.Height * 0.08f;

        g.FillRectangle(brush, stemX, stemY, stemW, stemH);                         // 棒
        g.FillRectangle(brush, stemX, stemY, box.Width * 0.30f, stemW * 1.2f);      // 旗
        g.FillEllipse(
            brush,
            stemX - box.Width * 0.34f,
            stemY + stemH - stemW * 1.2f,
            box.Width * 0.44f,
            box.Height * 0.30f);                                                    // 玉
    }

    /// <summary>一時停止中のジャケット中央に、控えめな一時停止マークを描く。</summary>
    private static void DrawPausedOverlay(Graphics g, RectangleF artRect, int screenHeight)
    {
        float centerX = artRect.Left + artRect.Width / 2f;
        float centerY = artRect.Top + artRect.Height / 2f;
        float iconHeight = Math.Min(artRect.Width, artRect.Height) * 0.19f;
        float barWidth = Math.Max(5f, iconHeight * 0.22f);
        float barGap = barWidth * 0.65f;
        float totalWidth = barWidth * 2f + barGap;
        float top = centerY - iconHeight / 2f;

        using (var pauseBrush = new SolidBrush(Color.FromArgb(225, 245, 247, 255)))
        {
            FillRounded(g, pauseBrush,
                new RectangleF(centerX - totalWidth / 2f, top, barWidth, iconHeight), barWidth * 0.25f);
            FillRounded(g, pauseBrush,
                new RectangleF(centerX - totalWidth / 2f + barWidth + barGap, top, barWidth, iconHeight), barWidth * 0.25f);
        }

        using Font font = Fonts.Japanese(Math.Max(12f, screenHeight * 0.012f), FontStyle.Bold);
        using var brush = new SolidBrush(Color.FromArgb(225, 245, 247, 255));
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        var labelRect = new RectangleF(
            artRect.Left,
            centerY + iconHeight * 0.70f,
            artRect.Width,
            Math.Max(24f, screenHeight * 0.025f));
        g.DrawString("PAUSED", font, brush, labelRect, format);
    }

    private static void FillRounded(Graphics g, Brush brush, RectangleF rect, float radius)
    {
        using GraphicsPath path = ArtLayout.RoundedRect(rect, radius);
        g.FillPath(brush, path);
    }

    /// <summary>
    /// 1行ぶんの文字（影つき）を透過画像に描いて TextLine にする。
    /// 枠からはみ出すかどうかは TextLine.Overflow で判定される。
    /// </summary>
    private static TextLine CreateTextLine(
        Graphics measure,
        string text,
        Font font,
        Color color,
        int shadowDy,
        float x,
        float y,
        float boxW,
        int screenHeight)
    {
        using var sf = new StringFormat(StringFormat.GenericTypographic);
        sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;

        SizeF size = measure.MeasureString(text, font, PointF.Empty, sf);
        int textW = Math.Max(1, (int)Math.Ceiling(size.Width));
        int textH = Math.Max(1, (int)Math.Ceiling(size.Height));

        const int pad = 6;

        var strip = new Bitmap(textW + pad * 2, textH + pad * 2, PixelFormat.Format32bppPArgb);
        using (Graphics sg = Graphics.FromImage(strip))
        {
            sg.Clear(Color.Transparent);
            sg.TextRenderingHint = TextRenderingHint.AntiAlias;

            using var shadowBrush = new SolidBrush(Color.FromArgb(150, 0, 0, 0));
            using var textBrush = new SolidBrush(color);

            sg.DrawString(text, font, shadowBrush, new PointF(pad + 2, pad + shadowDy), sf);
            sg.DrawString(text, font, textBrush, new PointF(pad, pad), sf);
        }

        var box = new Rectangle(
            (int)Math.Round(x),
            (int)Math.Round(y) - pad,
            (int)Math.Round(boxW),
            strip.Height);

        int gap = (int)(screenHeight * 0.12f);   // ループ時の空き
        float speed = screenHeight * 0.07f;      // スクロール速度(px/秒)

        return new TextLine(strip, pad, box, textW, gap, speed);
    }

    /// <summary>再生セッションがないときに表示する待機画面。</summary>
    public static Frame RenderIdle(int width, int height)
    {
        var surface = new Surface(width, height);
        var frame = new Frame(surface);

        try
        {
            using Graphics g = surface.CreateGraphics();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            using (var background = new LinearGradientBrush(
                new Point(0, 0), new Point(width, height),
                Color.FromArgb(255, 18, 24, 43),
                Color.FromArgb(255, 5, 8, 16)))
            {
                g.FillRectangle(background, 0, 0, width, height);
            }

            // 背景に控えめな光のにじみ
            using (var glowPath = new GraphicsPath())
            {
                var glowRect = new RectangleF(width * 0.12f, height * 0.10f, width * 0.62f, height * 0.82f);
                glowPath.AddEllipse(glowRect);
                using var glow = new PathGradientBrush(glowPath)
                {
                    CenterColor = Color.FromArgb(42, 95, 115, 190),
                    SurroundColors = new[] { Color.FromArgb(0, 20, 28, 55) }
                };
                g.FillEllipse(glow, glowRect);
            }

            // レコード風の円形アイコン
            float discSize = height * 0.42f;
            var discRect = new RectangleF(
                width * 0.28f - discSize / 2f,
                height * 0.50f - discSize / 2f,
                discSize,
                discSize);
            using (var discBrush = new LinearGradientBrush(
                discRect,
                Color.FromArgb(255, 53, 65, 105),
                Color.FromArgb(255, 12, 17, 31),
                45f))
            {
                g.FillEllipse(discBrush, discRect);
            }

            using (var ringPen = new Pen(Color.FromArgb(50, 210, 220, 255), Math.Max(1f, height * 0.0012f)))
            {
                for (int i = 1; i <= 5; i++)
                {
                    float inset = discSize * (0.10f + i * 0.075f);
                    g.DrawEllipse(
                        ringPen,
                        discRect.X + inset,
                        discRect.Y + inset,
                        discRect.Width - inset * 2f,
                        discRect.Height - inset * 2f);
                }
            }

            float centerSize = discSize * 0.34f;
            var centerRect = new RectangleF(
                discRect.X + (discSize - centerSize) / 2f,
                discRect.Y + (discSize - centerSize) / 2f,
                centerSize,
                centerSize);
            using (var centerBrush = new LinearGradientBrush(
                centerRect,
                Color.FromArgb(255, 121, 139, 235),
                Color.FromArgb(255, 72, 83, 160),
                45f))
            {
                g.FillEllipse(centerBrush, centerRect);
            }

            var noteBox = new RectangleF(
                centerRect.X + centerRect.Width * 0.22f,
                centerRect.Y + centerRect.Height * 0.20f,
                centerRect.Width * 0.56f,
                centerRect.Height * 0.60f);
            using (var noteBrush = new SolidBrush(Color.FromArgb(245, 248, 249, 255)))
                DrawMusicNote(g, noteBox, noteBrush);

            float textX = width * 0.54f;
            float textW = width * 0.36f;
            using Font kickerFont = Fonts.Japanese(Math.Max(12f, height * 0.014f), FontStyle.Bold);
            using Font titleFont = Fonts.Japanese(Math.Max(24f, height * 0.045f), FontStyle.Bold);
            using Font bodyFont = Fonts.Japanese(Math.Max(14f, height * 0.019f), FontStyle.Regular);
            using var kickerBrush = new SolidBrush(Color.FromArgb(185, 157, 174, 235));
            using var titleBrush = new SolidBrush(Color.FromArgb(248, 245, 247, 255));
            using var bodyBrush = new SolidBrush(Color.FromArgb(175, 205, 211, 230));

            g.DrawString("AURABACK", kickerFont, kickerBrush, new PointF(textX, height * 0.365f));
            g.DrawString("再生待機中", titleFont, titleBrush, new PointF(textX, height * 0.415f));
            g.DrawString(
                "音楽を再生すると、ここに表示されます",
                bodyFont,
                bodyBrush,
                new RectangleF(textX, height * 0.505f, textW, height * 0.06f));

            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }
}

// ============================================================
// 時計・バッテリー表示
//   フォントの実測高さから各行の位置を決めるので、文字同士が重ならない。
//   ジャケットの真上に置き、収まらない場合は全体を縮小する。
// ============================================================

internal sealed class HudRenderer : IDisposable
{
    private struct PowerInfo
    {
        public bool HasBattery;
        public bool Charging;
        public bool PluggedIn;
        public bool PercentKnown;
        public float Level;
        public string PercentText;
        public string StateText;
    }

    private static readonly string[] Weekdays = { "日", "月", "火", "水", "木", "金", "土" };

    private readonly Font _dateFont;
    private readonly Font _timeFont;
    private readonly Font _percentFont;
    private readonly Font _stateFont;
    private readonly StringFormat _format;

    private readonly float _left;
    private readonly float _dateY;
    private readonly float _timeY;
    private readonly float _rowY;
    private readonly float _shadow;
    private readonly float _bodyW;
    private readonly float _bodyH;
    private readonly float _nubW;
    private readonly float _iconGap;
    private readonly float _iconCenterY;
    private readonly float _stateGap;
    private readonly float _stateOffsetY;

    private PowerInfo _power;
    private double _powerStamp = double.NegativeInfinity;

    /// <summary>この表示が使う領域（毎秒の再描画範囲）。</summary>
    public Rectangle Bounds { get; }

    public HudRenderer(Size canvas)
    {
        float w = canvas.Width;
        float h = canvas.Height;

        float rightMargin = Math.Max(12f, w * ArtLayout.RightMarginRatio);
        float areaW = Math.Max(120f, Math.Min(w * 0.34f, w - rightMargin - 12f));
        float left = Math.Max(12f, w - rightMargin - areaW);
        float top = Math.Max(8f, h * 0.055f);

        // ジャケットの上端（再生中の最小値）より上に収める。
        float bottomLimit = ArtLayout.GetPlayingArtTop(canvas.Width, canvas.Height) - h * 0.015f;
        float avail = Math.Max(48f, bottomLimit - top);

        float scale = 1f;
        Font date;
        Font time;
        Font percent;
        Font state;
        float gapA;
        float gapB;
        float total;
        int tries = 0;

        while (true)
        {
            date = Fonts.Japanese(Math.Max(12f, h * 0.0175f) * scale, FontStyle.Bold);
            time = Fonts.Latin(Math.Max(26f, h * 0.048f) * scale, FontStyle.Bold);
            percent = Fonts.Latin(Math.Max(16f, h * 0.027f) * scale, FontStyle.Bold);
            state = Fonts.Japanese(Math.Max(10f, h * 0.0135f) * scale, FontStyle.Regular);

            gapA = h * 0.002f * scale;
            gapB = h * 0.006f * scale;
            float probeBodyH = Math.Max(12f, percent.Size * 0.62f);
            float rowH = Math.Max(percent.Height, probeBodyH + 2f);
            total = date.Height + gapA + time.Height + gapB + rowH;

            if (total <= avail || scale <= 0.56f || tries >= 3)
                break;

            scale = Math.Max(0.55f, scale * (avail / total) * 0.97f);
            date.Dispose();
            time.Dispose();
            percent.Dispose();
            state.Dispose();
            tries++;
        }

        _dateFont = date;
        _timeFont = time;
        _percentFont = percent;
        _stateFont = state;

        _format = new StringFormat(StringFormat.GenericTypographic);
        _format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;

        _left = left;
        _dateY = top;
        _timeY = _dateY + date.Height + gapA;
        _rowY = _timeY + time.Height + gapB;
        _shadow = Math.Max(1f, h * 0.0015f);

        // 電池アイコン：%の数字の縦中心に合わせる
        float bodyH = Math.Max(12f, percent.Size * 0.62f);
        _bodyH = bodyH;
        _bodyW = bodyH * 1.85f;
        _nubW = Math.Max(2f, bodyH * 0.14f);
        _iconGap = bodyH * 0.5f;

        float percentAscent = AscentPx(percent);
        _iconCenterY = _rowY + percentAscent - percent.Size * 0.36f;

        // 状態テキストは%の右隣、ベースラインを揃える
        _stateGap = Math.Max(6f, state.Size * 0.8f);
        _stateOffsetY = percentAscent - AscentPx(state);

        int pad = (int)Math.Ceiling(h * 0.01f + _shadow) + 2;
        var raw = new Rectangle(
            (int)(left - pad),
            (int)(top - pad),
            (int)(areaW + pad * 2),
            (int)(total + pad * 2));
        Bounds = Rectangle.Intersect(raw, new Rectangle(Point.Empty, canvas));
    }

    private static float AscentPx(Font font)
    {
        FontFamily family = font.FontFamily;
        int em = family.GetEmHeight(font.Style);
        if (em <= 0)
            return font.Size * 0.9f;
        return family.GetCellAscent(font.Style) * font.Size / em;
    }

    private static int Alpha(int value, float opacity) =>
        Math.Clamp((int)Math.Round(value * opacity), 0, 255);

    public void Draw(Graphics g, float opacity)
    {
        opacity = Math.Clamp(opacity, 0f, 1f);
        if (opacity <= 0.001f)
            return;

        DateTime now = DateTime.Now;
        RefreshPower();
        PowerInfo power = _power;

        GraphicsState saved = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.CompositingMode = CompositingMode.SourceOver;

            string dateText = now.ToString("M月d日", CultureInfo.InvariantCulture)
                + "(" + Weekdays[(int)now.DayOfWeek] + ")";
            string timeText = now.ToString("HH:mm", CultureInfo.InvariantCulture);

            using var dateBrush = new SolidBrush(Color.FromArgb(Alpha(218, opacity), 224, 231, 246));
            using var timeBrush = new SolidBrush(Color.FromArgb(Alpha(250, opacity), 250, 251, 255));
            using var shadowBrush = new SolidBrush(Color.FromArgb(Alpha(105, opacity), 0, 0, 0));

            DrawText(g, dateText, _dateFont, dateBrush, shadowBrush, _left, _dateY);
            DrawText(g, timeText, _timeFont, timeBrush, shadowBrush, _left, _timeY);

            DrawBattery(g, power, opacity, shadowBrush);
        }
        finally
        {
            g.Restore(saved);
        }
    }

    private void DrawText(Graphics g, string text, Font font, Brush brush, Brush shadow, float x, float y)
    {
        g.DrawString(text, font, shadow, x + _shadow, y + _shadow, _format);
        g.DrawString(text, font, brush, x, y, _format);
    }

    private void DrawBattery(Graphics g, PowerInfo p, float opacity, Brush shadowBrush)
    {
        var body = new RectangleF(_left + 1f, _iconCenterY - _bodyH / 2f, _bodyW, _bodyH);
        var nub = new RectangleF(body.Right + 1f, body.Top + _bodyH * 0.31f, _nubW, _bodyH * 0.38f);
        float radius = _bodyH * 0.24f;

        using (var outline = new Pen(
            Color.FromArgb(Alpha(225, opacity), 235, 240, 252),
            Math.Max(1.5f, _bodyH * 0.09f)))
        using (GraphicsPath bodyPath = ArtLayout.RoundedRect(body, radius))
        using (GraphicsPath nubPath = ArtLayout.RoundedRect(nub, Math.Max(1f, radius * 0.45f)))
        using (var nubBrush = new SolidBrush(Color.FromArgb(Alpha(220, opacity), 235, 240, 252)))
        {
            g.DrawPath(outline, bodyPath);
            g.FillPath(nubBrush, nubPath);
        }

        if (p.HasBattery && p.PercentKnown && p.Level > 0f)
        {
            float inset = Math.Max(2f, _bodyH * 0.16f);
            var fill = new RectangleF(
                body.Left + inset,
                body.Top + inset,
                Math.Max(0f, (body.Width - inset * 2f) * p.Level),
                body.Height - inset * 2f);

            Color color = p.Level <= 0.20f ? Color.FromArgb(245, 245, 100, 110)
                : p.Charging ? Color.FromArgb(245, 113, 225, 174)
                : Color.FromArgb(245, 175, 194, 255);

            using GraphicsPath fillPath = ArtLayout.RoundedRect(
                fill, Math.Min(radius * 0.55f, fill.Height * 0.45f));
            using var fillBrush = new SolidBrush(
                Color.FromArgb(Alpha(color.A, opacity), color.R, color.G, color.B));
            g.FillPath(fillBrush, fillPath);
        }

        if (p.Charging && p.HasBattery)
        {
            float cx = body.Left + body.Width * 0.52f;
            float cy = body.Top + body.Height * 0.50f;
            float bw = body.Width * 0.22f;
            float bh = body.Height * 0.75f;
            PointF[] bolt =
            {
                new PointF(cx + bw * .1f, cy - bh * .5f),
                new PointF(cx - bw * .42f, cy + bh * .02f),
                new PointF(cx - bw * .02f, cy + bh * .02f),
                new PointF(cx - bw * .14f, cy + bh * .5f),
                new PointF(cx + bw * .45f, cy - bh * .1f),
                new PointF(cx + bw * .08f, cy - bh * .1f)
            };
            using var boltPath = new GraphicsPath();
            boltPath.AddPolygon(bolt);
            using var boltBrush = new SolidBrush(Color.FromArgb(Alpha(250, opacity), 255, 255, 255));
            g.FillPath(boltBrush, boltPath);
        }

        // 「43%」の右隣に状態テキスト。幅は実測して位置を決める。
        string percentText = p.HasBattery ? p.PercentText : "N/A";
        float percentX = nub.Right + _iconGap;
        float percentW = g.MeasureString(percentText, _percentFont, PointF.Empty, _format).Width;

        using var percentBrush = new SolidBrush(Color.FromArgb(Alpha(248, opacity), 250, 251, 255));
        using var stateBrush = new SolidBrush(Color.FromArgb(Alpha(190, opacity), 205, 213, 231));

        DrawText(g, percentText, _percentFont, percentBrush, shadowBrush, percentX, _rowY);
        DrawText(
            g, p.StateText, _stateFont, stateBrush, shadowBrush,
            percentX + percentW + _stateGap,
            _rowY + _stateOffsetY);
    }

    private void RefreshPower()
    {
        double now = AppClock.Seconds;
        if (now - _powerStamp < 0.9)
            return;
        _powerStamp = now;

        var info = new PowerInfo
        {
            HasBattery = true,
            PercentText = "--%",
            StateText = "電源状態不明"
        };

        try
        {
            PowerStatus power = SystemInformation.PowerStatus;
            BatteryChargeStatus charge = power.BatteryChargeStatus;

            info.HasBattery = charge != BatteryChargeStatus.NoSystemBattery;
            info.Charging = charge != BatteryChargeStatus.Unknown
                && (charge & BatteryChargeStatus.Charging) != 0;
            info.PluggedIn = power.PowerLineStatus == PowerLineStatus.Online;

            float raw = power.BatteryLifePercent;
            if (info.HasBattery && !float.IsNaN(raw) && !float.IsInfinity(raw) && raw >= 0f && raw <= 1f)
            {
                info.Level = raw;
                info.PercentKnown = true;
                info.PercentText = Math.Round(raw * 100f).ToString("0", CultureInfo.InvariantCulture) + "%";
            }

            if (!info.HasBattery) info.StateText = "バッテリーなし";
            else if (info.Charging) info.StateText = "充電中";
            else if (info.PluggedIn) info.StateText = "AC接続";
            else if (power.PowerLineStatus == PowerLineStatus.Offline) info.StateText = "バッテリー駆動";
        }
        catch (Exception ex)
        {
            AppLog.WriteThrottled("power", $"バッテリー状態の取得に失敗: {ex.Message}");
        }

        _power = info;
    }

    public void Dispose()
    {
        _dateFont.Dispose();
        _timeFont.Dispose();
        _percentFont.Dispose();
        _stateFont.Dispose();
        _format.Dispose();
    }
}

// ============================================================
// 壁紙ウィンドウ
//   デスクトップアイコンの背面に埋め込まれ、フレームをクロスフェードで切り替える。
//
//   描画の流れ
//     1. ComposeScene : 背景(Surface)を「バックバッファ」へ合成
//                       （フェード中は 前のフレーム + 次のフレーム×進行度）
//                       そのうえに曲名などの文字行を重ねる
//     2. OnPaint      : バックバッファを画面へ転送し、時計・バッテリーを重ねる
//
//   時計・バッテリーはバックバッファに含めない。
//   途中で次の曲が来ても、バックバッファをそのままスナップショットにできる。
// ============================================================

internal sealed class WallpaperWindow : Form
{
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    /// <summary>
    /// クロスフェード中の更新間隔。フェードは「全画面を半透明で重ねてコピー」を毎コマやるので、
    /// 60fps（16ms）だと CPU を使い切る（実測：2304×1440 で最大 30〜35%）。ぼかした背景同士の切り替えは 20fps でも滑らかに見える。
    /// （文字のスクロールは小さな範囲だけなので 16ms のまま）
    /// </summary>
    private const int FadeIntervalMs = 50;

    /// <summary>
    /// 長い曲名のスクロール中の更新間隔。以前は 16ms（約 64 回/秒）。
    /// 文字が流れる速さは時刻から計算しているので、間隔を空けても速さは変わらず、コマ数が半分になるだけ。
    /// 30 回/秒でも読み流す文字は十分滑らか（改善案：Claude #23）。
    /// </summary>
    private const int MarqueeIntervalMs = 33;

    private readonly System.Windows.Forms.Timer _timer =
        new System.Windows.Forms.Timer { Interval = 16 };

    private Frame? _from;       // フェードアウト側
    private Frame? _to;         // 現在表示中 / フェードイン側
    private Frame? _original;   // Windows 本来の壁紙
    private Surface? _back;     // 合成結果（画面と同サイズ）
    private HudRenderer? _hud;
    private Size _canvas = Size.Empty;

    private bool _fading;
    private float _eased = 1f;
    private double _fadeStart;
    private double _fadeSeconds;
    private double _lastHudRefresh;
    private int _lastHudMinute = -1;
    private Action? _onFinished;

    private readonly DesktopEmbedder _embed = new DesktopEmbedder();

    public event Action<string>? Failed;

    /// <summary>この壁紙ウィンドウが担当するモニターのデバイス名。</summary>
    public string DeviceName { get; }

    public WallpaperWindow(string deviceName)
    {
        DeviceName = deviceName;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.UserPaint
            | ControlStyles.OptimizedDoubleBuffer,
            true);

        _timer.Tick += OnTick;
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

    /// <summary>元の壁紙（表示用サイズに変換済み）を登録する。</summary>
    public void SetOriginal(Frame? frame)
    {
        if (ReferenceEquals(_original, frame))
            return;

        _original?.Dispose();
        _original = frame;
    }

    // --------------------------------------------------------
    // 表示制御
    // --------------------------------------------------------

    /// <summary>
    /// target へクロスフェードで切り替える（所有権はこのウィンドウへ移る）。
    /// target が null の場合は、元の壁紙へ戻る。
    /// フェードの途中で呼ばれたときは、その時点の見た目を起点にする。
    /// </summary>
    public void Present(Frame? target, int durationMs, Action? finished = null)
    {
        _timer.Stop();

        Frame? current = TakeCurrent();
        Frame? start = current ?? _original;
        Frame? end = target ?? _original;
        _onFinished = finished;

        AppLog.Write(
            $"Present: target={(target == null ? "original" : "frame")}, "
            + $"visible={Visible}, originalAvailable={_original != null}, ms={durationMs}");

        if (end == null || (target == null && !Visible))
        {
            Release(current);
            if (target == null && Visible)
                Hide();
            RunFinished();
            return;
        }

        if (!Visible)
        {
            if (!EnsureAttached())
            {
                Release(current);
                Release(target);
                RunFinished();
                return;
            }

            Show();
        }

        Reposition();

        double now = AppClock.Seconds;
        _to = end;
        _from = ReferenceEquals(start, end) ? null : start;

        // 切り替え中にスクロール文字が動かないよう、遷移元を固定する。
        if (_from != null && _from.FreezeAt == null)
            _from.FreezeAt = now;

        // 新しい曲の文字スクロールはクロスフェード完了後に開始。
        if (!end.IsOriginal)
        {
            end.FreezeAt = null;
            end.MarqueeStart = now + Math.Max(0, durationMs) / 1000.0;
        }

        if (_from == null || durationMs <= 0)
        {
            Release(_from);
            _from = null;
            _fading = false;
            _eased = 1f;

            ComposeScene(FullRegion());
            Invalidate();
            UpdateTimer();
            RunFinished();
            return;
        }

        _fading = true;
        _eased = 0f;
        _fadeStart = now;
        _fadeSeconds = durationMs / 1000.0;

        ComposeScene(FullRegion());
        Invalidate();

        _timer.Interval = FadeIntervalMs;
        _timer.Start();
    }

    /// <summary>
    /// コンソール制御ハンドラーなど UI スレッド以外から呼ぶ即時非表示。
    /// ShowWindow は別スレッドからも呼び出せる Win32 API。
    /// </summary>
    public void HideImmediatelyFromAnyThread()
    {
        try
        {
            if (IsHandleCreated && !IsDisposed)
                Native.ShowWindow(Handle, Native.SW_HIDE);
        }
        catch (Exception ex)
        {
            AppLog.Write($"緊急非表示に失敗: {ex.Message}");
        }
    }

    /// <summary>終了・無効化用。アニメーションを待たずに表示を外し、デスクトップから切り離す。</summary>
    public void RestoreOriginalImmediately()
    {
        HideImmediatelyFromAnyThread();
        if (Visible)
            Hide();

        _timer.Stop();
        _onFinished = null;
        _fading = false;
        _eased = 1f;

        Release(_to);
        Release(_from);
        _to = null;
        _from = null;

        // WorkerW の子として残さず、元の親・ウィンドウスタイルに戻す。
        DetachFromDesktop();
    }

    private void DetachFromDesktop() => _embed.Detach(this);

    public void Relayout()
    {
        if (!Visible)
            return;

        Reposition();
        ComposeScene(FullRegion());
        Invalidate();
    }

    private Rectangle FullRegion() => new Rectangle(Point.Empty, _canvas);

    // --------------------------------------------------------
    // アニメーション
    // --------------------------------------------------------

    private void OnTick(object? sender, EventArgs e)
    {
        try
        {
            Tick();
        }
        catch (Exception ex)
        {
            AppLog.WriteThrottled("tick", $"Tick error: {ex}");
        }
    }

    private void Tick()
    {
        if (_to == null || _back == null || !Visible)
        {
            _timer.Stop();
            return;
        }

        double now = AppClock.Seconds;

        if (_fading)
        {
            double t = _fadeSeconds <= 0
                ? 1.0
                : Math.Clamp((now - _fadeStart) / _fadeSeconds, 0.0, 1.0);

            if (t >= 1.0)
            {
                FinishFade();
                return;
            }

            // cosine ease-in-out
            _eased = (float)((1.0 - Math.Cos(Math.PI * t)) * 0.5);
            ComposeScene(FullRegion());
            Invalidate();
            return;
        }

        // 長い曲名などのスクロール領域だけを更新する。
        Rectangle marquee = _to.MarqueeArea;
        if (!marquee.IsEmpty)
        {
            ComposeScene(marquee);
            Invalidate(marquee);
        }

        // 時計・バッテリーの再描画。時計は「時:分」なので、分が変わったときだけ描き直せばよい
        // （以前は 1 秒ごとに無条件で再描画していた）。バッテリー残量の変化を拾うため、15 秒ごとにも描き直す。
        if (_to.HudOpacity > 0.001f && _hud != null)
        {
            int minute = DateTime.Now.Minute;
            if (minute != _lastHudMinute || now - _lastHudRefresh >= 15.0)
            {
                _lastHudMinute = minute;
                _lastHudRefresh = now;
                Invalidate(_hud.Bounds);
            }
        }

        UpdateTimer();
    }

    private void FinishFade()
    {
        _fading = false;
        _eased = 1f;

        Release(_from);
        _from = null;

        ComposeScene(FullRegion());
        Invalidate();
        AppLog.Write($"crossfade done: size={_canvas.Width}x{_canvas.Height}");

        UpdateTimer();
        RunFinished();
    }

    private void UpdateTimer()
    {
        bool visible = Visible && _to != null;
        bool hasMarquee = visible && !_to!.MarqueeArea.IsEmpty;
        bool hasHud = visible && _to!.HudOpacity > 0.001f;

        if (visible && (_fading || hasMarquee || hasHud))
        {
            // フェード／文字スクロールは滑らかに。時計だけのときは、次の分の切り替わり直後に起きる
            // （長くても 15 秒。バッテリー残量の確認を兼ねる）。以前は毎秒起きていた。
            int interval;
            if (_fading)
            {
                interval = FadeIntervalMs;
            }
            else if (hasMarquee)
            {
                interval = MarqueeIntervalMs;
            }
            else
            {
                DateTime n = DateTime.Now;
                int toNextMinute = 60000 - (n.Second * 1000 + n.Millisecond) + 50;
                interval = Math.Clamp(toNextMinute, 200, 15000);
            }
            if (_timer.Interval != interval)
                _timer.Interval = interval;
            if (!_timer.Enabled)
                _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void RunFinished()
    {
        Action? callback = _onFinished;
        _onFinished = null;
        callback?.Invoke();
    }

    /// <summary>現在の表示（合成済み）を1枚のフレームにして取り出し、次の切り替えの起点にする。</summary>
    private Frame? TakeCurrent()
    {
        Frame? result;

        if (_fading && _to != null && _back != null)
        {
            // 最新の合成結果を確定させ、そのままスナップショットにする。
            float hud = CurrentHudOpacity();
            ComposeScene(FullRegion());

            var snapshot = new Surface(_back.Width, _back.Height);
            Native.GdiFlush();
            Native.BitBlt(snapshot.Dc, 0, 0, _back.Width, _back.Height, _back.Dc, 0, 0, Native.SRCCOPY);
            Native.GdiFlush();

            result = new Frame(snapshot) { HudOpacity = hud };
            Release(_to);
            Release(_from);
        }
        else
        {
            result = _to;
            Release(_from);
        }

        _to = null;
        _from = null;
        _fading = false;
        _eased = 1f;
        return result;
    }

    private void Release(Frame? frame)
    {
        if (frame != null && !ReferenceEquals(frame, _original))
            frame.Dispose();
    }

    // --------------------------------------------------------
    // 描画
    // --------------------------------------------------------

    private float CurrentHudOpacity()
    {
        if (_to == null)
            return 0f;

        if (_fading && _from != null)
            return _from.HudOpacity * (1f - _eased) + _to.HudOpacity * _eased;

        return _to.HudOpacity;
    }

    /// <summary>バックバッファの指定領域を、現在の状態で作り直す。</summary>
    private void ComposeScene(Rectangle region)
    {
        if (_back == null || _to == null)
            return;

        region = Rectangle.Intersect(region, new Rectangle(Point.Empty, _canvas));
        if (region.Width <= 0 || region.Height <= 0)
            return;

        bool crossfading = _fading && _from != null;

        // --- 背景（GDI） ---
        Native.GdiFlush();
        if (crossfading)
        {
            int alpha = Math.Clamp((int)Math.Round(_eased * 255f), 0, 255);
            if (alpha >= 255)
            {
                BlitToBack(_to, region, -1);
            }
            else
            {
                BlitToBack(_from!, region, -1);
                if (alpha > 0)
                    BlitToBack(_to, region, alpha);
            }
        }
        else
        {
            BlitToBack(_to, region, -1);
        }
        Native.GdiFlush();

        // --- 文字行（GDI+） ---
        using Graphics g = _back.CreateGraphics();
        g.SetClip(region);
        g.CompositingMode = CompositingMode.SourceOver;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.HighSpeed;

        if (crossfading)
        {
            DrawLines(g, _from!, region, 1f - _eased);
            DrawLines(g, _to, region, _eased);
        }
        else
        {
            DrawLines(g, _to, region, 1f);
        }
    }

    /// <summary>
    /// frame の背景をバックバッファの region へ転送する。
    /// alpha &lt; 0 ならそのままコピー、0〜255 なら全体の透明度で重ねる。
    /// 解像度が変わった直後などサイズが違う場合は拡縮して転送する。
    /// </summary>
    private void BlitToBack(Frame frame, Rectangle r, int alpha)
    {
        Surface src = frame.Surface;
        int sx = r.X;
        int sy = r.Y;
        int sw = r.Width;
        int sh = r.Height;

        if (src.Width != _canvas.Width || src.Height != _canvas.Height)
        {
            double kx = (double)src.Width / _canvas.Width;
            double ky = (double)src.Height / _canvas.Height;
            sx = (int)Math.Floor(r.X * kx);
            sy = (int)Math.Floor(r.Y * ky);
            sw = Math.Max(1, (int)Math.Ceiling(r.Width * kx));
            sh = Math.Max(1, (int)Math.Ceiling(r.Height * ky));
            if (sx + sw > src.Width) sw = Math.Max(1, src.Width - sx);
            if (sy + sh > src.Height) sh = Math.Max(1, src.Height - sy);
        }

        bool ok;
        if (alpha < 0 || alpha >= 255)
        {
            ok = Native.StretchBlt(
                _back!.Dc, r.X, r.Y, r.Width, r.Height,
                src.Dc, sx, sy, sw, sh, Native.SRCCOPY);
        }
        else
        {
            // ピクセルごとのアルファは使わず、全体の透明度だけで合成する。
            var blend = new Native.BLENDFUNCTION
            {
                BlendOp = Native.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = (byte)alpha,
                AlphaFormat = 0
            };
            ok = Native.AlphaBlend(
                _back!.Dc, r.X, r.Y, r.Width, r.Height,
                src.Dc, sx, sy, sw, sh, blend);
        }

        if (!ok)
            AppLog.WriteThrottled("blit", $"背景の転送に失敗 (alpha={alpha}, error={Marshal.GetLastWin32Error()})");
    }

    private static ImageAttributes? CreateAlphaAttributes(float alpha)
    {
        if (alpha >= 0.9999f || alpha <= 0.0001f)
            return null;

        var attributes = new ImageAttributes();
        attributes.SetColorMatrix(
            new ColorMatrix { Matrix33 = alpha },
            ColorMatrixFlag.Default,
            ColorAdjustType.Bitmap);
        return attributes;
    }

    private static void DrawLines(Graphics g, Frame frame, Rectangle region, float opacity)
    {
        if (frame.Lines.Count == 0 || opacity <= 0.0001f)
            return;

        using ImageAttributes? attributes = CreateAlphaAttributes(opacity);

        double time = frame.FreezeAt ?? AppClock.Seconds;
        double elapsed = time - frame.MarqueeStart;

        foreach (TextLine line in frame.Lines)
        {
            if (!Rectangle.Inflate(line.Box, line.Pad, 0).IntersectsWith(region))
                continue;

            DrawLine(g, line, elapsed, attributes);
        }
    }

    private static void DrawLine(Graphics g, TextLine line, double elapsed, ImageAttributes? attributes)
    {
        GraphicsState state = g.Save();

        if (line.Overflow)
            g.SetClip(line.Box, CombineMode.Intersect);

        float offset = line.GetOffset(elapsed);
        int x = (int)Math.Round(line.Box.X - line.Pad - offset);
        DrawStrip(g, line.Strip, x, line.Box.Y, attributes);

        if (line.Overflow)
            DrawStrip(g, line.Strip, x + line.TextWidth + line.Gap, line.Box.Y, attributes);

        g.Restore(state);
    }

    private static void DrawStrip(Graphics g, Bitmap strip, int x, int y, ImageAttributes? attributes)
    {
        var destination = new Rectangle(x, y, strip.Width, strip.Height);
        if (attributes == null)
            g.DrawImage(strip, destination, 0, 0, strip.Width, strip.Height, GraphicsUnit.Pixel);
        else
            g.DrawImage(strip, destination, 0, 0, strip.Width, strip.Height, GraphicsUnit.Pixel, attributes);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // 全面を自前描画する。
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            Graphics g = e.Graphics;

            if (_back == null || _to == null)
            {
                g.Clear(Color.Black);
                return;
            }

            Rectangle clip = Rectangle.Intersect(e.ClipRectangle, new Rectangle(Point.Empty, _canvas));
            if (clip.Width <= 0 || clip.Height <= 0)
                return;

            IntPtr hdc = g.GetHdc();
            try
            {
                Native.BitBlt(hdc, clip.X, clip.Y, clip.Width, clip.Height, _back.Dc, clip.X, clip.Y, Native.SRCCOPY);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }

            float hud = CurrentHudOpacity();
            if (hud > 0.001f && _hud != null)
                _hud.Draw(g, hud);
        }
        catch (Exception ex)
        {
            AppLog.WriteThrottled("paint", $"OnPaint error: {ex}");
        }
    }

    // --------------------------------------------------------
    // デスクトップ埋め込み
    // --------------------------------------------------------

    private bool EnsureAttached()
    {
        if (_embed.IsAttached)
            return true;

        if (_embed.Attach(this))
            return true;

        Failed?.Invoke("デスクトップへの埋め込みに失敗しました。ログファイルを確認してください。");
        return false;
    }

    /// <summary>担当モニターの領域（見つからなければメインモニター）。</summary>
    public Rectangle ResolveBounds()
    {
        foreach (Screen s in Screen.AllScreens)
        {
            if (string.Equals(s.DeviceName, DeviceName, StringComparison.OrdinalIgnoreCase))
                return s.Bounds;
        }
        return Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
    }

    /// <summary>画面サイズに合わせてバックバッファ等を用意し、ウィンドウを担当モニターに配置する。</summary>
    private void Reposition()
    {
        Rectangle bounds = ResolveBounds();

        if (_back == null || _canvas != bounds.Size)
        {
            _canvas = bounds.Size;

            _back?.Dispose();
            _back = new Surface(_canvas.Width, _canvas.Height);
            Native.SetStretchBltMode(_back.Dc, Native.HALFTONE);

            _hud?.Dispose();
            _hud = new HudRenderer(_canvas);
        }

        _embed.Place(this, bounds);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();

            Release(_to);
            Release(_from);
            _to = null;
            _from = null;

            _original?.Dispose();
            _original = null;

            _hud?.Dispose();
            _hud = null;
            _back?.Dispose();
            _back = null;
        }

        base.Dispose(disposing);
    }
}

// ============================================================
// 再生中の曲の情報
// ============================================================

internal sealed class TrackSnapshot
{
    public string Title { get; }
    public string Artist { get; }
    public string Album { get; }
    public byte[]? Art { get; }
    public string ArtHash { get; }

    public TrackSnapshot(string title, string artist, string album, byte[]? art)
    {
        Title = title;
        Artist = artist;
        Album = album;
        Art = art;
        ArtHash = art == null
            ? "noart"
            : Convert.ToHexString(SHA1.HashData(art)).Substring(0, 12);
    }
}

// ============================================================
// アーティスト・アルバム情報の整理
// ============================================================

internal static class TrackMetadata
{
    public static bool IsUnknown(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            || value.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Unknown Album", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase);
    }

    public static string CleanTitle(string? title) =>
        IsUnknown(title) ? "Unknown Title" : title!.Trim();

    public static (string artist, string album) ParseArtistAndAlbum(
        string? rawArtist,
        string? rawAlbumArtist,
        string? rawAlbumTitle)
    {
        string artist = !IsUnknown(rawArtist)
            ? rawArtist!.Trim()
            : !IsUnknown(rawAlbumArtist)
                ? rawAlbumArtist!.Trim()
                : "Unknown Artist";

        string album = !IsUnknown(rawAlbumTitle)
            ? rawAlbumTitle!.Trim()
            : "Unknown Album";

        const string separator = " — ";

        // Artist欄に「アーティスト — アルバム」が入る場合に対応
        string[] candidates =
        {
            rawArtist ?? "",
            rawAlbumArtist ?? ""
        };

        foreach (string candidate in candidates)
        {
            int index = candidate.IndexOf(separator, StringComparison.Ordinal);
            if (index < 0)
                continue;

            string extractedArtist = candidate.Substring(0, index).Trim();
            string extractedAlbum = candidate.Substring(index + separator.Length).Trim();

            if (!string.IsNullOrWhiteSpace(extractedArtist))
                artist = extractedArtist;

            // AlbumTitleが取れていない場合だけ補完
            if (IsUnknown(rawAlbumTitle) && !string.IsNullOrWhiteSpace(extractedAlbum))
                album = extractedAlbum;

            break;
        }

        return (artist, album);
    }
}

// ============================================================
// トレイ常駐アプリ（SMTC監視 + メニュー）
//
//   通知(SMTC) → 更新要求 → 専用ワーカー1本で処理 → UIスレッドで切り替え
//   ・通知が続く間は 250ms 待ってまとめる
//   ・描画は常にワーカー1本なので、更新が重なって順番が前後することがない
// ============================================================

internal sealed class TrayApp : ApplicationContext, ISettingsHost
{
    /// <summary>SMTC壁紙を出している1モニターぶん（モニターごとに専用のウィンドウを持つ）。</summary>
    private sealed class SmtcMonitor
    {
        public string DeviceName { get; }
        public WallpaperWindow Window { get; }

        /// <summary>こちらの都合で閉じるとき true（閉じる操作＝アプリ終了、と区別するため）。</summary>
        public bool Removing { get; set; }

        public SmtcMonitor(string deviceName, WallpaperWindow window)
        {
            DeviceName = deviceName;
            Window = window;
        }
    }

    private const int PauseGraceMs = 800;
    private const int DebounceMs = 250;
    private const int DefaultFadeMs = 1200;
    // CTRL_CLOSE_EVENT は Windows が待つ時間に上限があるため、UI 終了処理を待つ時間を制限する。
    private const int ExternalExitWaitMs = 4300;
    private const string IdleKey = "__IDLE__";

    private readonly ManualResetEventSlim _exitCompleted = new ManualResetEventSlim(false);
    private int _exitRequestQueued;
    private int _exitStarted;

    private readonly Control _ui = new Control(); // UI スレッドへ処理を渡すための窓口
    private readonly List<SmtcMonitor> _smtc = new List<SmtcMonitor>();
    private readonly object _smtcLock = new object();
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _nowPlayingItem;
    private readonly ToolStripMenuItem _pauseLiveItem;
    private readonly Icon _appIcon;

    private readonly SemaphoreSlim _wake = new SemaphoreSlim(0, int.MaxValue);
    private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
    private readonly object _gate = new object();

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    private volatile string _shownKey = string.Empty;
    private volatile string _shownTitle = string.Empty;
    private string _currentTrackText = string.Empty;
    private int _fadeMs = DefaultFadeMs;
    private int _postSeq;
    private volatile bool _enabled = true;
    private volatile bool _exiting;

    // ---- ライブ壁紙（モニター2以降） ----
    private AppSettings _settings;
    private readonly WeatherService _weather = new WeatherService();
    private readonly List<LiveWindow> _live = new List<LiveWindow>();
    private readonly List<WeatherScene> _weatherScenes = new List<WeatherScene>();
    private readonly object _liveLock = new object();
    private WeatherData? _previewData;
    private SettingsForm? _settingsForm;
    private bool _liveUserPaused;
    private volatile bool _audioPanelWanted; // オーディオ壁紙が曲情報パネルを出す設定か

    public TrayApp()
    {
        bool firstRun = !File.Exists(AppSettings.FilePath);
        _settings = AppSettings.Load();
        _enabled = _settings.EnableSmtc;
        _fadeMs = _settings.FadeMs;

        _ = _ui.Handle; // ハンドルを先に作っておく（BeginInvoke に必要）
        DesktopWallpaperInfo.CaptureOnce();

        _nowPlayingItem = new ToolStripMenuItem(_enabled ? "再生中の曲なし" : "壁紙は一時停止中")
        {
            Enabled = false,
            ToolTipText = "現在の再生情報"
        };

        // 右クリックメニューは最小限。細かい設定はすべて「設定」ウィンドウ（アイコンの左クリックでも開く）にまとめた。
        var settingsItem = new ToolStripMenuItem("設定を開く…")
        {
            Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold)
        };
        settingsItem.Click += (_, _) => ShowSettings();

        _pauseLiveItem = new ToolStripMenuItem("ライブ壁紙を一時停止")
        {
            CheckOnClick = true
        };
        _pauseLiveItem.CheckedChanged += (_, _) => SetLiveUserPaused(_pauseLiveItem.Checked);

        var exitItem = new ToolStripMenuItem("終了");
        exitItem.Click += (_, _) => ExitApp();

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            _nowPlayingItem,
            new ToolStripSeparator(),
            settingsItem,
            _pauseLiveItem,
            new ToolStripSeparator(),
            exitItem
        });

        _appIcon = LoadTrayIcon();
        _tray = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "AuraBack",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowSettings();
        };

        if (firstRun)
        {
            _tray.ShowBalloonTip(
                6000,
                "AuraBack",
                "タスクトレイのアイコンをクリックすると、設定を開けます。",
                ToolTipIcon.Info);
        }

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        // 天気の取得と、モニター2以降のライブ壁紙
        _ = StartWeatherAsync();
        SyncSmtcMonitors();
        BuildLiveWindows();

        // 更新ワーカーと SMTC の初期化は UI スレッドを止めずに実行する。
        _ = Task.Run(() => WorkerLoopAsync(_lifetime.Token));
        _ = Task.Run(InitSmtcAsync);
    }

    // --------------------------------------------------------
    // SMTC 監視
    // --------------------------------------------------------

    private async Task StartWeatherAsync()
    {
        double lat = _settings.Latitude;
        double lon = _settings.Longitude;
        if (_settings.UseCurrentLocation)
        {
            try
            {
                GeolocationAccessStatus access = await Geolocator.RequestAccessAsync();
                if (access == GeolocationAccessStatus.Allowed)
                {
                    var locator = new Geolocator { DesiredAccuracy = PositionAccuracy.Default };
                    Geoposition pos = await locator.GetGeopositionAsync(
                        TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10));
                    lat = pos.Coordinate.Point.Position.Latitude;
                    lon = pos.Coordinate.Point.Position.Longitude;
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"現在地の取得に失敗（設定した場所で表示）: {ex.Message}");
            }
        }
        _weather.Start(lat, lon);
        _weather.SetLocation(lat, lon);
    }

    private async Task InitSmtcAsync()
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_exiting)
                return;

            _manager = manager;
            manager.CurrentSessionChanged += (_, _) => AttachSession();
            manager.SessionsChanged += (_, _) => AttachSession();
            AttachSession();
        }
        catch (Exception ex)
        {
            Log($"SMTC初期化エラー: {ex}");
        }
    }

    private void AttachSession()
    {
        if (_exiting)
            return;

        lock (_gate)
        {
            GlobalSystemMediaTransportControlsSession? session = _manager?.GetCurrentSession();
            if (!ReferenceEquals(session, _session))
            {
                if (_session != null)
                {
                    _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                    _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                }

                _session = session;

                if (_session != null)
                {
                    _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                    _session.PlaybackInfoChanged += OnPlaybackInfoChanged;
                }
            }
        }

        TriggerUpdate();
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args) => TriggerUpdate();

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args) => TriggerUpdate();

    private GlobalSystemMediaTransportControlsSession? GetSession()
    {
        lock (_gate)
            return _session;
    }

    private static bool IsPlaying(GlobalSystemMediaTransportControlsSession? session)
    {
        try
        {
            return session?.GetPlaybackInfo()?.PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch
        {
            return false;
        }
    }

    // --------------------------------------------------------
    // 更新ワーカー
    // --------------------------------------------------------

    /// <summary>更新を要求する。連続した要求はワーカー側でまとめて処理される。</summary>
    private void TriggerUpdate()
    {
        if (_exiting)
            return;

        try
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(ct).ConfigureAwait(false);

                // 通知が続いている間は待つ（最後の通知から DebounceMs 静かになるまで）。
                while (await _wake.WaitAsync(DebounceMs, ct).ConfigureAwait(false))
                {
                }

                await RefreshAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"更新エラー: {ex}");
            }
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        if (_exiting || (!_enabled && !_audioPanelWanted))
            return;

        GlobalSystemMediaTransportControlsSession? session = GetSession();
        bool playing = session != null && IsPlaying(session);

        if (session == null || !playing)
        {
            // 曲の切り替わり中に一瞬だけ「セッションなし／停止」になるケースを吸収する。
            await Task.Delay(PauseGraceMs, ct).ConfigureAwait(false);
            if (_wake.CurrentCount > 0 || (!_enabled && !_audioPanelWanted) || _exiting)
                return; // 新しい通知が来ている。そちらを処理する。

            session = GetSession();
            playing = session != null && IsPlaying(session);
        }

        // セッション自体がない場合だけ、専用の待機画面にする。
        if (session == null)
        {
            ShowIdle();
            return;
        }

        TrackSnapshot? track = await ReadTrackAsync(session, ct).ConfigureAwait(false);
        if (track == null)
        {
            ShowIdle();
            return;
        }

        string state = playing ? "PLAYING" : "PAUSED";
        string key = $"{track.Title}|{track.Artist}|{track.Album}|{state}|{track.ArtHash}";
        if (key == _shownKey)
            return;

        Log($"Drawing ({state}): {track.Title} / {track.Artist} / {track.Album}");

        BuildAndPost(key, track, playing);
    }

    /// <summary>曲名・ジャケットを読む。切り替え直後でジャケットが未到着なら少し待って読み直す。</summary>
    private async Task<TrackSnapshot?> ReadTrackAsync(
        GlobalSystemMediaTransportControlsSession session,
        CancellationToken ct)
    {
        const int maxAttempts = 5;

        for (int attempt = 1; ; attempt++)
        {
            var props = await session.TryGetMediaPropertiesAsync();
            ct.ThrowIfCancellationRequested();

            if (props == null)
                return null;

            string title = TrackMetadata.CleanTitle(props.Title);
            var meta = TrackMetadata.ParseArtistAndAlbum(props.Artist, props.AlbumArtist, props.AlbumTitle);
            byte[]? art = await ReadThumbnailAsync(props, ct).ConfigureAwait(false);

            // 曲が変わった直後は、曲名だけ先に更新されてジャケットが後から届くことがある。
            bool trackChanged = !string.Equals(title, _shownTitle, StringComparison.Ordinal);
            if (art != null || !trackChanged || attempt >= maxAttempts)
                return new TrackSnapshot(title, meta.artist, meta.album, art);

            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]?> ReadThumbnailAsync(
        GlobalSystemMediaTransportControlsSessionMediaProperties props,
        CancellationToken ct)
    {
        try
        {
            if (props.Thumbnail == null)
                return null;

            using var winrtStream = await props.Thumbnail.OpenReadAsync();
            using var netStream = winrtStream.AsStreamForRead();
            using var memory = new MemoryStream();
            await netStream.CopyToAsync(memory, ct).ConfigureAwait(false);
            return memory.Length > 0 ? memory.ToArray() : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"ジャケットの取得に失敗: {ex.Message}");
            return null;
        }
    }

    private static Frame BuildTrackFrame(TrackSnapshot track, bool playing, Size size)
    {
        // Image.FromStream は、画像を使い終わるまでストリームを閉じてはいけない。
        using MemoryStream? stream = track.Art != null ? new MemoryStream(track.Art) : null;

        Image? art = null;
        try
        {
            if (stream != null)
                art = Image.FromStream(stream);
        }
        catch (Exception ex)
        {
            Log($"ジャケット画像のデコードに失敗: {ex.Message}");
            art = null;
        }

        try
        {
            return Renderer.RenderTrack(
                art, track.Title, track.Artist, track.Album,
                size.Width, size.Height, paused: !playing);
        }
        finally
        {
            art?.Dispose();
        }
    }

    private void ShowIdle()
    {
        if (_exiting || _shownKey == IdleKey)
            return;

        try
        {
            BuildAndPost(IdleKey, null, false);
        }
        catch (Exception ex)
        {
            Log($"待機画面の作成に失敗: {ex.Message}");
        }
    }

    /// <summary>SMTC壁紙のモニターごとに（そのモニターの解像度で）フレームを作り、まとめて UI スレッドへ渡す。</summary>
    private void BuildAndPost(string key, TrackSnapshot? track, bool playing)
    {
        // オーディオ壁紙の曲情報パネルへ渡す（SMTC壁紙が無効でも更新する）。
        NowPlayingBoard.Set(track, playing);

        if (!_enabled)
        {
            _shownKey = key; // ジャケット壁紙は無効。同じ曲を何度も処理しないよう覚えておくだけ
            return;
        }

        var frames = new List<KeyValuePair<SmtcMonitor, Frame>>();
        try
        {
            foreach (SmtcMonitor monitor in SnapshotSmtc())
            {
                Size size = monitor.Window.ResolveBounds().Size;
                Frame frame = track != null
                    ? BuildTrackFrame(track, playing, size)
                    : Renderer.RenderIdle(size.Width, size.Height);
                frames.Add(new KeyValuePair<SmtcMonitor, Frame>(monitor, frame));
            }
        }
        catch
        {
            foreach (KeyValuePair<SmtcMonitor, Frame> pair in frames)
                pair.Value.Dispose();
            throw;
        }

        Post(frames, key, track, playing);
    }

    /// <summary>完成したフレームをUIスレッドへ渡して切り替える。</summary>
    private void Post(List<KeyValuePair<SmtcMonitor, Frame>> frames, string key, TrackSnapshot? track, bool playing)
    {
        int seq = Interlocked.Increment(ref _postSeq);

        try
        {
            _ui.BeginInvoke(new Action(() =>
            {
                // 無効化・終了済み、またはもっと新しいフレームが後から届いている場合は捨てる。
                if (!_enabled || _exiting || seq != Volatile.Read(ref _postSeq))
                {
                    foreach (KeyValuePair<SmtcMonitor, Frame> pair in frames)
                        pair.Value.Dispose();
                    return;
                }

                _shownKey = key;

                foreach (KeyValuePair<SmtcMonitor, Frame> pair in frames)
                {
                    bool alive;
                    lock (_smtcLock)
                        alive = _smtc.Contains(pair.Key);

                    if (alive)
                        pair.Key.Window.Present(pair.Value, _fadeMs);
                    else
                        pair.Value.Dispose(); // 待っている間にモニターの割り当てが外れた
                }

                if (track != null)
                    SetCurrentTrack(track, playing);
                else
                    SetIdleUi();
            }));
        }
        catch (Exception ex)
        {
            foreach (KeyValuePair<SmtcMonitor, Frame> pair in frames)
                pair.Value.Dispose();
            Log($"UIへの受け渡しに失敗: {ex.Message}");
        }
    }

    // --------------------------------------------------------
    // 表示テキスト（UIスレッド）
    // --------------------------------------------------------

    private void SetCurrentTrack(TrackSnapshot track, bool isPlaying)
    {
        _currentTrackText = $"{track.Title}\n{track.Artist}\n{track.Album}";
        _shownTitle = track.Title;

        string prefix = isPlaying ? "♪" : "Ⅱ";
        string state = isPlaying ? string.Empty : " [停止中]";
        _nowPlayingItem.Text = Truncate($"{prefix} {track.Title} - {track.Artist}{state}", 90);
        _tray.Text = Truncate($"{prefix} {track.Title} - {track.Artist}", 63);
    }

    private void SetIdleUi()
    {
        _currentTrackText = string.Empty;
        _shownTitle = string.Empty;
        _nowPlayingItem.Text = "再生待機中";
        _tray.Text = "AuraBack - 待機中";
    }

    // --------------------------------------------------------
    // メニュー操作
    // --------------------------------------------------------

    private void SetSmtcEnabled(bool enabled)
    {
        if (_enabled == enabled)
            return;

        _enabled = enabled;

        // 作成途中のフレームが届いても表示されないようにする。
        Interlocked.Increment(ref _postSeq);

        if (_enabled)
        {
            _shownKey = string.Empty;
            TriggerUpdate();
        }
        else
        {
            _shownKey = string.Empty;

            SmtcMonitor[] monitors = SnapshotSmtc();
            int remaining = monitors.Length;
            foreach (SmtcMonitor monitor in monitors)
            {
                SmtcMonitor target = monitor;
                target.Window.Present(null, _fadeMs, () =>
                {
                    if (_enabled)
                        return;

                    target.Window.RestoreOriginalImmediately();
                    remaining--;
                    if (remaining <= 0)
                        DesktopWallpaperInfo.RestoreOriginalSettings();
                });
            }
            _nowPlayingItem.Text = "壁紙は一時停止中";
        }
    }

    private void CopyTrackInfo()
    {
        if (string.IsNullOrWhiteSpace(_currentTrackText))
            return;

        try
        {
            Clipboard.SetText(_currentTrackText);
        }
        catch (Exception ex)
        {
            Log($"クリップボードへのコピーに失敗: {ex.Message}");
        }
    }

    private void OpenLog()
    {
        try
        {
            if (!File.Exists(AppLog.FilePath))
                File.WriteAllText(AppLog.FilePath, "AuraBack log" + Environment.NewLine);

            Process.Start(new ProcessStartInfo
            {
                FileName = AppLog.FilePath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _tray.ShowBalloonTip(4000, "AuraBack", ex.Message, ToolTipIcon.Error);
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        try
        {
            _ui.BeginInvoke(new Action(() =>
            {
                if (_exiting)
                    return;

                RebuildMonitors();
                _shownKey = string.Empty; // 新しい解像度で描き直す
                TriggerUpdate();
            }));
        }
        catch
        {
        }
    }

    // --------------------------------------------------------
    // 終了処理
    // --------------------------------------------------------

    // Console.CancelKeyPress / CTRL_CLOSE_EVENT から呼ばれる。
    // CTRL_CLOSE_EVENT のハンドラーが戻ると Windows がプロセスを終了するため、
    // UI スレッドへ終了処理を依頼したあと、処理完了までこのハンドラーを待機させる。
    public void RequestExitFromExternalSignal()
    {
        AppLog.Write("外部終了要求を受信");

        // まず Win32 API で即座に非表示にする。
        // コンソールを閉じたときも、UI スレッドの処理待ち中に壁紙を露出させる。
        foreach (SmtcMonitor m in SnapshotSmtc())
            m.Window.HideImmediatelyFromAnyThread();
        foreach (LiveWindow w in SnapshotLive())
            w.HideImmediatelyFromAnyThread();

        if (_exitCompleted.IsSet)
            return;

        try
        {
            if (!_ui.IsHandleCreated || _ui.IsDisposed || !_ui.InvokeRequired)
            {
                // UI スレッドから呼ばれた場合は BeginInvoke + Wait によるデッドロックを避ける。
                ExitApp();
                return;
            }

            // Ctrl+C と CTRL_CLOSE_EVENT が重なっても終了処理を二重登録しない。
            if (Interlocked.CompareExchange(ref _exitRequestQueued, 1, 0) == 0)
                _ui.BeginInvoke(new Action(ExitApp));

            if (!_exitCompleted.Wait(ExternalExitWaitMs))
                AppLog.Write($"外部終了要求: UI 終了処理が {ExternalExitWaitMs}ms 以内に完了しませんでした。");
        }
        catch (Exception ex)
        {
            AppLog.Write($"外部終了要求の処理に失敗: {ex}");
        }
    }

    private void ExitApp()
    {
        if (Interlocked.Exchange(ref _exitStarted, 1) != 0)
            return;

        _exiting = true;
        AppLog.Write("終了処理開始");

        try
        {
            try { _lifetime.Cancel(); } catch { }
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;

            try { DisposeLiveWindows(); }
            catch (Exception ex) { Log($"ライブ壁紙の終了処理に失敗: {ex.Message}"); }
            DesktopCover.Stop();
            try { _settingsForm?.Close(); } catch (Exception) { }
            try { _weather.Dispose(); } catch { }

            lock (_gate)
            {
                if (_session != null)
                {
                    _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                    _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                    _session = null;
                }
            }

            // 表示用ウィンドウを即座に隠し、デスクトップから切り離してから元の設定を再適用。
            foreach (SmtcMonitor monitor in SnapshotSmtc())
            {
                monitor.Removing = true; // 閉じる操作を「終了要求」と取り違えないように
                try
                {
                    monitor.Window.RestoreOriginalImmediately();
                }
                catch (Exception ex)
                {
                    Log($"壁紙ウィンドウの非表示・切り離しに失敗: {ex}");
                }
            }

            try
            {
                DesktopWallpaperInfo.RestoreOriginalSettings();
            }
            catch (Exception ex)
            {
                Log($"Windows 壁紙設定の復元に失敗: {ex}");
            }

            foreach (SmtcMonitor monitor in SnapshotSmtc())
            {
                try { monitor.Window.Close(); }
                catch (Exception ex) { Log($"壁紙ウィンドウのCloseに失敗: {ex.Message}"); }
                try { monitor.Window.Dispose(); }
                catch (Exception ex) { Log($"壁紙ウィンドウのDisposeに失敗: {ex.Message}"); }
            }
            lock (_smtcLock)
                _smtc.Clear();

            try
            {
                _tray.Visible = false;
                _tray.Dispose();
            }
            catch (Exception ex)
            {
                Log($"トレイアイコンの終了処理に失敗: {ex.Message}");
            }

            _appIcon.Dispose();

            AppLog.Write("終了処理完了");
        }
        catch (Exception ex)
        {
            AppLog.Write($"終了処理中の例外: {ex}");
        }
        finally
        {
            // CTRL_CLOSE_EVENT 側の待機を必ず解除してからメッセージループを終了する。
            _exitCompleted.Set();
            ExitThread();
        }
    }

    // --------------------------------------------------------
    // ライブ壁紙（モニター2以降）
    //   メイン以外のモニターを左から順に 天気 → オーディオ → 時計 に割り当てる。
    //   設定ファイルの Roles でモニターごとに固定することもできる。
    // --------------------------------------------------------

    // ---- モニターごとの役割（SMTC / 天気 / オーディオ / 時計 / オフ） ----

    private SmtcMonitor[] SnapshotSmtc()
    {
        lock (_smtcLock)
            return _smtc.ToArray();
    }

    /// <summary>モニターを左から（同じ位置なら上から）並べたもの。</summary>
    private static Screen[] SortedScreens()
    {
        Screen[] screens = Screen.AllScreens;
        Array.Sort(screens, (a, b) => a.Bounds.X != b.Bounds.X
            ? a.Bounds.X.CompareTo(b.Bounds.X)
            : a.Bounds.Y.CompareTo(b.Bounds.Y));
        return screens;
    }

    /// <summary>
    /// モニターごとの役割を決める（キー＝デバイス名）。
    /// 既定：メインモニター＝smtc、それ以外を左から順に weather → audio → clock。
    /// 設定ファイル（または設定ウィンドウ）の Roles で指定があれば、それを優先する。
    /// </summary>
    private Dictionary<string, string> ComputeRoles()
    {
        var roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Screen? primary = Screen.PrimaryScreen;
        string[] defaults = { "weather", "audio" };

        int index = 0;
        foreach (Screen screen in SortedScreens())
        {
            bool isPrimary = primary != null
                && string.Equals(screen.DeviceName, primary.DeviceName, StringComparison.OrdinalIgnoreCase);
            if (isPrimary)
            {
                roles[screen.DeviceName] = "smtc";
                continue;
            }

            roles[screen.DeviceName] = index < defaults.Length ? defaults[index] : "clock";
            index++;
        }

        foreach (Screen screen in Screen.AllScreens)
        {
            if (_settings.Roles.TryGetValue(screen.DeviceName, out string? custom)
                && !string.IsNullOrWhiteSpace(custom))
            {
                roles[screen.DeviceName] = custom.Trim().ToLowerInvariant();
            }
        }

        return roles;
    }

    /// <summary>SMTC壁紙を出すモニターと、実際のウィンドウを一致させる（増えたら作り、外れたら閉じる）。</summary>
    private void SyncSmtcMonitors()
    {
        if (_exiting)
            return;

        Dictionary<string, string> roles = ComputeRoles();
        var wanted = new List<Screen>();
        foreach (Screen screen in SortedScreens())
        {
            if (roles.TryGetValue(screen.DeviceName, out string? role) && role == "smtc")
                wanted.Add(screen);
        }

        bool removed = false;
        bool added = false;

        foreach (SmtcMonitor monitor in SnapshotSmtc())
        {
            bool stillWanted = wanted.Exists(s =>
                string.Equals(s.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase));

            if (stillWanted)
            {
                monitor.Window.Relayout(); // 解像度・位置の変更に追従
            }
            else
            {
                RemoveSmtc(monitor);
                removed = true;
            }
        }

        foreach (Screen screen in wanted)
        {
            bool exists = false;
            foreach (SmtcMonitor monitor in SnapshotSmtc())
            {
                if (string.Equals(monitor.DeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }

            if (exists)
                continue;

            if (AddSmtc(screen))
                added = true;
        }

        // 外したモニターに Windows 本来の壁紙が正しく出るよう、設定を再適用する。
        if (removed)
            DesktopWallpaperInfo.RestoreOriginalSettings();

        // 増えたモニターにも今の曲を出す。
        if (added)
        {
            _shownKey = string.Empty;
            TriggerUpdate();
        }
    }

    private bool AddSmtc(Screen screen)
    {
        try
        {
            var window = new WallpaperWindow(screen.DeviceName);
            _ = window.Handle;
            var monitor = new SmtcMonitor(screen.DeviceName, window);

            window.SetOriginal(DesktopWallpaperInfo.LoadOriginal(screen.Bounds));

            window.Failed += msg =>
            {
                if (!_exiting && _tray?.Visible == true)
                    _tray.ShowBalloonTip(5000, "AuraBack", msg, ToolTipIcon.Warning);
            };

            // 壁紙ウィンドウに WM_CLOSE が届いた場合もアプリ全体を終了する。
            window.FormClosing += (_, e) =>
            {
                if (!_exiting && !monitor.Removing)
                {
                    e.Cancel = true;
                    RequestExitFromExternalSignal();
                }
            };

            lock (_smtcLock)
                _smtc.Add(monitor);

            Log($"ジャケット壁紙: {screen.DeviceName} {screen.Bounds.Width}x{screen.Bounds.Height}");
            return true;
        }
        catch (Exception ex)
        {
            Log($"ジャケット壁紙の作成に失敗 ({screen.DeviceName}): {ex}");
            return false;
        }
    }

    private void RemoveSmtc(SmtcMonitor monitor)
    {
        lock (_smtcLock)
            _smtc.Remove(monitor);

        monitor.Removing = true;
        try { monitor.Window.RestoreOriginalImmediately(); }
        catch (Exception ex) { Log($"壁紙ウィンドウの非表示・切り離しに失敗: {ex.Message}"); }
        try { monitor.Window.Close(); }
        catch (Exception ex) { Log($"壁紙ウィンドウのCloseに失敗: {ex.Message}"); }
        try { monitor.Window.Dispose(); }
        catch (Exception ex) { Log($"壁紙ウィンドウのDisposeに失敗: {ex.Message}"); }
    }

    /// <summary>役割やモニター構成が変わったとき：SMTC壁紙もライブ壁紙も、割り当てどおりに作り直す。</summary>
    private void RebuildMonitors()
    {
        if (_exiting)
            return;

        SyncSmtcMonitors();
        RebuildLiveWindows();
    }

    private LiveWindow[] SnapshotLive()
    {
        lock (_liveLock)
            return _live.ToArray();
    }

    private void BuildLiveWindows()
    {
        if (_exiting)
            return;

        bool wantsPanel = false;
        Dictionary<string, string> roles = ComputeRoles();
        foreach (Screen screen in SortedScreens())
        {
            string role = roles.TryGetValue(screen.DeviceName, out string? assigned) ? assigned : "off";
            if (role == "smtc")
                continue; // ジャケット壁紙は SyncSmtcMonitors が担当

            ILiveScene? scene = null;
            int fps = 30;
            WeatherScene? weatherScene = null;

            try
            {
                switch (role)
                {
                    case "weather":
                        if (_settings.EnableWeather)
                        {
                            weatherScene = new WeatherScene(_weather, _settings.PlaceName);
                            weatherScene.SetPreview(_previewData);
                            scene = weatherScene;
                            fps = _settings.WeatherFps;
                        }
                        break;
                    case "audio":
                        if (_settings.EnableAudio)
                        {
                            scene = new AmbientAudioScene(_settings.AudioMode, _settings.AudioGainDb, _settings.AudioShowTrackInfo);
                            fps = _settings.AudioFps;
                            if (_settings.AudioShowTrackInfo && _settings.AudioMode != "clock")
                                wantsPanel = true;
                        }
                        break;
                    case "clock":
                        scene = new AmbientAudioScene("clock", 0.0);
                        fps = 15;
                        break;
                }
            }
            catch (Exception ex)
            {
                Log($"ライブ壁紙({role})の作成に失敗: {ex}");
                scene?.Dispose();
                scene = null;
                weatherScene = null;
            }

            if (scene == null)
                continue;

            var window = new LiveWindow(screen.DeviceName, role, scene, fps, LivePolicy.From(_settings));
            window.SetUserPaused(_liveUserPaused);
            if (window.Begin())
            {
                lock (_liveLock)
                    _live.Add(window);
                if (weatherScene != null)
                    _weatherScenes.Add(weatherScene);
                Log($"ライブ壁紙: {screen.DeviceName} {screen.Bounds.Width}x{screen.Bounds.Height} → {role} ({fps}fps)");
            }
            else
            {
                window.Dispose(); // シーンも一緒に破棄される
            }
        }

        // 曲情報パネルが必要になったら、いまの曲を読み直す（SMTC壁紙が無効でも、パネルに出すため）
        bool hadPanel = _audioPanelWanted;
        _audioPanelWanted = wantsPanel;
        if (wantsPanel && !hadPanel)
        {
            _shownKey = string.Empty;
            TriggerUpdate();
        }
    }

    private void DisposeLiveWindows()
    {
        LiveWindow[] windows;
        lock (_liveLock)
        {
            windows = _live.ToArray();
            _live.Clear();
        }
        _weatherScenes.Clear();

        foreach (LiveWindow window in windows)
        {
            try
            {
                window.End();
                window.Close();
                window.Dispose();
            }
            catch (Exception ex)
            {
                Log($"ライブ壁紙の破棄に失敗: {ex.Message}");
            }
        }
    }

    private void RebuildLiveWindows()
    {
        if (_exiting)
            return;

        bool hadWindows = SnapshotLive().Length > 0;
        DisposeLiveWindows();

        // 切り離したあとに Windows 本来の壁紙が正しく出るよう、設定を再適用する。
        if (hadWindows)
            DesktopWallpaperInfo.RestoreOriginalSettings();

        BuildLiveWindows();
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        bool? pause = e.Reason == SessionSwitchReason.SessionLock ? true
            : e.Reason == SessionSwitchReason.SessionUnlock ? false
            : (bool?)null;
        if (pause == null || _exiting)
            return;

        try
        {
            _ui.BeginInvoke(new Action(() =>
            {
                foreach (LiveWindow w in SnapshotLive())
                    w.SetPaused(pause.Value);
            }));
        }
        catch
        {
        }
    }

    // ---- 天気 ----

    private void OnRefreshWeather()
    {
        if (_weather.TryRefreshNow(out int secondsLeft))
        {
            _tray.ShowBalloonTip(2000, "AuraBack", "天気を更新します…", ToolTipIcon.Info);
        }
        else
        {
            _tray.ShowBalloonTip(
                2500,
                "AuraBack",
                $"天気の手動更新は{WeatherService.ManualCooldownSeconds}秒に1回までです（あと{secondsLeft}秒）",
                ToolTipIcon.Info);
        }
    }

    private void SetPreview(WeatherData? data)
    {
        _previewData = data;
        foreach (WeatherScene scene in _weatherScenes.ToArray())
            scene.SetPreview(data);
    }

    // ---- 設定ウィンドウ ----

    private void ShowSettings()
    {
        if (_exiting)
            return;

        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Activate();
            return;
        }

        var form = new SettingsForm(this);
        form.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_settingsForm, form))
                _settingsForm = null;
        };
        _settingsForm = form;
        form.Show();
    }

    /// <summary>設定ウィンドウで「適用」されたとき。変わった部分だけを反映する。</summary>
    private void ApplyNewSettings(AppSettings updated)
    {
        if (_exiting)
            return;

        updated.Normalize();
        AppSettings old = _settings;
        _settings = updated;
        _settings.Save();

        // SMTC壁紙
        _fadeMs = _settings.FadeMs;
        SetSmtcEnabled(_settings.EnableSmtc);

        // 天気の場所
        if (old.UseCurrentLocation != _settings.UseCurrentLocation
            || old.Latitude != _settings.Latitude || old.Longitude != _settings.Longitude)
            _ = StartWeatherAsync();

        // ライブ壁紙：作りが変わったときだけ作り直し、負荷ルールだけなら差し替える。
        if (!string.Equals(old.LiveSignature(), _settings.LiveSignature(), StringComparison.Ordinal))
        {
            RebuildMonitors();
        }
        else if (!string.Equals(old.PolicySignature(), _settings.PolicySignature(), StringComparison.Ordinal))
        {
            LivePolicy policy = LivePolicy.From(_settings);
            foreach (LiveWindow window in SnapshotLive())
                window.UpdatePolicy(policy);
        }
    }

    private void SetLiveUserPaused(bool paused)
    {
        _liveUserPaused = paused;
        foreach (LiveWindow window in SnapshotLive())
            window.SetUserPaused(paused);
    }

    private string BuildLiveStatus()
    {
        var sb = new System.Text.StringBuilder();

        foreach (SmtcMonitor monitor in SnapshotSmtc())
        {
            string device = monitor.DeviceName.TrimStart('\\', '.');
            sb.AppendLine($"ジャケット壁紙（{device}）: " + (_enabled ? "表示中" : "オフ"));
        }

        foreach (LiveWindow window in SnapshotLive())
            sb.AppendLine(window.StatusText);

        if (sb.Length == 0)
            return "壁紙は動いていません（すべてのモニターが「何も出さない」です）";

        // このアプリと dwm.exe（画面合成）の CPU 使用率。タスクマネージャーの「全体」の内訳を切り分ける。
        sb.AppendLine(ProcessLoad.Describe());

        // どの処理が何ミリ秒かかっているか（重い順）。「重い」と感じたとき、原因の特定に使う。
        string perf = Perf.Report(8);
        if (perf.Length > 0)
            sb.AppendLine("処理の内訳 (ms): " + perf);

        return sb.ToString().TrimEnd();
    }

    private string BuildDiagnostics()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("AuraBack 診断情報");
        sb.AppendLine($"OS: {Environment.OSVersion.VersionString} / 論理プロセッサ数: {Environment.ProcessorCount}");
        foreach (Screen screen in SortedScreens())
        {
            sb.AppendLine(
                $"モニター {screen.DeviceName.TrimStart('\\', '.')}: {screen.Bounds.Width}x{screen.Bounds.Height}"
                + (screen.Primary ? "（メイン）" : ""));
        }
        sb.AppendLine(
            $"設定: 描画の細かさ={_settings.RenderDivisor}（0=自動）, CPU上限={_settings.MaxCpuPercent}%, "
            + $"バッテリー時={_settings.OnBattery}, 隠れたら停止={_settings.PauseWhenCovered}, "
            + $"天気fps={_settings.WeatherFps}, オーディオfps={_settings.AudioFps}");
        sb.AppendLine(BuildLiveStatus());
        sb.AppendLine("処理の内訳 (ms, 重い順): " + Perf.Report(16));
        return sb.ToString();
    }

    private void OpenSettingsFolder()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.FolderPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = AppSettings.FolderPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _tray.ShowBalloonTip(4000, "AuraBack", ex.Message, ToolTipIcon.Error);
        }
    }

    // ---- ISettingsHost（設定ウィンドウからの操作） ----

    AppSettings ISettingsHost.CurrentSettings => _settings.Clone();

    string ISettingsHost.NowPlaying => _nowPlayingItem.Text;

    string ISettingsHost.LiveStatus => BuildLiveStatus();

    string ISettingsHost.Diagnostics => BuildDiagnostics();

    void ISettingsHost.ApplySettings(AppSettings settings) => ApplyNewSettings(settings);

    void ISettingsHost.SetWeatherPreview(WeatherData? data) => SetPreview(data);

    void ISettingsHost.RefreshTrack()
    {
        _shownKey = string.Empty;
        TriggerUpdate();
    }

    void ISettingsHost.RefreshWeather() => OnRefreshWeather();

    void ISettingsHost.CopyTrack() => CopyTrackInfo();

    void ISettingsHost.OpenLog() => OpenLog();

    void ISettingsHost.OpenSettingsFolder() => OpenSettingsFolder();

    // --------------------------------------------------------
    // ユーティリティ
    // --------------------------------------------------------

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value.Substring(0, maxLength - 1) + "…";

    private static void Log(string message) => AppLog.Write(message);

    // 埋め込んだ AuraBack.ico から、画面の拡大率に合うサイズを読み込む
    private static Icon LoadTrayIcon()
    {
        using Stream stream = typeof(Program).Assembly.GetManifestResourceStream("AuraBack.ico")
            ?? throw new InvalidOperationException("AuraBack.ico が埋め込まれていません。csproj を確認してください。");
        return new Icon(stream, SystemInformation.SmallIconSize);
    }
}

// ============================================================
// 元の壁紙の取得・復元（壁紙設定そのものは書き換えない）
// ============================================================

internal static class DesktopWallpaperInfo
{
    private sealed class MonitorWallpaper
    {
        public string MonitorId { get; }
        public string Path { get; }
        public Rectangle Bounds { get; }

        public MonitorWallpaper(string monitorId, string path, Rectangle bounds)
        {
            MonitorId = monitorId;
            Path = path;
            Bounds = bounds;
        }
    }

    private static readonly List<MonitorWallpaper> OriginalWallpapers = new List<MonitorWallpaper>();
    private static DesktopWallpaperPosition _originalPosition = DesktopWallpaperPosition.Fill;
    private static uint _originalBackgroundColor;
    private static bool _settingsCaptured;
    private static string _fallbackPath = string.Empty;

    /// <summary>起動時の壁紙設定（モニターごとの壁紙・表示方式・背景色）を、最初に一度だけ記録する。</summary>
    public static void CaptureOnce()
    {
        if (_settingsCaptured)
            return;

        IDesktopWallpaper? dw = null;
        try
        {
            dw = (IDesktopWallpaper)new DesktopWallpaperClass();
            OriginalWallpapers.Clear();

            _originalPosition = dw.GetPosition();
            _originalBackgroundColor = dw.GetBackgroundColor();
            _settingsCaptured = true;

            uint count = dw.GetMonitorDevicePathCount();
            for (uint i = 0; i < count; i++)
            {
                try
                {
                    string monitorId = dw.GetMonitorDevicePathAt(i);
                    dw.GetMonitorRECT(monitorId, out RECT rect);
                    string path = dw.GetWallpaper(monitorId) ?? string.Empty;

                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        var bounds = new Rectangle(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
                        OriginalWallpapers.Add(new MonitorWallpaper(monitorId, path, bounds));
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Write($"モニター壁紙の取得に失敗: {ex.Message}");
                }
            }

            try
            {
                _fallbackPath = dw.GetWallpaper(null) ?? string.Empty;
            }
            catch
            {
                _fallbackPath = string.Empty;
            }

            // モニター ID が取れない環境向けに、フォールバックの壁紙パスも保存しておく。
            if (OriginalWallpapers.Count == 0 && !string.IsNullOrWhiteSpace(_fallbackPath))
                OriginalWallpapers.Add(new MonitorWallpaper(string.Empty, _fallbackPath, Rectangle.Empty));

            AppLog.Write($"元の壁紙設定を記録: monitors={OriginalWallpapers.Count}, position={_originalPosition}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"元の壁紙の取得に失敗: {ex.Message}");
        }
        finally
        {
            if (dw != null && Marshal.IsComObject(dw))
                Marshal.ReleaseComObject(dw);
        }
    }

    /// <summary>そのモニター（bounds）に設定されていた壁紙のパス。</summary>
    private static string FindPathFor(Rectangle bounds)
    {
        foreach (MonitorWallpaper w in OriginalWallpapers)
        {
            if (w.Bounds.Location == bounds.Location)
                return w.Path;
        }
        foreach (MonitorWallpaper w in OriginalWallpapers)
        {
            if (w.Bounds.IntersectsWith(bounds))
                return w.Path;
        }
        if (!string.IsNullOrWhiteSpace(_fallbackPath))
            return _fallbackPath;
        foreach (MonitorWallpaper w in OriginalWallpapers)
        {
            if (!string.IsNullOrWhiteSpace(w.Path))
                return w.Path;
        }
        return string.Empty;
    }

    /// <summary>起動前に設定されていた壁紙を、指定モニターの表示サイズに合わせたフレームとして返す。</summary>
    public static Frame? LoadOriginal(Rectangle monitorBounds)
    {
        int width = Math.Max(1, monitorBounds.Width);
        int height = Math.Max(1, monitorBounds.Height);

        try
        {
            CaptureOnce();
            if (!_settingsCaptured)
                return null;

            string path = FindPathFor(monitorBounds);

            // COLORREF は 0x00BBGGRR
            Color background = Color.FromArgb(
                (int)(_originalBackgroundColor & 0xFF),
                (int)((_originalBackgroundColor >> 8) & 0xFF),
                (int)((_originalBackgroundColor >> 16) & 0xFF));

            var surface = new Surface(width, height);
            try
            {
                using Graphics g = surface.CreateGraphics();
                g.Clear(background);

                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    try
                    {
                        using var image = Image.FromFile(path);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                        // Windows の「フィル」と同じく、画面を覆うように拡大して中央配置。
                        float scale = Math.Max(
                            (float)width / image.Width,
                            (float)height / image.Height);
                        float drawWidth = image.Width * scale;
                        float drawHeight = image.Height * scale;
                        g.DrawImage(
                            image,
                            (width - drawWidth) / 2f,
                            (height - drawHeight) / 2f,
                            drawWidth,
                            drawHeight);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Write($"元の壁紙画像を読み込めません: {ex.Message}");
                    }
                }
                else
                {
                    AppLog.Write("元の壁紙パスが空、またはファイルが存在しません。終了時は設定の再適用を試みません。");
                }
            }
            catch
            {
                surface.Dispose();
                throw;
            }

            AppLog.Write($"元の壁紙を取得: monitor={monitorBounds.X},{monitorBounds.Y} {width}x{height}, path='{path}'");
            return new Frame(surface, isOriginal: true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"元の壁紙の取得に失敗: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 起動時に記録した壁紙を Windows に再適用し、Explorer に壁紙の再描画を通知する。
    /// アプリ側が何も変更していない場合でも、WorkerW の終了後に Shell の表示が更新される。
    /// </summary>
    public static void RestoreOriginalSettings()
    {
        IDesktopWallpaper? dw = null;
        try
        {
            if (!_settingsCaptured)
            {
                AppLog.Write("壁紙設定を取得できていないため、Shell への再描画通知のみ送信します。");
                return;
            }

            dw = (IDesktopWallpaper)new DesktopWallpaperClass();
            int restored = 0;

            foreach (MonitorWallpaper wallpaper in OriginalWallpapers)
            {
                if (string.IsNullOrWhiteSpace(wallpaper.Path) || !File.Exists(wallpaper.Path))
                    continue;

                try
                {
                    string? monitorId = string.IsNullOrWhiteSpace(wallpaper.MonitorId)
                        ? null
                        : wallpaper.MonitorId;
                    dw.SetWallpaper(monitorId, wallpaper.Path);
                    restored++;
                }
                catch (Exception ex)
                {
                    AppLog.Write($"壁紙の再適用に失敗 ({wallpaper.Path}): {ex.Message}");
                }
            }

            // SetWallpaper 後に表示位置と単色背景色も元の値へ戻す。
            try { dw.SetPosition(_originalPosition); }
            catch (Exception ex) { AppLog.Write($"壁紙表示方式の復元に失敗: {ex.Message}"); }
            try { dw.SetBackgroundColor(_originalBackgroundColor); }
            catch (Exception ex) { AppLog.Write($"壁紙背景色の復元に失敗: {ex.Message}"); }

            AppLog.Write($"元の壁紙設定を再適用: {restored} monitor(s)");
        }
        catch (Exception ex)
        {
            AppLog.Write($"壁紙設定の復元に失敗: {ex}");
        }
        finally
        {
            if (dw != null && Marshal.IsComObject(dw))
                Marshal.ReleaseComObject(dw);

            NotifyShellWallpaperChanged();
        }
    }

    private static void NotifyShellWallpaperChanged()
    {
        IntPtr settingName = IntPtr.Zero;
        try
        {
            settingName = Marshal.StringToHGlobalUni("Control Panel\\Desktop");
            Native.SendMessageTimeout(
                Native.HWND_BROADCAST,
                Native.WM_SETTINGCHANGE,
                IntPtr.Zero,
                settingName,
                Native.SMTO_ABORTIFHUNG,
                2000,
                out _);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Explorer への壁紙更新通知に失敗: {ex.Message}");
        }
        finally
        {
            if (settingName != IntPtr.Zero)
                Marshal.FreeHGlobal(settingName);
        }
    }
}

// ============================================================
// IDesktopWallpaper COM定義
// ============================================================

[ComImport]
[Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
internal class DesktopWallpaperClass
{
}

[ComImport]
[Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDesktopWallpaper
{
    void SetWallpaper(
        [MarshalAs(UnmanagedType.LPWStr)] string? monitorID,
        [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);

    [return: MarshalAs(UnmanagedType.LPWStr)]
    string GetWallpaper(
        [MarshalAs(UnmanagedType.LPWStr)] string? monitorID);

    [return: MarshalAs(UnmanagedType.LPWStr)]
    string GetMonitorDevicePathAt(uint monitorIndex);

    uint GetMonitorDevicePathCount();

    void GetMonitorRECT(
        [MarshalAs(UnmanagedType.LPWStr)] string monitorID,
        out RECT displayRect);

    void SetBackgroundColor(uint color);

    uint GetBackgroundColor();

    void SetPosition(DesktopWallpaperPosition position);

    DesktopWallpaperPosition GetPosition();

    void SetSlideshow(IntPtr items);

    IntPtr GetSlideshow();

    void SetSlideshowOptions(
        uint options,
        uint slideshowTick);

    void GetSlideshowOptions(
        out uint options,
        out uint slideshowTick);

    void AdvanceSlideshow(
        [MarshalAs(UnmanagedType.LPWStr)] string? monitorID,
        int direction);

    void GetStatus(out uint state);

    void Enable(
        [MarshalAs(UnmanagedType.Bool)] bool enable);
}

internal enum DesktopWallpaperPosition
{
    Center = 0,
    Tile = 1,
    Stretch = 2,
    Fit = 3,
    Fill = 4,
    Span = 5
}

[StructLayout(LayoutKind.Sequential)]
internal struct RECT
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}