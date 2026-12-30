using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.CompilerServices;

// ============================================================
// 自前のピクセル処理（GDI+ の「遅い経路」を避けるためのもの）
//
// 【なぜ必要か】
//   GDI+ の DrawImage は、ImageAttributes（色変換・ラップ指定）を付けたり、拡大縮小しながら
//   半透明合成したりすると、SIMD 最適化の効かない汎用経路に落ちる。
//   実測（Core m3-7Y32）では 1 ピクセルあたり約 35ns かかり、83 万ピクセル（2304×1440 の 1/2 縮小面）の
//   背景を 1 回拡大するだけで 30〜50ms だった。
//
//   ここの UpscaleBilinear は、同じ双一次補間を整数演算だけで書いたもの。
//   2 チャンネルずつ（R,B と A,G）まとめて 1 回の掛け算で補間する定番の技を使うので、
//   1 ピクセルあたり数 ns で済む（想定：83 万ピクセルで数 ms）。
//
// 【v6 で足した軽量化】（改善案：DeepSeek B-8 / ChatGPT 4-B / Claude #10）
//   ・縦方向の補間（ほぼ全ピクセルがここ）を System.Numerics.Vector で一度に 4〜8 画素ずつ計算する。
//     SIMD が使えない環境では従来のスカラー版に自動で戻る。
//   ・横方向の対応表と作業用の配列は、スレッドごとに使い回す。
//     以前は呼ぶたびに new していた（1 秒に十数回 → GC の種）。
//     対応表は (src 幅, dst 幅) が同じなら作り直さない。
//   ・[AggressiveOptimization]：段階的 JIT（最初は最適化なしで走る）を飛ばして、最初の呼び出しから最適化済みで動かす。
//     「起動直後の audio.upscale が極端に遅い」原因の切り分けにもなる。
//     （それでも遅いなら Debug ビルドで動かしている可能性が高い。Release ビルドで確認すること）
// ============================================================

internal static unsafe class FastImage
{
    /// <summary>
    /// a と b を w/256 の比率で混ぜる（w = 0..256）。ARGB を 2 チャンネルずつ並列に計算する。
    /// 各チャンネル 8bit × 係数 256 は 16bit に収まるので、桁あふれしない。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Lerp(int a, int b, int w)
    {
        uint ua = (uint)a;
        uint ub = (uint)b;
        uint iw = (uint)(256 - w);
        uint uw = (uint)w;

        uint rb = (((ua & 0x00FF00FFu) * iw + (ub & 0x00FF00FFu) * uw) >> 8) & 0x00FF00FFu;
        uint ag = (((ua >> 8) & 0x00FF00FFu) * iw + ((ub >> 8) & 0x00FF00FFu) * uw) & 0xFF00FF00u;
        return (int)(rb | ag);
    }

    // スレッドごとの作業用バッファ（呼ぶたびに new しない）。ライブ壁紙は 1 画面 = 1 描画スレッドなので衝突しない。
    [ThreadStatic] private static int[]? t_table;   // 横方向の対応表（dw × 3）
    [ThreadStatic] private static int[]? t_rows;    // 補間済みの 2 行（dw × 2）
    [ThreadStatic] private static int t_tableSw;    // 対応表を作ったときの src 幅（0 = 未作成）
    [ThreadStatic] private static int t_tableDw;    // 対応表を作ったときの dst 幅

