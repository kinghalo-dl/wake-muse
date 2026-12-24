using Microsoft.Web.WebView2.Core;
using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 右の通話専用のページ。用意、覆い、遷移の合図を持つ。枠（WebView2 の
/// 部品、ズーム、下地の色）は窓が作り、ここへは中身だけが渡る。
/// 電話ボタンを隠す分はここには入れない。右の電話ボタンは押すための
/// ものだ。覆いは遷移先の文書へ掛け直すので、503 の白いページも
/// 待機中のチャットも見えない。
/// </summary>
internal sealed class CallPage(FeatureContext f, bool mirror = false)
{
    CoreWebView2? _core;
    public CoreWebView2? Core => _core;
    public bool Mirror => mirror;

    // 遷移の途中の覆いと失敗の合図。muse.ai への直接遷移は数秒後に
    // 503 の白いページを返す回があり（2026-12-22 実機ログで8秒後）、
    // 覆いが無いとそれがそのまま見える。失敗はタイマーを待たずに拾う
    bool _cover;
    string _navUrl = "";

    /// <summary>頼んだ遷移が失敗で返った。拾った側が ClearNavFailed で下ろす。</summary>
    public bool NavFailed { get; private set; }
    public void ClearNavFailed() => NavFailed = false;

    /// <summary>遷移の世代。新しい遷移が前の待ちを引き取る印。</summary>
    public int NavGeneration { get; private set; }
    public int NextNavGeneration() => ++NavGeneration;

    /// <summary>こちらが頼む遷移の始まり。ここから先の失敗だけを数える。</summary>
    public void BeginNav(string url) { _navUrl = url; NavFailed = false; }
    public void EndNav() => _navUrl = "";

    public async Task<bool> EnsureAsync()
    {
        if (_core is not null) return true;
        try
        {
            if (await f.Window.CreateCallPageAsync(mirror) is not { } core) return false;
            PageSetup.Apply(core);
            ulong browserNav = 0;
            core.NavigationStarting += (_, e) => { if (e.Cancel) browserNav = e.NavigationId; };
            core.DOMContentLoaded += (_, _) =>
            {
                if (_cover) _ = core.ExecuteScriptAsync(PageCover.Js(f.S));
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (e.NavigationId == browserNav) return;   // ブラウザへ渡して止めた分
                if (!e.IsSuccess && _navUrl.Length > 0) NavFailed = true;
                f.Standby.OnCallNavigationCompleted(this, e.IsSuccess, e.WebErrorStatus.ToString(),
                    e.HttpStatusCode);
            };
            _core = core;
            Log.Write(mirror ? "call webview ready (mirror)" : "call webview ready (shared environment)");
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("call webview failed: " + ex.Message);
            return false;
        }
    }

    public async Task CoverAsync()
    {
        _cover = true;
        try { if (_core is { } c) await c.ExecuteScriptAsync(PageCover.Js(f.S)); }
        catch { /* 遷移の最中。DOMContentLoaded 側が掛け直す */ }
    }

    public async Task RemoveCoverAsync()
    {
        _cover = false;
        try { if (_core is { } c) await c.ExecuteScriptAsync(PageCover.RemoveJs); }
        catch { /* 次の遷移で文書ごと消える */ }
    }
}
