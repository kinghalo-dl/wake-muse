using WakeMuse.Core;

/// <summary>
/// Web/JS系の規則（音声入力の戻し方と、通話の覆いの外し方）。
/// どちらも2026-12-22の不具合の片側で、画面側の探索は
/// tests/voice-script と tests/call-script が持ち、こちらは
/// 「観測した姿から、状態をどう進めるか」だけを見る。
/// </summary>
internal static class WebChecks
{
    internal static void Run(Action<string, bool> Check)
    {
        // ── 録音の見張り ── ピルを拾えない回に、時間だけで
        // 「向こうで終わった」と読んでいたのが録音が残る形だった
        Check("ピルが見えている間は録音中のまま",
            DictationRules.DecideWatch(true, true, false, 60000, 0)
                == DictationRules.Watch.Keep);
        Check("ピルを一度も見ていなくても、時間だけでは終わったことにしない",
            DictationRules.DecideWatch(false, false, false, 60000, 99)
                == DictationRules.Watch.Keep);
        Check("見えていたピルが消えたら向こうで終わった",
            DictationRules.DecideWatch(true, false, true, 5000, 2)
                == DictationRules.Watch.Ended);
        Check("ピルの1回の見落としでは終わったことにしない",
            DictationRules.DecideWatch(true, false, false, 5000, 1)
                == DictationRules.Watch.Keep);
        Check("入力欄のまま3秒たったら、録音は立たなかったと読む",
            DictationRules.DecideWatch(false, false, true, 3000, 2)
                == DictationRules.Watch.NeverAppeared);
        Check("マイクを押した直後の入力欄は、まだ待つ",
            DictationRules.DecideWatch(false, false, true, 400, 8)
                == DictationRules.Watch.Keep);

        // ── 空振りの後の戻し先 ── 終わった証拠が無い限り録音中が正直だ
        Check("停止が空振りしてピルが残る回は録音中へ戻す",
            DictationRules.AfterMiss(true, false)
                == DictationRules.Recovery.KeepRecording);
        Check("ピルも入力欄も見えない回も待機へ落とさない",
            DictationRules.AfterMiss(false, false)
                == DictationRules.Recovery.KeepRecording);
        Check("入力欄が戻っている回だけ文字の待ちへ進む",
            DictationRules.AfterMiss(false, true)
                == DictationRules.Recovery.WaitForText);
        Check("ピルと入力欄が両方見える回は録音を優先する",
            DictationRules.AfterMiss(true, true)
                == DictationRules.Recovery.KeepRecording);

        // ── 書きかけ ── 追記も新規も同じに拾い、空は送信待ちにしない
        Check("書きかけへの追記は文字が入ったと読む",
            DictationRules.HasDictatedText("書きかけ", "書きかけ、喋った分"));
        Check("空のところへの文字起こしも入ったと読む",
            DictationRules.HasDictatedText("", "喋った分"));
        Check("書きかけだけでは送信待ちに寄せない",
            !DictationRules.HasDictatedText("書きかけ", "書きかけ"));
        Check("無音で止めて空のままなら入っていない",
            !DictationRules.HasDictatedText("", "")
            && !DictationRules.HasDictatedText("書きかけ", "")
            && !DictationRules.HasDictatedText(null, null));

        // ── 通話の覆い ── カードが出た瞬間ではなく、アバターだけの
        // 形が確かめられた瞬間に外す。カード表示への判定も覆いの下だ
        Check("カードの姿の間は覆いを外さない",
            CallReveal.Decide("card", true, 0) == CallReveal.Decision.Hold
            && CallReveal.Decide("card", true, CallReveal.CoverGraceMs - 1)
                == CallReveal.Decision.Hold);
        Check("アバターの印が付いただけでは外さない",
            CallReveal.Decide("avatar", false, 100) == CallReveal.Decision.Hold);
        Check("形が確かめられたら、その場で外す",
            CallReveal.Decide("avatar", true, 150) == CallReveal.Decision.Avatar);
        Check("猶予を過ぎたらカード表示で確定する",
            CallReveal.Decide("card", true, CallReveal.CoverGraceMs)
                == CallReveal.Decision.Card
            && CallReveal.Decide("avatar", false, CallReveal.CoverGraceMs + 5000)
                == CallReveal.Decision.Card
            && CallReveal.Decide("", false, CallReveal.CoverGraceMs)
                == CallReveal.Decision.Card);
        Check("猶予の直前に整ったアバターは、カードへ落とさない",
            CallReveal.Decide("avatar", true, CallReveal.CoverGraceMs + 1)
                == CallReveal.Decision.Avatar);
    }
}
