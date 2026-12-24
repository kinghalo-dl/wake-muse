namespace WakeMuse.Core;

/// <summary>通話の入口。声（合言葉・声の命令）か、ボタン（画面の通話ボタン・トレイ）か。</summary>
public enum CallEntry { Voice, Button }

/// <summary>
/// 通話をどのチャットで始めるかの決定（2026-12-22 夜、作者決定で入口基準に変更）。
///
/// 声で入った回（合言葉・声の命令）は、どのチャットを開いていても
/// まず通話用チャットへ遷移してから通話を始める。ベッドから
/// 「ミューズ」と言ったときに、最後に開いていた作業のチャットへ
/// 通話が入る形にはしない。
///
/// ボタンで入った回は遷移せず、今開いているページのまま通話を
/// 始める。見ているチャットを通話用へ勝手に移すと、遷移の読み込み
/// （実機では数秒、muse.ai が 503 の白いページを返す回は10秒超）が
/// そのまま通話開始の待ち時間になり、しかも通話が終わったあとに
/// 元のチャットへ戻る遷移まで付いてくる。
///
/// 通話用が未設定の回は、声でも遷移せず今のページで始める
/// （通話自体を失敗させない）。ボタンで、チャットではない画面
/// （ホーム等）を開いている回は、そのページで始める根拠が無いので
/// 通話用へ行く（通話用も無ければ始められない）。
///
/// ここは判定だけ。右の通話専用がそのチャットを持っているかはアプリ側が見る。
/// </summary>
public static class CallRouting
{
    /// <param name="ChatId">通話を始めるチャット。空なら始められない。</param>
    /// <param name="Dedicated">通話用サブチャットかどうか。</param>
    /// <param name="Navigate">今のページから遷移が要るかどうか。</param>
    public readonly record struct Target(string ChatId, bool Dedicated, bool Navigate)
    {
        public bool CanStart => ChatId.Length > 0;
        /// <summary>ログ用の短い名前。IDそのものは出さない。</summary>
        public string Describe => !CanStart ? "none"
            : Dedicated ? (Navigate ? "dedicated-nav" : "dedicated")
            : "current";
    }

    /// <param name="entry">入口（声かボタンか）。呼び側が入口ごとに固定で渡す。</param>
    /// <param name="currentUrl">今開いているページのURL。</param>
    /// <param name="dedicatedId">設定された通話用チャットのID（空でもよい）。</param>
    public static Target Decide(CallEntry entry, string? currentUrl, string? dedicatedId)
    {
        var dedicated = (dedicatedId ?? "").Trim();
        var current = ChatUrl.ExtractChatId(currentUrl) ?? "";
        var currentIsDedicated = dedicated.Length > 0
            && current.Equals(dedicated, StringComparison.OrdinalIgnoreCase);
        if (entry == CallEntry.Voice)
        {
            // 声: 通話用へ。未設定なら今のページ（遷移なし）で始める。
            if (dedicated.Length > 0)
                return new Target(dedicated, Dedicated: true, Navigate: !currentIsDedicated);
            return new Target(current, Dedicated: false, Navigate: false);
        }
        // ボタン: 今のページのまま。チャットでない画面の回だけ通話用へ。
        if (current.Length > 0)
            return new Target(current, currentIsDedicated, Navigate: false);
        if (dedicated.Length == 0) return new Target("", false, false);
        return new Target(dedicated, Dedicated: true, Navigate: true);
    }

    /// <summary>開始の source 文字列から入口を決める。声の経路は wake-word / wake-command。</summary>
    public static CallEntry EntryOf(string? source) =>
        source is "wake-word" or "wake-command" ? CallEntry.Voice : CallEntry.Button;
}

/// <summary>
/// 下部の音声入力（文字の入力で、Muse は喋らない）の状態。
/// マイクボタンで実証済みの遷移をそのまま持ってくる。
/// 押す→録音、もう一度→文字起こしが入力欄へ入って送信待ち、
/// さらにもう一度→送信。長押しは取り消しで、意味は押し始めた
/// 状態で固定する（押している間に状態が変わっても化けない）。
/// </summary>
public enum DictationState { Idle, Starting, Recording, Transcribing, SendReady, Sending, Failed }

