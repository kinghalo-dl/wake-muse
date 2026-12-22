using WakeMuse.Core;

namespace WakeMuse.Features;

/// <summary>左右のページに掛ける、遷移中の覆い。</summary>
internal static class PageCover
{
    // 遷移中の覆い。チャットのDOMには触らず、上に不透明な面を1枚置く
    // だけなので、入力欄も電話ボタンも下でそのまま探せる。重なりは
    // 通話の背景（2147482000）とカード（2147483000）の両方より上だ。
    // 前は背景より下にあったので、カードが出た最初の apply で公式
    // カードが覆いの上にそのまま現れて、アバターの形が整うまで
    // 見えていた（2026-12-22 作者指摘の一瞬の公式画面）。今は形が
    // 確かめられるまで覆いが勝ち、外すのはアプリ側の判定だけだ
    // （CallReveal）。文字は置かない。状態の1行はタイトル帯に出ている
    //
    // 覆いの絵はページの背景色のベタ塗りだけにする。昔は Aura の
    // 背景（菫と青緑の滲み）を描いていたが、最小化から戻した瞬間に
    // 左の覆いがそのまま見えて、背景だけが残った窓に見えた
    // （2026-12-22 作者指摘）。色はタイトルとバーと同じくページの
    // 実物から読んだ値で、前回の値は設定に残してあるので、まだ
    // 読めていない起動直後と復帰直後でもページと同じ色で塗れる
    public static string Js(AppSettings s) => CoverJsTemplate.Replace("__COLOR__",
        BarColorCatalog.TryNormalizeHex(s.PageColorHex, out var hex) ? hex : DefaultColor);

    /// <summary>ページの色をまだ一度も読めていない回の色（窓の素の炭色と同じ）。</summary>
    const string DefaultColor = "#0B0D12";

    public const string RemoveJs = "document.getElementById('wake-cover')?.remove(); 'ok'";

    const string CoverJsTemplate = """
        (() => {
          if (document.getElementById('wake-cover')) return 'already';
          const b = document.createElement('div');
          b.id = 'wake-cover';
          b.style.cssText = 'position:fixed;inset:0;z-index:2147483500;pointer-events:none;'
            + 'background:__COLOR__;';
          (document.body || document.documentElement).appendChild(b);
          return 'covered';
        })()
        """;
}
