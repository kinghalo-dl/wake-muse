namespace WakeMuse.Core;

/// <summary>
/// 復帰の瞬間に出す静止画（2026-12-22 作者採用）。隠れる前のページの
/// 絵をメモリにだけ持ち、戻した最初のフレームで出し、本物のページが
/// 描けた合図で差し替える。速さと滑らかさのための見た目だけの物で、
/// 操作は下の本物へ届く。
///
/// ファイルへ残すのは、起動で最初に出すメインチャットの1枚だけ
/// （2026-12-22 作者決定）。このユーザーにしか開けない形で包む。
/// ほかのチャットの絵はメモリにだけ持つ。
/// </summary>
public sealed record RestoreFrame(byte[] Png, string Url, double Width, double Height, long AtTick)
{
    /// <summary>この絵がそのページの物か。スレッドはID、ルートは
    /// メインチャットの印で照らす。クエリや末尾の違いは気にしない。</summary>
    public static bool SamePage(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        var ma = ChatUrl.ChatMark(a);
        return ma is not null && ma == ChatUrl.ChatMark(b);
    }

    /// <summary>窓の大きさが変わっていたら絵は出さない。引き伸ばした
    /// 絵は位置がずれて見えるので、ページ色の覆いへ落とす方が正直だ。</summary>
    public static bool SizeMatches(double w, double h, double frameW, double frameH) =>
        Math.Abs(w - frameW) <= 1.5 && Math.Abs(h - frameH) <= 1.5;

    /// <summary>通話の面へ出す静止画の寸法照合。右のページは表示幅を
    /// ズームで割った CSS 幅で描かれるので、全幅で撮った絵だけが
    /// そのまま重なる。半幅の絵や、窓の大きさが違うときの絵は
    /// 引き伸ばされて位置がずれるので出さない（ベタの覆いへ落とす）。
    /// 差し替え先はアバターで、同じページ同士の重なりではないため、
    /// 復帰の照合（SizeMatches）より少し緩くする。</summary>
    public static bool CallPaneMatches(double frameW, double frameH, double cssW, double paneH)
    {
        if (cssW <= 0 || paneH <= 0) return false;
        var tolW = Math.Max(10, cssW * 0.02);
        var tolH = Math.Max(10, paneH * 0.02);
        return Math.Abs(frameW - cssW) <= tolW && Math.Abs(frameH - paneH) <= tolH;
    }

    /// <summary>起動の絵として残してよいか。起動で開くのはメインチャットだけ。</summary>
    public bool ForStartup => ChatUrl.IsMainChatUrl(Url);

    const int FileMark = 0x31464D57;   // WMF1

    public byte[] Pack()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write(FileMark); w.Write(Url); w.Write(Width); w.Write(Height);
            w.Write(Png.Length); w.Write(Png);
        }
        return ms.ToArray();
    }

    /// <summary>壊れた物や別の形の物は null。絵が無い起動に戻るだけにする。</summary>
    public static RestoreFrame? Unpack(byte[] data, long atTick)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(data));
            if (r.ReadInt32() != FileMark) return null;
            var url = r.ReadString(); var w = r.ReadDouble(); var h = r.ReadDouble();
            var n = r.ReadInt32();
            if (n <= 0 || n > data.Length) return null;
            var png = r.ReadBytes(n);
            var frame = new RestoreFrame(png, url, w, h, atTick);
            return png.Length == n && frame.ForStartup ? frame : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or FormatException) { return null; }
    }
}

/// <summary>ページごとに最新の1枚だけを持つ小さな棚。古い順に捨てる。</summary>
public sealed class RestoreFrameStore
{
    readonly List<RestoreFrame> _frames = new();
    readonly int _capacity;

    public RestoreFrameStore(int capacity = 3) => _capacity = Math.Max(1, capacity);

    public void Put(RestoreFrame frame)
    {
        _frames.RemoveAll(f => RestoreFrame.SamePage(f.Url, frame.Url));
        _frames.Add(frame);
        while (_frames.Count > _capacity) _frames.RemoveAt(0);
    }

    public RestoreFrame? Find(string? url)
    {
        for (var i = _frames.Count - 1; i >= 0; i--)
            if (RestoreFrame.SamePage(_frames[i].Url, url)) return _frames[i];
        return null;
    }

    public int Count => _frames.Count;
    public void Clear() => _frames.Clear();
}
