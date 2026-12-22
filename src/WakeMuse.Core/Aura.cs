namespace WakeMuse.Core;

/// <summary>
/// 声の見た目（オーブ）のうち、UIから切り離せる判定だけを置く。
///
/// 状態は全部、実際に取れている信号から決める。取れない状態を
/// それらしく見せる演出はしない（2026-12-20 方針）。具体的には:
///
/// - 聞き取り: 合言葉リスナーの音声判定（部屋のノイズの3倍という
///   既存の VAD しきい値）を超えた声がある、合言葉のあとの待ち・録音、
///   通話中に自分のマイクの水準が声の範囲にある、のどれか。
/// - 発話中: 通話の相手トラックの AnalyserNode の RMS。相手の声が
///   実際に鳴っている間だけ出る。しきい値 0.008 は、挨拶と返事の
///   記録に前から使っている 0.01（CallVoice の remote-voice）と
///   ほぼ同じ線で、表示のちらつきは保持時間で吸収する。
/// - 考え中: 公式側のターン確定そのものは取れない。取れるのは
///   「自分の発話が終わって、返事がまだ始まっていない」区間だけ
///   なので、考え中はその区間に限って出す。短い物音では入らず
///   （発話 350ms 以上）、無音 650ms で入り、返事が来ないまま
///   25秒過ぎたら通話中の静けさへ戻す。命令の処理中（文字起こし・
///   送信・通話の開始待ち）も、実際に待っている区間なので同じ顔にする。
/// - ミュート: マイク取得自体を止めている間。通話中は使わない
///   （公式カード側のマイクは生きているので、赤い斜線は嘘になる）。
/// - 待機と通話中の静けさ: どちらも静止が基本で、色だけ割る。
/// </summary>
public enum VoiceVisualState
{
    Idle,       // 待機。合言葉を聞いていても声が無ければここ（タイマーは止まる）
    Listening,  // 聞き取り。自分の声の水準で動く
    Thinking,   // 考え中。発話の終わりから返事の始まりまで／命令の処理中
    Speaking,   // 発話中。相手の声の水準で動く
    Muted,      // ミュート。マイク取得自体が止まっている
    InCall,     // 通話中で静か。どちらも喋っていない
}

/// <summary>音の水準（RMS）を 0〜1 の表示量へ直す。</summary>
public static class AuraLevels
{
    /// <summary>
    /// 自分のマイク用。デバイスごとに素の水準が 38dB も違うので、
    /// 絶対値ではなく「声とみなすしきい値の何倍か」で測る。
    /// しきい値ちょうどで 0、5倍で約半分、30倍でほぼいっぱい。
    /// 部屋のノイズ（しきい値の 1/3 前後）は 0 に張り付く。
    /// </summary>
    public static double FromRatio(double rms, double threshold)
    {
        if (!double.IsFinite(rms) || !double.IsFinite(threshold) || rms <= 0 || threshold <= 0)
            return 0;
        var ratio = rms / threshold;
        if (ratio <= 1) return 0;
        return Math.Clamp(Math.Log10(ratio) / 1.5, 0, 1);
    }

    /// <summary>
    /// 相手の声用。WebRTC の相手トラックはデバイス差が無いので絶対値でよい。
    /// 声のしきい値 0.008 で約 1/4、元気な返事 0.12 でいっぱい。
    /// </summary>
    public static double FromRemoteRms(double rms)
    {
        if (!double.IsFinite(rms) || rms <= 0) return 0;
        return Math.Clamp(Math.Sqrt(rms / 0.12), 0, 1);
    }
}

/// <summary>
/// 表示量の平滑化。立ち上がりは速く（声の頭に遅れない）、落ちるのは
/// ゆっくりにして、50ms ごとのチャンクで波形が震えないようにする。
/// </summary>
public sealed class LevelSmoother
{
    public double Value { get; private set; }

    public double Next(double target, double dtMs)
    {
        target = double.IsFinite(target) ? Math.Clamp(target, 0, 1) : 0;
        var tau = target > Value ? 30.0 : 180.0;
        var k = 1 - Math.Exp(-Math.Max(0, dtMs) / tau);
        Value += (target - Value) * k;
        if (Value < 0.001 && target == 0) Value = 0;
        return Value;
    }

    public void Reset() => Value = 0;
}

