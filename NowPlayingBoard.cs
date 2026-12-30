using System;
using System.Threading;

// ============================================================
// 曲情報の掲示板
//
//   TrayApp が SMTC から読んだ「いま再生中の曲」を書き込み、
//   オーディオ壁紙（描画スレッド）が読む。スレッドをまたぐので、不変のスナップショットを
//   丸ごと差し替える方式にしてある（読む側はロック不要）。
//
//   SMTC壁紙を無効にしていても、オーディオ壁紙の曲情報パネルのために更新される。
// ============================================================

/// <summary>ある時点の曲情報（不変）。</summary>
internal sealed class NowPlayingInfo
{
    public string Title { get; }
    public string Artist { get; }
    public string Album { get; }
    public byte[]? Art { get; }
    public string ArtHash { get; }
    public bool Playing { get; }

    /// <summary>曲の同一性（再生／一時停止の違いは含めない）。変わったらパネルをフェードインし直す。</summary>
    public string Key { get; }

    public NowPlayingInfo(TrackSnapshot track, bool playing)
    {
        Title = track.Title;
        Artist = track.Artist;
        Album = track.Album;
        Art = track.Art;
        ArtHash = track.ArtHash;
        Playing = playing;
        Key = $"{Title}|{Artist}|{Album}|{ArtHash}";
    }
}

internal static class NowPlayingBoard
{
    private static readonly object Gate = new object();
    private static NowPlayingInfo? _current;

    /// <summary>いまの曲情報。再生セッションがなければ null。</summary>
    public static NowPlayingInfo? Current => Volatile.Read(ref _current);

    public static void Set(TrackSnapshot? track, bool playing)
    {
        lock (Gate)
        {
            NowPlayingInfo? old = _current;

            if (track == null)
            {
                if (old != null)
                    _current = null;
                return;
            }

            // 同じ内容なら差し替えない（読む側が「変わった」と誤解しないように）
            if (old != null
                && old.Playing == playing
                && old.Title == track.Title
                && old.Artist == track.Artist
                && old.Album == track.Album
                && old.ArtHash == track.ArtHash)
            {
                return;
            }

            _current = new NowPlayingInfo(track, playing);
        }
    }
}
