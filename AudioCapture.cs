using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// ============================================================
// WASAPI ループバック（今スピーカーから鳴っている音をそのまま取り込む）
//   ・NuGet: NAudio.Wasapi が必要
//   ・出力デバイスが切り替わったら（ヘッドホンなど）自動で追従する
//   ・何も再生していない間は DataAvailable が来ないので、
//     「最近データが来たか」を HasRecentData で判定する
//
// 【v6 の軽量化】（改善案：ChatGPT 4-E / DeepSeek F-8）
//   ・RecentPeak は「直近 2 パケット分の最大振幅」をデータ到着時に計算して持っておく。
//     以前は呼ばれるたびにロックして 1024 サンプルを走査していた（描画スレッドが 0.1 秒ごとに呼ぶ）。
//     今はロックなしで 2 つの float を読むだけ。
//   ・CopyLatest はリングバッファを Array.Copy で 1〜2 回に分けてコピーする（1 サンプルずつ剰余計算しない）。
//   ・HasRecentData / 最終データ時刻はロックなし（Volatile）で読む。
//   ・デバイス監視は、長く音が来ていないときは 3 秒周期に落とす。
// ============================================================

internal sealed class LoopbackAudio : IDisposable
{
    private const int RingSize = 1 << 15; // 32768 サンプル（48kHz で約 0.68 秒）

    private readonly float[] _ring = new float[RingSize];
    private readonly object _ringLock = new object();
    private readonly object _openLock = new object();
    private long _written;
    private double _lastData = double.NegativeInfinity;   // Volatile で読み書きする（ロックなしで読めるように）

    // 直近 2 パケットの最大振幅（OnData が更新）。WASAPI のパケットは約 10ms なので、2 つで約 20ms ≒ 1024 サンプル。
    private volatile float _peakNow;
    private volatile float _peakPrev;

    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _device;
    private WasapiLoopbackCapture? _capture;
    private string _deviceId = string.Empty;
    private int _channels = 2;
    private int _bits = 32;
    private bool _isFloat = true;

    private volatile int _sampleRate = 48000;
    private volatile bool _active;
    private volatile bool _needReopen;
    private volatile bool _disposed;
    private Thread? _watcher;

    public int SampleRate => _sampleRate;

    /// <summary>取り込みを開始する（失敗しても監視スレッドが再試行する）。</summary>
    public void Start()
    {
        _active = true;
        TryOpen();

        if (_watcher == null)
        {
            _watcher = new Thread(WatchLoop)
            {
                IsBackground = true,
                Name = "LoopbackWatch"
            };
            _watcher.Start();
        }
    }

    /// <summary>画面ロック中などは取り込みを止めて負荷を下げる。</summary>
    public void SetActive(bool active)
    {
        if (_disposed || _active == active)
            return;

        _active = active;
        if (active)
            TryOpen();
        else
            Close();
    }

    public bool HasRecentData(double seconds) =>
        AppClock.Seconds - Volatile.Read(ref _lastData) < seconds;

    /// <summary>
    /// 直近のごく短い時間（約 20ms）の最大振幅。「いま実際に音が出ているか」を FFT なしで安く判定するためのもの。
    /// 無音データを流し続けるアプリがあっても、データの有無ではなく振幅で見るので「無音」と判定できる。
    /// count は互換のために残してある（以前は走査するサンプル数。いまは到着済みの値を返すだけ）。
    /// </summary>
    public float RecentPeak(int count)
    {
        if (AppClock.Seconds - Volatile.Read(ref _lastData) > 0.30)
            return 0f;

        float a = _peakNow;
        float b = _peakPrev;
        return a > b ? a : b;
    }

    /// <summary>直近 dest.Length サンプル（モノラル）を新しいものが末尾になるよう取り出す。</summary>
    public void CopyLatest(float[] dest)
    {
        int n = dest.Length;
        lock (_ringLock)
        {
            long end = _written;

            // ring に実際にある（上書きされていない）サンプル数。足りない先頭側は 0 で埋める。
            int have = (int)Math.Min((long)n, Math.Min(end, (long)RingSize));
            int pad = n - have;
            if (pad > 0)
                Array.Clear(dest, 0, pad);

            if (have > 0)
            {
                int first = (int)((end - have) & (RingSize - 1));
                int len1 = Math.Min(have, RingSize - first);
                Array.Copy(_ring, first, dest, pad, len1);
                if (len1 < have)
                    Array.Copy(_ring, 0, dest, pad + len1, have - len1);
            }
        }
    }