/// <summary>
/// 通話中のターン分け。相手と自分の RMS を定期的に渡すと、今の顔を返す。
///
/// 自分のマイクは圧縮後・ゲイン前の水準で、部屋のノイズが環境で変わる。
/// 合言葉側の VAD と同じ考え方でフロアを学習し（下がるのは速く、上がる
/// のは少しずつ）、フロアの3倍と絶対値の下限の大きい方を声の線にする。
/// エコーキャンセル後の音なので、相手の声がスピーカーから回り込んで
/// 自分の声と読まれることは基本的に無いが、念のため相手が喋っている
/// 間はフロアを学習しない（回り込みでフロアが持ち上がらないように）。
/// </summary>
public sealed class CallTurnTracker
{
    public const double RemoteThreshold = 0.008;
    public const long ThinkingAfterSilenceMs = 650;
    public const long ThinkingExpiresMs = 25_000;
    public const long MinSpeechMs = 350;

    double _floor = 0.0012;
    long _lastAt = -1;
    long _remoteHeldUntil = long.MinValue / 4;
    long _micHeldUntil = long.MinValue / 4;
    long _lastMicAt = long.MinValue / 4;
    long _micSpeechMs;

    public double MicThreshold => Math.Max(_floor * 3, 0.0035);
    public VoiceVisualState State { get; private set; } = VoiceVisualState.InCall;

    public void Reset()
    {
        _floor = 0.0012;
        _lastAt = -1;
        _remoteHeldUntil = _micHeldUntil = _lastMicAt = long.MinValue / 4;
        _micSpeechMs = 0;
        State = VoiceVisualState.InCall;
    }

    public VoiceVisualState Observe(long nowMs, double micRms, double remoteRms)
    {
        var dt = _lastAt < 0 ? 0 : Math.Clamp(nowMs - _lastAt, 0, 250);
        _lastAt = nowMs;
        micRms = double.IsFinite(micRms) ? Math.Max(0, micRms) : 0;
        remoteRms = double.IsFinite(remoteRms) ? Math.Max(0, remoteRms) : 0;

        var remoteLoud = remoteRms >= RemoteThreshold;
        if (remoteLoud)
        {
            // 声の途切れ（促音・息継ぎ）で顔が往復しないよう少し保持する
            _remoteHeldUntil = nowMs + 280;
            _micSpeechMs = 0;   // 返事が来た。待ちの区間は終わり
        }

        var micLoud = micRms >= MicThreshold;
        if (micLoud && !remoteLoud)
        {
            // 長い無音のあとの声は新しい発話。前の発話の長さを引きずらない
            if (nowMs - _lastMicAt > 1200) _micSpeechMs = 0;
            _micSpeechMs += Math.Max(dt, 1);
            _lastMicAt = nowMs;
            _micHeldUntil = nowMs + 200;
        }
        else if (!micLoud && !remoteLoud && micRms > 0)
        {
            _floor = micRms < _floor
                ? _floor * 0.7 + micRms * 0.3
                : _floor * 0.98 + micRms * 0.02;
            _floor = Math.Clamp(_floor, 0.0002, 0.01);
        }

        var silence = nowMs - _lastMicAt;
        var awaitingReply = _micSpeechMs >= MinSpeechMs;
        State =
            nowMs < _remoteHeldUntil ? VoiceVisualState.Speaking
            : nowMs < _micHeldUntil ? VoiceVisualState.Listening
            // 言い終わりの直後（無音 650ms まで）はまだ聞き取りの顔のまま。
            // ここで一度静けさへ落とすと、考え中へ入る前に顔が1回瞬く
            : awaitingReply && silence < ThinkingAfterSilenceMs ? VoiceVisualState.Listening
            : awaitingReply && silence <= ThinkingExpiresMs ? VoiceVisualState.Thinking
            : VoiceVisualState.InCall;
        return State;
    }
}

/// <summary>
/// 窓を右へ広げるときの置き方。左端は原則そのままで、画面端で
/// 入らなければ窓ごと左へ寄せ、それでも入らなければ作業領域の幅で
/// 頭打ちにする。窓自体を動かすのは、狭い窓でチャットボタンを
/// 押された回（640 まで広げる）だけだ。通話の開始と終了では
/// 動かさない（配分の本体は CallLayout）。
/// </summary>
public static class ExpansionGeometry
{
    public readonly record struct Rect(double Left, double Top, double Width, double Height);