public enum DictationTap { None, Start, Stop, Send }

public static class DictationRules
{
    /// <summary>長押しの成立。600ms。</summary>
    public const int LongPressMs = 600;

    /// <summary>
    /// タップの意味。ミュート中と通話中は録音を始めない。ミュートは
    /// マイク取得自体を止める約束で、通話中は公式通話がマイクを持って
    /// いる。ただし録音済みの分を止める・送る操作まで塞がない。
    /// 始めることだけを止める。
    /// </summary>
    public static DictationTap Tap(DictationState state, bool muted, bool callBusy) => state switch
    {
        DictationState.Idle or DictationState.Failed =>
            muted || callBusy ? DictationTap.None : DictationTap.Start,
        DictationState.Recording => DictationTap.Stop,
        DictationState.SendReady => callBusy ? DictationTap.None : DictationTap.Send,
        // 開始中・文字起こし中・送信中は向こうの返事待ち。連打で二重に
        // 押すと、録音が始まってすぐ止まるような事故になる
        _ => DictationTap.None,
    };

    /// <summary>長押しで取り消せる状態か。録音中と送信待ちだけ。</summary>
    public static bool CanCancel(DictationState state) =>
        state is DictationState.Recording or DictationState.SendReady;

    /// <summary>押せない見た目にするか（待機なのに始められない回）。</summary>
    public static bool Blocked(DictationState state, bool muted, bool callBusy) =>
        state is DictationState.Idle or DictationState.Failed && (muted || callBusy);

    /// <summary>
    /// 合言葉の聞き取りを止めておく区間。録音中に「ミューズ」と
    /// 言ったら通話が始まってしまう形を避ける。文字起こし待ちからは
    /// マイクが空いているので、聞き取りは戻してよい。
    /// </summary>
    public static bool HoldsMicrophone(DictationState state) =>
        state is DictationState.Starting or DictationState.Recording;

    /// <summary>
    /// 音声入力の一連の流れが終わるまで、合言葉で通話を始めない区間。
    /// マイクを掴んでいる開始中・録音中はもちろん、文字起こし中・
    /// 送信中・送信待ちも含める。送信待ちではマイクは空いているが、
    /// 利用者はまだ音声入力の文脈にいて、文章への言及や言い直しで
    /// 「ミューズ」と口にすることが普通にある。それを通話の呼びかけ
    /// として拾うと、入力途中の文章を置いて通話が始まってしまう。
    /// 区間は「送信されるか、取り消されて待機へ戻るまで」で閉じる。
    /// 失敗は2秒で待機へ戻るだけの過渡で、その間の声は音声入力にも
    /// 入らないので含めない（待機と同じ扱い）。
    /// </summary>
    public static bool SuppressesWakeWord(DictationState state) =>
        state is not (DictationState.Idle or DictationState.Failed);

    /// <summary>
    /// 文字起こしが入ったか。判定は「録音前の文字列から変わったか」だけで、
    /// 書きかけへの追記も、書きかけが無いところへの新規も同じに拾う。
    /// 空になった回は入ったとは読まない（無音で止めた回を送信待ちに
    /// 寄せると、空の入力欄のまま送信の顔が出続ける）。
    /// </summary>
    public static bool HasDictatedText(string? before, string? now) =>
        !string.IsNullOrEmpty(now) && now != (before ?? "");

    /// <summary>見張りが1回ぶんの観測で決める分。</summary>
    public enum Watch { Keep, Ended, NeverAppeared }