    private void TryOpen()
    {
        lock (_openLock)
        {
            if (_disposed || !_active)
                return;

            CloseLocked();

            try
            {
                _enumerator ??= new MMDeviceEnumerator();
                MMDevice device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
                var capture = new WasapiLoopbackCapture(device);

                WaveFormat fmt = capture.WaveFormat;
                _sampleRate = fmt.SampleRate;
                _channels = Math.Max(1, fmt.Channels);
                _bits = fmt.BitsPerSample;
                _isFloat = fmt.BitsPerSample == 32 && fmt.Encoding != WaveFormatEncoding.Pcm;

                capture.DataAvailable += OnData;
                capture.RecordingStopped += OnStopped;
                capture.StartRecording();

                _device = device;
                _capture = capture;
                _deviceId = device.ID;
                _needReopen = false;
                AppLog.Write($"ループバック開始: {device.FriendlyName} ({_sampleRate}Hz, {_channels}ch, {_bits}bit{(_isFloat ? " float" : "")})");
            }
            catch (Exception ex)
            {
                AppLog.WriteThrottled("loopback-open", $"ループバックを開始できません: {ex.Message}");
                CloseLocked();
            }
        }
    }

    private void Close()
    {
        lock (_openLock)
            CloseLocked();
    }

    private void CloseLocked()
    {
        WasapiLoopbackCapture? cap = _capture;
        _capture = null;
        if (cap != null)
        {
            try
            {
                cap.DataAvailable -= OnData;
                cap.RecordingStopped -= OnStopped;
                cap.StopRecording();
            }
            catch (Exception)
            {
            }
            try { cap.Dispose(); } catch (Exception) { }
        }

        try { _device?.Dispose(); } catch (Exception) { }
        _device = null;
        _deviceId = string.Empty;
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed)
            return;

        if (e.Exception != null)
            AppLog.WriteThrottled("loopback-stop", $"ループバックが停止: {e.Exception.Message}");
        _needReopen = true; // 監視スレッドが開き直す
    }

    // 既定の出力デバイスが変わった／停止したら開き直す。
    private void WatchLoop()
    {
        while (!_disposed)
        {
            // 長く（1 分以上）音が来ていないときは 3 秒周期に落とす。デバイス変更の検出が最大 3 秒遅れるだけ。
            bool longIdle = AppClock.Seconds - Volatile.Read(ref _lastData) > 60.0;
            Thread.Sleep(longIdle ? 3000 : 1500);
            if (_disposed || !_active)
                continue;

            try
            {
                bool reopen = _needReopen || _capture == null;
                if (!reopen)
                {
                    _enumerator ??= new MMDeviceEnumerator();
                    using MMDevice current = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
                    reopen = current.ID != _deviceId;
                }

                if (reopen)
                    TryOpen();
            }
            catch (Exception ex)
            {
                // 出力デバイスが一時的に無いときなど。次の周期で再試行。
                AppLog.WriteThrottled("loopback-watch", $"出力デバイスの確認に失敗: {ex.Message}");
                _needReopen = true;
            }
        }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        int bytes = e.BytesRecorded;
        if (bytes <= 0)
            return;

        int ch = _channels;
        byte[] buf = e.Buffer;

        float packetPeak = 0f;

        lock (_ringLock)
        {
            long w = _written;

            if (_isFloat)
            {
                ReadOnlySpan<float> f = MemoryMarshal.Cast<byte, float>(new ReadOnlySpan<byte>(buf, 0, bytes));
                int frames = f.Length / ch;
                for (int i = 0; i < frames; i++)
                {
                    float sum = 0f;
                    for (int c = 0; c < ch; c++)
                        sum += f[i * ch + c];
                    float mono = sum / ch;
                    _ring[(int)(w & (RingSize - 1))] = mono;
                    float am = mono < 0f ? -mono : mono;
                    if (am > packetPeak)
                        packetPeak = am;
                    w++;
                }
            }
            else
            {
                int bps = Math.Max(1, _bits / 8);
                int frames = bytes / (bps * ch);
                for (int i = 0; i < frames; i++)
                {
                    float sum = 0f;
                    for (int c = 0; c < ch; c++)
                    {
                        int idx = (i * ch + c) * bps;
                        float v;
                        switch (bps)
                        {
                            case 2: v = BitConverter.ToInt16(buf, idx) / 32768f; break;
                            case 3: v = (((buf[idx + 2] << 24) | (buf[idx + 1] << 16) | (buf[idx] << 8)) >> 8) / 8388608f; break;
                            case 4: v = BitConverter.ToInt32(buf, idx) / 2147483648f; break;
                            default: v = 0f; break;
                        }
                        sum += v;
                    }
                    float mono = sum / ch;
                    _ring[(int)(w & (RingSize - 1))] = mono;
                    float am = mono < 0f ? -mono : mono;
                    if (am > packetPeak)
                        packetPeak = am;
                    w++;
                }
            }

            _written = w;
            _peakPrev = _peakNow;
            _peakNow = packetPeak;
            Volatile.Write(ref _lastData, AppClock.Seconds);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _active = false;
        Close();
        try { _enumerator?.Dispose(); } catch (Exception) { }
        _enumerator = null;
    }
}
