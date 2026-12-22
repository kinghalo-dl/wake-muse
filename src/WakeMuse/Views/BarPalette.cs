using System.Windows.Media;
using WakeMuse.Core;

namespace WakeMuse.Views;

/// <summary>
/// 下部バーの色の置き場。目録と既定値は Core の BarColorCatalog
/// （表は docs/bar-colors.md と1対1）で、ここは「今のテーマで効いて
/// いる色」を持つだけ。描く側はここから取るだけで、数字を直接
/// 書かない。
///
/// 使い手が設定で色を変えられる（2026-12-22 作者）。設定は1組だけ
/// （テーマ分けはしない）、変えた瞬間に Apply で差し替えて保存される。
/// 既定は今の色。
/// 発光の上限や背景色への追従は色の設定とは混ざらない。使い手が
/// 変えるのは色だけ。
///
/// 色相の意味は既定の割り当てのまま。菫はオーブ（相手の声を含む
/// オーブ全般）、青緑は通話ボタンの待機・開始中、青は文字、琥珀は
/// 待ち、赤は止める物だけ。灰は押せない状態と両端の
/// 道具。状態の違いは主に Energy（待機の炭色0から満ちた球1）と
/// Glow で作る。段差は全ボタン共通で、押せない0、道具0.06、聞いて
/// いる待機0.22、開いたパネル0.30、待機中の主ボタン0.52、待ち0.62、
/// 動作中0.68〜0.80、声のあるオーブ最大0.82。ホバーと押下の増減も
/// 共通で、AuraMaterial.Draw が持つ。窓の光源はオーブ1つだけで、
/// オーブの Glow は球の発光でなく後光（AuraMaterial.DrawOrbHalo）の
/// 半径と明るさの両方を決める。
/// </summary>
static class BarPalette
{
    static readonly Dictionary<string, Color> Current = new();

    static BarPalette()
    {
        foreach (var e in BarColorCatalog.Entries)
            Current[e.Key] = Theme.C(e.DefaultHex);
    }

    /// <summary>テーマが決まった回と、設定で色が変わった回に差し替える。</summary>
    public static void Apply(IReadOnlyDictionary<string, string> resolved)
    {
        foreach (var e in BarColorCatalog.Entries)
            if (resolved.TryGetValue(e.Key, out var hex)
                && BarColorCatalog.TryNormalizeHex(hex, out var norm))
                Current[e.Key] = Theme.C(norm);
    }

    public static Color ColorOf(string key) => Current[key];

    // 代表色。縁のように、状態の色をそのまま使う場所のため。
    // 2026-12-22 の入れ替えで青緑は通話ボタンの待機・開始中へ、
    // 菫はオーブ全般へ移った
    public static Color Teal => ColorOf("CallIdle");      // 通話・待機
    public static Color Amber => ColorOf("OrbThinking"); // 待ち

    /// 押せない顔。全ボタン共通で、待機中に色がある分、色の無さが
    /// そのまま「今は押せない」になる
    public static AuraFace Blocked => new(
        Theme.Mix(ColorOf("Blocked"), Theme.CBg, 0.45), 0, 0);

    // 音声入力。マイクの絵を持つ唯一のボタンで、青を持つ
    public static AuraFace DictIdle => new(ColorOf("DictIdle"), 0.52, 0.28);
    public static AuraFace DictRecording => new(ColorOf("DictRecording"), 0.80, 0.60);
    public static AuraFace DictWaiting => new(ColorOf("DictWaiting"), 0.62, 0.48);
    public static AuraFace DictSend => new(ColorOf("DictSend"), 0.70, 0.52);
    public static AuraFace DictFailed => new(ColorOf("DictFailed"), 0.10, 0);

    // オーブ。絵を持たず、聞いている状態そのものを球で出す。
    // 明るさは実際の音の水準から取る（演出の呼吸は入れない）。
    // 待機は静的な絵でタイマーが止まったまま
    public static AuraFace OrbIdle => new(ColorOf("OrbIdle"), 0.22, 0.14);
    /// 暗い赤。待機のうっすら菫とは色相で割れるので、斜線は要らない
    public static AuraFace OrbMuted => new(ColorOf("OrbMuted"), 0.18, 0.08);
    public static AuraFace OrbInCall => new(ColorOf("OrbInCall"), 0.52, 0.28);
    public static AuraFace OrbThinking => new(ColorOf("OrbThinking"), 0.80, 0.48);
    public static AuraFace OrbVoiced(bool own, double level) =>
        new(ColorOf(own ? "OrbOwn" : "OrbOther"),
            0.56 + 0.26 * level, 0.34 + 0.46 * level);

    // 通話。待機の強さは音声入力と揃えてある
    public static AuraFace CallIdle => new(ColorOf("CallIdle"), 0.52, 0.28);
    public static AuraFace CallStarting => new(ColorOf("CallStarting"), 0.68, 0.50);
    public static AuraFace CallActive => new(ColorOf("CallActive"), 0.74, 0.54);

    // 両端の道具と、ジョブ中の停止
    public static AuraFace Tool => new(ColorOf("Tool"), 0.06, 0);
    public static AuraFace PanelOpen => new(ColorOf("PanelOpen"), 0.30, 0.18);
    public static AuraFace JobStop => new(ColorOf("JobStop"), 0.56, 0.40);
}
