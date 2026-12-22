using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace WakeMuse.Services;

/// <summary>
/// 大きいJSの本体を文書へ1回だけ入れて、以後は引数だけで呼ぶ受け口。
///
/// 今は通話のスクリプト（約60KB）と定義（約3KB）を、呼ぶたびに
/// ExecuteScriptAsync へ全文渡している。通話の監視は開始中150ms、
/// 通話中700msごとに apply を呼ぶので、そのたびに全文の受け渡しと
/// V8 の解析が入る。仕事そのものはDOMの探索で、解析は純粋な無駄だ。
///
/// 本体は AddScriptToExecuteOnDocumentCreatedAsync で文書の生成時に
/// 関数として置く。置くのは関数の定義だけで、DOMには触らない。
/// だから503の白いページや、まだ何も描けていない文書でも害が無く、
/// 遷移のたびに新しい文書へ自動で入る。SPAの画面遷移では文書が
/// 変わらないので、そのまま残る。
///
/// 受け皿を必ず持つ。先入れが間に合わなかった文書（登録の前に
/// 開いていた分）、WebView2が先入れを落とした回、ページ側が
/// window を作り直した回では関数が居ない。その回はその場で本体を
/// 入れ直してから、同じ引数でもう1回だけ呼ぶ。呼ぶ側から見れば
/// 今までと同じ1回の呼び出しで、速い経路が転んでも通話は止まらない。
///
/// 定義（D）も同じ考えで、前回と同じ中身なら送らない。関数が
/// 最後の定義を覚えていて、null の回はそれを使う。定義は起動後に
/// 外から取り直されて差し替わることがあるので、送るかどうかは
/// 中身の一致で決める。文書が変わると覚えた定義も消えるため、
/// 関数が居なかった回は定義も一緒に送り直す。
///
/// まだ繋いでいない。繋ぐには通話と音声入力の送る側
/// （CallScript.Build と CallSession の ScriptAsync、
/// Composer の ActAsync）を触る必要があり、そちらは
/// Web側の担当が編集中のため、部品だけ先に用意してある。
/// 繋ぎ方は、通話と音声入力の送る側をこの受け口へ寄せるだけにする。
/// </summary>
internal sealed class ScriptHost
{
    readonly CoreWebView2 _core;
    readonly string _name;
    readonly string _body;
    string? _sentDefinitions;
    bool _registered;

    /// <param name="name">window に置く名前の後ろ半分。英数字だけ。</param>
    /// <param name="body">
    /// ACTION と P と D を読んで return する関数本体。今の
    /// CallScript.Js がそのまま入る形にしてある。
    /// </param>
    internal ScriptHost(CoreWebView2 core, string name, string body)
    {
        _core = core;
        _name = name;
        _body = body;
    }

    string Slot => "__wake_" + _name;

    /// <summary>
    /// 本体を関数として置くスクリプト。列挙に出ない形で置くのは、
    /// ページ側の走査や記録にこちらの関数を混ぜないためだ。
    /// 定義の控えは関数の外（閉包）に持つ。
    /// </summary>
    string InstallScript => $$"""
        (() => {
          let lastD = null;
          const fn = (ACTION, P, D) => {
            if (D) lastD = D;
            D = lastD || {};
        {{_body}}
          };
          try { Object.defineProperty(window, {{JsonSerializer.Serialize(Slot)}},
                  { value: fn, configurable: true }); }
          catch (_) { window[{{JsonSerializer.Serialize(Slot)}}] = fn; }
        })()
        """;

    /// <summary>
    /// 以後の文書へ自動で入るようにし、今の文書へもその場で入れる。
    /// WebView2 が用意できた直後、最初の遷移の前に呼ぶのが一番効く。
    /// </summary>
    internal async Task RegisterAsync()
    {
        if (_registered) return;
        _registered = true;
        // 文書が変わると関数が覚えた定義も消えるのに、先入れが効いた回は
        // 関数自体は居る。ここで送り済みの印を落とさないと、遷移の後の
        // 最初の呼び出しが空の定義で走る。SPAの画面遷移では文書が
        // 変わらないので、この合図も来ない
        _core.NavigationStarting += (_, _) => _sentDefinitions = null;
        try { await _core.AddScriptToExecuteOnDocumentCreatedAsync(InstallScript); }
        catch (Exception ex) { Log.Write($"script host {_name} register: " + ex.Message); }
        await InstallNowAsync();
    }

    async Task InstallNowAsync()
    {
        _sentDefinitions = null;   // 文書が変われば覚えた定義も消えている
        try { await _core.ExecuteScriptAsync(InstallScript); }
        catch (Exception ex) { Log.Write($"script host {_name} install: " + ex.Message); }
    }

    /// <summary>
    /// 引数だけで呼ぶ。関数が居なければ入れ直して1回だけ繰り返す。
    /// 戻り値は ExecuteScriptAsync の生の形（JSON文字列）で、今の
    /// 呼ぶ側のほどき方がそのまま使える。居ない回と、関数が null を
    /// 返した回を見分けるため、呼び出しは印付きの箱で包む。
    /// </summary>
    internal async Task<string> CallAsync(string action, string parametersJson,
        string definitionsJson)
    {
        var raw = await CallOnceAsync(action, parametersJson,
            definitionsJson == _sentDefinitions ? null : definitionsJson);
        if (raw is not null)
        {
            _sentDefinitions = definitionsJson;
            return raw;
        }
        await InstallNowAsync();
        raw = await CallOnceAsync(action, parametersJson, definitionsJson);
        if (raw is not null) _sentDefinitions = definitionsJson;
        return raw ?? "null";
    }

    async Task<string?> CallOnceAsync(string action, string parametersJson,
        string? definitionsJson)
    {
        var script = $"(() => {{ const f = window[{JsonSerializer.Serialize(Slot)}];"
                     + " return typeof f === 'function'"
                     + $" ? JSON.stringify({{v: f({JsonSerializer.Serialize(action)}, "
                     + $"{parametersJson}, {definitionsJson ?? "null"})}}) : null; }})()";
        var raw = await _core.ExecuteScriptAsync(script);
        // 関数が居ない回は null。居た回は {"v": ...} を文字列にしたもの
        if (string.IsNullOrEmpty(raw) || raw == "null") return null;
        var inner = JsonSerializer.Deserialize<string>(raw);
        if (inner is null) return null;
        using var doc = JsonDocument.Parse(inner);
        return doc.RootElement.TryGetProperty("v", out var v) ? v.GetRawText() : null;
    }
}
