using System.Text.RegularExpressions;

/// <summary>
/// 見た目と機能の境目。窓と機能は同じプロジェクトに
/// 居るので、境目を越えてもコンパイルは通る。ソースを読んで、越える参照が
/// 1つでも増えたらここで落とす。
///
///   見た目（Views）   → AppHub の操作と、AppState などの状態の型だけ
///   機能（Features）  → 窓の型も WPF も知らない。頼みごとは IWindowPort
///   部品（Services）  → 窓も機能も知らない
///
/// 読むのは型の名前なので、コメントと文字列は先に落とす。
/// </summary>
internal static class BoundaryChecks
{
    // 見た目が使ってよい機能側の型。増やすときは設計図も直す
    static readonly string[] BoundaryTypes = ["AppHub", "AppState", "VoiceState", "AppPart", "IWindowPort"];
    // 見た目が使ってよい部品。ログの書き出し、フォルダの場所、画面のスレッドの口
    static readonly string[] SharedServices = ["Log", "AppPaths", "IUiThread", "IUiTimer"];
    // OS の機能として使う分。窓の部品ではない
    static readonly string[] OsApis =
    [
        "using Clipboard = System.Windows.Clipboard;", "using System.Windows.Forms;",
        "using System.Windows.Automation;",
    ];

    sealed record Source(string File, string Code);

    internal static void Run(Action<string, bool> check, string root)
    {
        var app = Path.Combine(root, "src", "WakeMuse");
        var views = Load(Path.Combine(app, "Views"));
        var features = Load(Path.Combine(app, "Features"));
        var services = Load(Path.Combine(app, "Services"));
        var program = new[] { Read(Path.Combine(app, "Program.cs")) };
        // 置き場所が変わって1つも読めないまま通る形を避ける
        check("境目: 読む場所が揃っている", views.Length > 5 && features.Length > 5 && services.Length > 5
            && BoundaryTypes.All(TypesIn(features).Contains) && SharedServices.All(TypesIn(services).Contains));

        var inside = TypesIn(features).Except(BoundaryTypes).ToArray();
        var parts = TypesIn(services).Except(SharedServices).ToArray();
        var screen = TypesIn(views);

        void None(string name, IEnumerable<string> found)
        {
            var list = found.Distinct().ToArray();
            check("境目: " + name + (list.Length == 0 ? "" : " → " + string.Join("、", list)), list.Length == 0);
        }

        None("見た目は機能の中の部品を使わない", Uses(views, inside));
        None("見た目は中継・聞き取り・設定の保存などの部品を使わない", Uses(views, parts));
        None("見た目は設定を直接書き換えない", Matches(views, SettingsWrite));
        None("見た目が使う名前空間は Core・Features・Services だけ",
            Matches(views, @"\bWakeMuse\.(?!Core\b|Features\b|Services\b|Views\b)\w+"));
        None("起動とトレイも機能の中の部品を使わない", Uses(program, inside));
        None("機能は窓の型を使わない", Uses(features, screen));
        None("機能は WPF と Forms を使わない", Matches(features, Screen));
        None("部品は窓の型を使わない", Uses(services, screen));
        None("部品は機能の型を使わない", Uses(services, inside.Concat(BoundaryTypes)));
        None("部品は WPF を使わない（クリップボードなど OS の機能は除く）",
            Matches(services.Select(s => s with { Code = OsApis.Aggregate(s.Code, (c, a) => c.Replace(a, "")) }), Screen));
        None("AppHub は中の部品を外へ出さない",
            Matches(features.Where(s => s.File == "AppHub.cs")
                .Select(s => s with { Code = s.Code.Split("internal sealed class FeatureContext")[0] }),
                @"(?m)^    (?:public|internal|protected)[^\n(]*\bFeatureContext\b"));
        check("境目: 状態の型の置き場所は AppState.cs の1か所",
            features.Where(s => TypesIn([s]).Intersect(["AppState", "VoiceState", "AppPart", "IWindowPort"]).Any())
                .Select(s => s.File).SequenceEqual(["AppState.cs"]));

        // 見つける側が壊れていないこと。越えた例をその場で作って渡す
        bool Caught(string code, Func<Source[], IEnumerable<string>> rule) =>
            rule([new Source("例.cs", Strip(code))]).Any();
        check("境目: 機能の中の部品を使うと見つかる",
            Caught("var c = new CallSession(f);", s => Uses(s, inside))
            && Caught("Features.CallSession? c;", s => Uses(s, inside)));
        check("境目: 部品を使うと見つかる", Caught("readonly SettingsStore _store;", s => Uses(s, parts)));
        check("境目: 設定の書き換えは見つかる",
            Caught("S.WakeEnabled = true;", s => Matches(s, SettingsWrite))
            && Caught("_app.Settings.BarColors[key] = hex;", s => Matches(s, SettingsWrite))
            && Caught("S.BarColors.Clear();", s => Matches(s, SettingsWrite)));
        check("境目: 機能から窓を使うと見つかる",
            Caught("void F(MainWindow w) { }", s => Uses(s, screen))
            && Caught("WakeMuse.Views.MainWindow? w;", s => Uses(s, screen))
            && Caught("using System.Windows.Threading;", s => Matches(s, Screen)));
        check("境目: 読むだけ・コメント・文字列・同じ名前の項目は数えない",
            !Caught("if (S.WakeEnabled == true) { } // S.WakeEnabled = true;", s => Matches(s, SettingsWrite))
            && !Caught("_app.Edit(s => s.WakeEnabled = true);", s => Matches(s, SettingsWrite))
            && !Caught("/* CallSession */ var a = \"CallSession\"; case AppPart.Dictation: break;"
                + " if (p is { Composer: true }) { }",
                s => Uses(s, inside)));
    }