    /// <param name="work">窓が載っているモニターの作業領域。</param>
    /// <param name="addedWidth">右へ足す幅。既定は今の幅と同じ。</param>
    public static Rect Expand(Rect current, Rect work, double? addedWidth = null)
    {
        var wanted = current.Width + Math.Max(0, addedWidth ?? current.Width);
        var width = Math.Min(wanted, Math.Max(current.Width, work.Width));
        var left = current.Left;
        if (left + width > work.Left + work.Width)
            left = work.Left + work.Width - width;   // 画面端。窓ごと左へ寄せる
        if (left < work.Left) left = work.Left;
        return new Rect(left, current.Top, width, current.Height);
    }

    /// <summary>
    /// 目標の幅まで広げる。すでに足りていれば何もせず、作業領域が
    /// 目標より狭ければ入る範囲で止まる。元の幅より狭くはしない。
    /// </summary>
    public static Rect WidenTo(Rect current, Rect work, double targetWidth) =>
        targetWidth <= current.Width
            ? current
            : Expand(current, work, targetWidth - current.Width);
}

/// <summary>
/// 下部バーの動きの共通部品。オーブも丸ボタンも同じ速さと緩急で
/// 動かすためのもので、ボタンごとに数字を持つとまたずれる。
/// 状態の遷移は 260ms の ease-out、ホバーと押下は指数の追従
/// （途中で向きが変わっても跳ねない）、受話器の置く／取る回転だけ
/// 少し行き過ぎて戻る。常駐アプリなので、どの動きも終われば
/// タイマーが止まる前提で、ここは時刻から値を出すだけにする。
/// </summary>
public static class AuraMotion
{
    /// <summary>色と質感の状態遷移。長すぎると押した手応えが遅れる。</summary>
    public const double TransitionMs = 260;
    /// <summary>受話器が135度回る時間。色より少しだけ長く取る。</summary>
    public const double PhoneMs = 380;
    /// <summary>録音中・開始中の呼吸の周期。</summary>
    public const double PulseMs = 1400;
    /// <summary>面の割り振りが変わる動き（通話の開始と終了、パネル、
    /// 線の出入りで中央が移る分）。色より少し長く、跳びが見えない
    /// ところまで。画面が変わる場所は全部ここの数字を使う
    /// （2026-12-22 作者「描写や追従の滑らかさはできる限り詰めて」）。</summary>
    public const double LayoutMs = 300;

    /// <summary>出だしも終わりも緩やか。幅の動きは ease-out だと
    /// 最初の1フレームが一番大きく跳んで、ガックンと見える。</summary>
    public static double EaseInOutCubic(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
    }

    public static double EaseOutCubic(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return 1 - Math.Pow(1 - t, 3);
    }

    /// <summary>少し行き過ぎて戻る。受話器を置く動きだけに使う。</summary>
    public static double EaseOutBack(double t)
    {
        t = Math.Clamp(t, 0, 1);
        const double s = 1.2;
        var u = t - 1;
        return 1 + (s + 1) * u * u * u + s * u * u;
    }

    /// <summary>
    /// ホバーと押下の追従。残りが十分小さくなったら目標に張り付くので、
    /// 呼び側は「もう動いていない」と判定してタイマーを止められる。
    /// </summary>
    public static double Approach(double current, double target, double dtMs, double tauMs)
    {
        if (!double.IsFinite(current)) return target;
        if (dtMs <= 0 || tauMs <= 0) return current;
        var next = current + (target - current) * (1 - Math.Exp(-dtMs / tauMs));
        return Math.Abs(target - next) < 0.002 ? target : next;
    }

    /// <summary>呼吸。0〜1 をゆっくり往復する。実際に何かが起きている間だけ。</summary>
    public static double Pulse(double elapsedMs) =>
        0.5 - 0.5 * Math.Cos(elapsedMs / PulseMs * Math.PI * 2);

    /// <summary>通話開始中の受話器の揺れ（度）。呼び出し中の顔で、置く形にはしない。</summary>
    public static double RingDegrees(double elapsedMs) =>
        Math.Sin(elapsedMs / 620.0 * Math.PI * 2) * 9;
}
