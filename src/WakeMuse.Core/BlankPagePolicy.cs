namespace WakeMuse.Core;

/// <summary>
/// 遷移は成功したのに中身が描けていない白画面への手当て。
///
/// WebReloadPolicy が受け持つのは NavigationCompleted の失敗
/// （503、timed out 等）だけで、200 で返った文書のスクリプトが
/// 転んで何も描けなかった回は「成功」として素通りする。しかも
/// 成功のたびに失敗の回数は数え直されるので、白画面を同じ
/// カウンタで数えると、読み直すたびに回数が戻って永久に
/// 読み直し続ける。だから白画面は別の連続回数で数え、
/// 数え直すのは「中身が描けていることを確かめた回」と
/// 「本人が手で読み直した回」だけにする。
///
/// 白画面かどうかを決めるのは呼ぶ側（入力欄や本文の有無を
/// ページへ聞く分）。ここは「何回続いたら何秒置いて読み直すか」
/// だけを持ち、WebView2 にも WPF にも依存しない。
///
/// 判定の材料についての注意。読み込みの途中は描けていなくて
/// 当たり前なので、呼ぶ側は遷移の完了から少し置いて（描ける
/// はずの時間を過ぎてから）1回だけ聞くこと。聞くたびに白いと
/// 数える形にすると、遅い回線の正常な読み込みを白画面に
/// してしまう。
/// </summary>
public sealed class BlankPagePolicy
{
    public const int MaxAttempts = 3;
    static readonly TimeSpan[] Delays =
    {
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10),
    };

    /// <summary>白画面で読み直した連続回数。</summary>
    public int Attempts { get; private set; }

    /// <summary>上限まで読み直しても描けなかった。画面に理由を出す判断材料。</summary>
    public bool GaveUp { get; private set; }

    /// <summary>中身が描けていることを確かめた。連続回数を畳む。</summary>
    public void OnContentConfirmed()
    {
        Attempts = 0;
        GaveUp = false;
    }

    /// <summary>本人が手で読み直した（F5 等）。自動の上限は持ち越さない。</summary>
    public void OnManualReload() => OnContentConfirmed();

    /// <summary>
    /// 描けているはずの時刻に聞いて、白かった回に呼ぶ。
    /// 読み直すなら待ち時間を返す。
    ///
    /// 通話中・通話開始中は仕掛けず、回数も消費しない。左の
    /// チャットが白くても通話は右で成立しているので、通話の
    /// 最中に読み直しを重ねる理由が無い。通話が終わった後の
    /// 判定から数え直せるように、連続回数はそのまま残す。
    /// </summary>
    public TimeSpan? OnBlank(bool callBusy)
    {
        if (callBusy) return null;
        if (Attempts >= MaxAttempts)
        {
            GaveUp = true;
            return null;
        }
        return Delays[Attempts++];
    }
}
