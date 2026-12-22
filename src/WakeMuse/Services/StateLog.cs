using WakeMuse.Core;

namespace WakeMuse.Services;

/// <summary>
/// 状態遷移を既存のログへ流す共通の受け口。判断（変化したか、
/// 空振りが続いているか）は Core の TransitionLog が持ち、ここは
/// 時刻を付けて Log.Write へ渡すだけだ。
///
/// 使い方。経路ごとに短い名前を1つ決めて、監視の周期から
/// そのまま呼んでよい。同じ状態の間は何も書かれない。
///
///   StateLog.Note("call", "starting");
///   StateLog.Note("call", "active", $"cardMs={ms}");
///   StateLog.Note("dictation", "recording");
///   StateLog.Miss("call", "phone-button", $"candidates={n}");
///   StateLog.Found("call");
///   StateLog.Note("standby", "following", reason);
///   StateLog.Note("nav", "failed", $"http={http}");
///
/// 経路の名前は call / dictation / standby / nav / wake のように
/// 少なく保つ。細かく分けると、固まった回に全部の経路を1行で
/// 読む Snapshot の意味が薄れる。
///
/// 要約に入れてよいのは件数、理由の短い語、所要時間、状態の旗
/// だけだ。チャットの本文、書きかけ、発話、題名は入れない。
/// ログは非常用の口から Muse へ渡るので、画面の中身を
/// 写す場所にはしない。
/// </summary>
internal static class StateLog
{
    static readonly TransitionLog Transitions = new();

    internal static void Note(string channel, string state, string? summary = null) =>
        Write(Transitions.Note(channel, state, Environment.TickCount64, summary));

    internal static void Miss(string channel, string key, string? summary = null) =>
        Write(Transitions.Miss(channel, key, Environment.TickCount64, summary));

    internal static void Found(string channel, string? summary = null) =>
        Write(Transitions.Found(channel, Environment.TickCount64, summary));

    /// <summary>全部の経路の今の状態。固まったと判断した回の1行に添える。</summary>
    internal static string Snapshot() => Transitions.Snapshot();

    static void Write(string? line)
    {
        if (line is null) return;
        // 空振りの畳みと次の空振りが同時に来る回は2行になる。
        // ログは1行1件の形を保つ
        foreach (var one in line.Split('\n')) Log.Write(one);
    }
}