    // 書き換えは _app.Edit(s => ...) の中だけ。渡ってくる側は小文字の s
    const string SettingsWrite =
        @"(?<![\w.])(?:S|_app\.Settings)\.\w+(?:\[[^\]\n]*\])?\s*(?:=(?![=>])|\?\?=|\+=|-=|\+\+|--|\.(?:Add|Remove|RemoveAt|Clear|Insert)\()";
    const string Screen = @"\bSystem\.Windows\b|\bApplication\.Current\b|\bDispatcherTimer\b";

    static Source[] Load(string dir) => Directory.Exists(dir)
        ? Directory.GetFiles(dir, "*.cs").Order(StringComparer.Ordinal).Select(Read).ToArray() : [];

    static Source Read(string path) => new(Path.GetFileName(path), Strip(File.ReadAllText(path).Replace("\r\n", "\n")));

    /// <summary>コメントと文字列を落とす。埋め込みの式がある $"" は残す。</summary>
    static string Strip(string code) => Regex.Replace(code,
        "\\$*\"\"\"[\\s\\S]*?\"\"\"|\\$\"(?:\\\\.|[^\"\\\\\\n])*\"|@\"(?:\"\"|[^\"])*\"|\"(?:\\\\.|[^\"\\\\\\n])*\""
        + "|'(?:\\\\.|[^'\\\\\\n])+'|//[^\\n]*|/\\*[\\s\\S]*?\\*/",
        m => m.Value.StartsWith("$\"") && !m.Value.StartsWith("$\"\"\"") ? m.Value
            : new string('\n', m.Value.Count(c => c == '\n')));

    static string[] TypesIn(IEnumerable<Source> sources) => sources.SelectMany(s => Regex.Matches(s.Code,
            @"(?m)^(?:(?:public|internal|static|sealed|abstract|partial|readonly|file) )*"
            + @"(?:class|record struct|record|struct|enum|interface) (\w+)").Select(m => m.Groups[1].Value))
        .Distinct().ToArray();

    /// <summary>
    /// 型として使っている所。State.Dictation や { Composer: true } のような、
    /// 同じ名前の項目は数えない。Features.CallSession のように場所の名前を
    /// 付けた書き方は数える。
    /// </summary>
    static IEnumerable<string> Uses(IEnumerable<Source> sources, IEnumerable<string> types) =>
        Matches(sources, @"(?:(?<![\w.])|(?<=\b(?:Features|Views|Services)\.))(?:"
            + string.Join("|", types) + @")\b(?!\s*:(?!:))");

    static IEnumerable<string> Matches(IEnumerable<Source> sources, string pattern) =>
        sources.SelectMany(s => Regex.Matches(s.Code, pattern).Select(m =>
            $"{s.File}:{s.Code.AsSpan(0, m.Index).Count('\n') + 1} {m.Value.Trim()}"));
}