    /// <summary>
    /// src（32bpp PArgb）を dst 全体へ双一次補間で拡大して書き込む（上書き）。
    /// 端は端の画素を延ばす（Clamp）ので、GDI+ のように端がにじんだり、反対側の色が回り込んだりしない。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void UpscaleBilinear(Bitmap src, Bitmap dst)
    {
        int sw = src.Width;
        int sh = src.Height;
        int dw = dst.Width;
        int dh = dst.Height;
        if (sw < 1 || sh < 1 || dw < 1 || dh < 1)
            return;

        BitmapData sd = src.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        BitmapData dd;
        try
        {
            dd = dst.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        }
        catch
        {
            src.UnlockBits(sd);
            throw;
        }

        try
        {
            int sPitch = sd.Stride / 4;
            int dPitch = dd.Stride / 4;
            int* sBase = (int*)sd.Scan0;
            int* dBase = (int*)dd.Scan0;

            // 作業用バッファ：足りなければ大きいものに作り直す（作り直したら対応表は無効）。
            int[]? table = t_table;
            if (table == null || table.Length < dw * 3)
            {
                table = new int[dw * 3];
                t_table = table;
                t_tableSw = 0;
                t_tableDw = 0;
            }
            int[]? rows = t_rows;
            if (rows == null || rows.Length < dw * 2)
            {
                rows = new int[dw * 2];
                t_rows = rows;
            }
            bool tableValid = t_tableSw == sw && t_tableDw == dw;

            fixed (int* tp = table)
            fixed (int* rp = rows)
            {
                // 横方向の対応表：dst の x ごとに「src のどの 2 画素を、どの比率で混ぜるか」
                int* xi0 = tp;
                int* xi1 = tp + dw;
                int* xw = tp + dw * 2;

                if (!tableValid)
                {
                    for (int x = 0; x < dw; x++)
                    {
                        float fx = (x + 0.5f) * sw / dw - 0.5f;
                        if (fx < 0f)
                            fx = 0f;
                        int i0 = (int)fx;
                        if (i0 > sw - 1)
                            i0 = sw - 1;
                        int i1 = i0 + 1 < sw ? i0 + 1 : i0;
                        xi0[x] = i0;
                        xi1[x] = i1;
                        xw[x] = i1 == i0 ? 0 : Math.Min(256, (int)((fx - i0) * 256f));
                    }
                    t_tableSw = sw;
                    t_tableDw = dw;
                }

                int* rowA = rp;          // 上の行（src の r0 行を dst の幅に伸ばしたもの）
                int* rowB = rp + dw;     // 下の行（src の r1 行）
                int idxA = -1;
                int idxB = -1;

                for (int y = 0; y < dh; y++)
                {
                    float fy = (y + 0.5f) * sh / dh - 0.5f;
                    if (fy < 0f)
                        fy = 0f;
                    int r0 = (int)fy;
                    if (r0 > sh - 1)
                        r0 = sh - 1;
                    int r1 = r0 + 1 < sh ? r0 + 1 : r0;
                    int wy = r1 == r0 ? 0 : Math.Min(256, (int)((fy - r0) * 256f));

                    // 必要な 2 行を用意する。dst の行が進むと「下の行」が「上の行」になるので、入れ替えて使い回す。
                    if (idxA != r0)
                    {
                        if (idxB == r0)
                        {
                            int* t = rowA; rowA = rowB; rowB = t;
                            int ti = idxA; idxA = idxB; idxB = ti;
                        }
                        else
                        {
                            FillRow(sBase + (long)r0 * sPitch, rowA, xi0, xi1, xw, dw);
                            idxA = r0;
                        }
                    }
                    if (idxB != r1)
                    {
                        FillRow(sBase + (long)r1 * sPitch, rowB, xi0, xi1, xw, dw);
                        idxB = r1;
                    }

                    int* drow = dBase + (long)y * dPitch;
                    if (wy == 0)
                        Buffer.MemoryCopy(rowA, drow, (long)dw * 4, (long)dw * 4);
                    else
                        LerpRow(rowA, rowB, drow, dw, wy);
                }
            }
        }
        finally
        {
            dst.UnlockBits(dd);
            src.UnlockBits(sd);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FillRow(int* srow, int* buf, int* xi0, int* xi1, int* xw, int dw)
    {
        for (int x = 0; x < dw; x++)
            buf[x] = Lerp(srow[xi0[x]], srow[xi1[x]], xw[x]);
    }

    /// <summary>
    /// 2 本の行 a, b を w/256 の比率で混ぜて d に書く（縦方向の補間。拡大では全ピクセルがここを通る）。
    /// Lerp と同じ計算を、Vector&lt;uint&gt; で 4〜8 画素ずつまとめて行う。端数はスカラーで処理する。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void LerpRow(int* a, int* b, int* d, int n, int w)
    {
        int x = 0;

        if (Vector.IsHardwareAccelerated)
        {
            int lanes = Vector<uint>.Count;
            if (n >= lanes)
            {
                var mask = new Vector<uint>(0x00FF00FFu);
                var hiMask = new Vector<uint>(0xFF00FF00u);
                var vw = new Vector<uint>((uint)w);
                var viw = new Vector<uint>((uint)(256 - w));

                for (; x <= n - lanes; x += lanes)
                {
                    Vector<uint> va = Unsafe.ReadUnaligned<Vector<uint>>(a + x);
                    Vector<uint> vb = Unsafe.ReadUnaligned<Vector<uint>>(b + x);

                    Vector<uint> rb = Vector.ShiftRightLogical((va & mask) * viw + (vb & mask) * vw, 8) & mask;
                    Vector<uint> ag = ((Vector.ShiftRightLogical(va, 8) & mask) * viw
                                     + (Vector.ShiftRightLogical(vb, 8) & mask) * vw) & hiMask;

                    Unsafe.WriteUnaligned(d + x, rb | ag);
                }
            }
        }

        for (; x < n; x++)
            d[x] = Lerp(a[x], b[x], w);
    }

    /// <summary>
    /// 四隅を丸く切り抜く（円の外側のピクセルを透明にする）。
    /// 角丸のクリップ領域をアンチエイリアス付きで毎フレーム使うのは重いので、
    /// 絵を作るときに一度だけ四隅を抜いておき、あとは 1:1 で重ねるだけにする。
    /// </summary>
    public static void ClearRoundedCorners(Bitmap bmp, int radius)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int r = Math.Min(radius, Math.Min(w, h) / 2);
        if (r < 1)
            return;

        BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        try
        {
            int pitch = d.Stride / 4;
            int* basePtr = (int*)d.Scan0;
            float rr = r * r;

            for (int y = 0; y < r; y++)
            {
                for (int x = 0; x < r; x++)
                {
                    float dx = x + 0.5f - r;
                    float dy = y + 0.5f - r;
                    if (dx * dx + dy * dy <= rr)
                        continue; // 円の内側は残す

                    basePtr[(long)y * pitch + x] = 0;                          // 左上
                    basePtr[(long)y * pitch + (w - 1 - x)] = 0;                // 右上
                    basePtr[(long)(h - 1 - y) * pitch + x] = 0;                // 左下
                    basePtr[(long)(h - 1 - y) * pitch + (w - 1 - x)] = 0;      // 右下
                }
            }
        }
        finally
        {
            bmp.UnlockBits(d);
        }
    }
}