    /// <summary>
    /// ピルが一度も見えていない回を、時間だけで「向こうで終わった」と
    /// 読まない。2026-12-22の録音が残る回はこれが片側の犯人で、ピルの
    /// 形を拾えないまま4秒過ぎると見張りが終わったことにして、こちらは
    /// 文字起こし待ちから待機へ戻り、向こうだけが録り続けていた。
    /// 終わったと読めるのは、見えていたピルが消えた回と、入力欄が
    /// 戻ってきている回だけだ。どちらでもない間は録音中のままにする。
    /// 推測で進めると、録れているのにボタンだけ待機に戻る一番困る形になる。
    /// </summary>
    /// <param name="gonePolls">ピルが見えない観測が続いた回数（今回を含む）。</param>
    public static Watch DecideWatch(bool pillSeen, bool pill, bool hasComposer,
        long elapsedMs, int gonePolls)
    {
        if (pill) return Watch.Keep;
        if (pillSeen) return gonePolls >= 2 ? Watch.Ended : Watch.Keep;
        // マイクを押した直後は入力欄がまだ残っている。3秒たっても
        // 入力欄のままなら、録音は立たなかったか、もう終わっている
        return hasComposer && elapsedMs >= 3000 && gonePolls >= 2
            ? Watch.NeverAppeared : Watch.Keep;
    }

    /// <summary>停止や取り消しが空振りした後の戻し先。</summary>
    public enum Recovery { KeepRecording, WaitForText }

    /// <summary>
    /// 空振りのあとは、失敗の顔を出して待機へ戻さない。こちらは録音を
    /// 始めたことを知っているので、終わった証拠が無い限り録音中が
    /// 正直な状態だ。入力欄が戻っている回だけは、向こうで終わっている
    /// 証拠があるので文字の待ちへ進む（入っていれば送信待ち、空なら
    /// 待機へ落ちる）。録音中に戻せば、もう一度押す・長押しで捨てる・
    /// Web側で止める、のどれも生きていて、見張りが終わりを拾う。
    /// </summary>
    public static Recovery AfterMiss(bool pill, bool hasComposer) =>
        hasComposer && !pill ? Recovery.WaitForText : Recovery.KeepRecording;
}

/// <summary>
/// 右の通話専用が待機するチャット（2026-12-22 夜、入口基準に合わせて整理）。
/// 左はチャットのまま触らず、通話は毎回右で始める。だから右が今どの
/// チャットを持っているかが、通話開始の速さを全部決める。
///
/// 声の回は通話用で始まる決まりなので、待機先は通話用があれば常に
/// 通話用にする（前面・背景で切り替えない）。通話用が未設定の回だけ、
/// ボタンで今のページから始める回に備えて左のチャットへ追従する。
///
/// ここは「どこで待機するか」の判定だけ。左が落ち着くまで少し置くこと、
/// 短い間の切り替えは最後の1つだけに移ることはアプリ側のタイマーが持つ。
/// </summary>
public static class CallStandby
{
    /// <param name="ChatId">待機するチャット。空なら待機先が無い。</param>
    /// <param name="Kind">ログ用の短い名前（follow / dedicated）。IDは含まない。</param>
    public readonly record struct Target(string ChatId, string Kind)
    {
        public bool HasTarget => ChatId.Length > 0;
    }

    public static Target Decide(string? leftUrl, string? dedicatedId)
    {
        var dedicated = (dedicatedId ?? "").Trim();
        if (dedicated.Length > 0) return new Target(dedicated, "dedicated");
        var current = ChatUrl.ExtractChatId(leftUrl) ?? "";
        return current.Length > 0 ? new Target(current, "follow") : new Target("", "");
    }
}

/// <summary>
/// 右にもう1枚置く「今見ているチャット」の温かいコピー（2026-12-23 作者案）。
/// 右の待機は通話用が既定で、ボタンで今のページから始める回は、その場で
/// 右を通話用から今のチャットへ移して読み直す分（実機で waitChat 約1.1秒）と、
/// 読み終わってから通話ボタンが有効になるまでの分（同 約1.3秒）が乗っていた。
/// 左の切り替えに追従して裏で同じチャットを読み込み済みにしておけば、
/// 始める瞬間は読み込み済みの面へ切り替えるだけで済む。負担は WebView を
/// 1枚余分に生かす分で、タブを1つ開く程度だ。
///
/// ここは判定だけ。追従の置き時間と、間に合っていない回の扱いはアプリ側が持つ。
/// </summary>
public static class CallMirror
{
    /// <summary>コピーが待機するチャット。左がチャットでない回は空（待機先なし）。</summary>
    public static CallStandby.Target Decide(string? leftUrl)
    {
        var current = ChatUrl.ExtractChatId(leftUrl) ?? "";
        return current.Length > 0 ? new CallStandby.Target(current, "mirror")
            : new CallStandby.Target("", "");
    }

    public enum Page { Primary, Mirror }

    /// <summary>
    /// 通話をどちらの面で受けるか。通話用で始める回は今までどおり主の面
    /// （待機が通話用に合わせてある）。今のページで始める回だけ、コピーが
    /// そのチャットを持っている回はコピーの面へ行き、持っていない回は
    /// 主の面で今までどおり遷移して始める（コピーの追従が間に合って
    /// いない回を、始まらない理由にはしない）。
    /// </summary>
    public static Page ChoosePage(bool targetDedicated, bool mirrorHoldsTarget) =>
        !targetDedicated && mirrorHoldsTarget ? Page.Mirror : Page.Primary;
}

/// <summary>
/// 隠れている間に左のチャットも通話用へ移しておくかどうか
/// （2026-12-22 作者決定）。左はずっとチャット、右が通話専用にした
/// 結果、バックグラウンドからの通話では左が別のチャットのままで
/// 通話の文字起こしが左に出なかった。その引き換えを、隠れている間に
/// 左も移しておく形で解く。声で出てきた回はそのまま通話が始まり、
/// マウスで出てきた回は元々開いていたページへ戻して出す。
///
/// 移すのは隠れた回だけだ。見えているまま前面から外れただけの回に
/// 移すと、本人の目の前でページが変わる。
///
/// 書きかけは理由にしない（2026-12-22 作者指摘）。実機では履歴で
/// 戻る回は書きかけごと返り、URLで直接戻る回だけ空だったので、
/// アプリ側は履歴を先に試し、空だった回にだけ控えを書き戻す。
/// 制限を置くより、そちらの方が単純で、書きかけがあっても
/// 文字起こしが出る。
/// 止めるのは音声入力の途中だけだ。録音・文字起こし・送信待ちは
/// こちらの状態で、遷移すると下部のボタンと入力欄がずれる。
///
/// チャットと呼べるページだけを移す。ルートURLはログイン画面でも
/// 同じなので、入力欄が読めたことと合わせて判定する。スレッドでも
/// 入力欄が読めない回（503や読み込み途中）は、描けていないページを
/// 戻る先として覚えることになるので移さない。
/// </summary>
public static class HiddenStandby
{
    /// <returns>戻る先の印（スレッドIDか MainChat）。空なら左は移さない。</returns>
    public static string ParkMark(bool hidden, string? leftUrl, string? dedicatedId,
        DictationState dictation, bool composerReadable)
    {
        var dedicated = (dedicatedId ?? "").Trim();
        if (!hidden || dedicated.Length == 0 || !composerReadable) return "";
        if (dictation is not (DictationState.Idle or DictationState.Failed)) return "";
        if (ChatUrl.MatchesChat(leftUrl, dedicated)) return "";
        return ChatUrl.ChatMark(leftUrl) ?? "";
    }

    /// <summary>
    /// 呼び出しの経路の線引き。チャットを見るつもりの呼び出しは
    /// 元のページへ戻し、通話の呼び出しは通話用のまま始める。
    /// ホットキーはマウスではないが、チャットを見るつもりなので
    /// 戻す側だ。トレイの「通話」は通話の側で、トレイの「設定」は
    /// 窓を開いてから設定を出すので戻す側に入る。
    /// </summary>
    public static bool ReturnsToChat(string? source) => (source ?? "") switch
    {
        "tray" or "hotkey" or "taskbar" or "settings" => true,
        // wake-word / wake-command / tray-call / tap など、通話の経路は全部こちら
        _ => false,
    };
}
