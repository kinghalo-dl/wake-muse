using System.Text.Json;
using WakeMuse.Core;

var failed = 0; var total = 0;
void Check(string name, bool ok)
{ total++; if (!ok) { failed++; Console.WriteLine("FAIL " + name); } }
// 門に残るのは知らない kind と管理者モード外の elevate だけ。制限はプロンプト側。
foreach (var kind in PermissionGate.KnownKinds)
    Check($"kind {kind} は通る", PermissionGate.Check(kind, false, false) is null);
Check("verb も門を通る", PermissionGate.Check("verb", false, false) is null);
Check("大文字と前後の空白", PermissionGate.Check(" Shell ", false, false) is null);
Check("知らない kind はシェルとして走らせない", PermissionGate.Check("rm-rf", false, false) is not null);
Check("空の kind", PermissionGate.Check("", false, false) is not null);
Check("非常用は本道に置かない", PermissionGate.Check("emergency", false, true) is not null);
Check("elevate は管理者モード中だけ", PermissionGate.Check("shell", true, false) is not null);
Check("管理者モード中の elevate", PermissionGate.Check("shell", true, true) is null);

// 権限は2/3だけ。旧レベル0〜4からの移行で、弱い権限だった人を勝手に全開にしない。
AppSettings Migrated(int old) { var s = new AppSettings { PermissionLevelValue = old }; s.Normalize(); return s; }
Check("旧0はPC操作オフ", !Migrated(0).PcOn && Migrated(0).Level == PermissionLevel.Full);
Check("旧1（見るだけ）もPC操作オフ", !Migrated(1).PcOn && Migrated(1).Level == PermissionLevel.Full);
Check("旧2はレベル2でオン", Migrated(2).PcOn && Migrated(2).Level == PermissionLevel.Full);
Check("旧3はレベル2", Migrated(3).PcOn && Migrated(3).Level == PermissionLevel.Full);
Check("旧4はレベル3", Migrated(4).PcOn && Migrated(4).Level == PermissionLevel.Admin);
var keep = new AppSettings { PermissionLevelValue = 3, PcControlEnabled = false }; keep.Normalize();
Check("移行済みは触らない", !keep.PcOn && keep.Level == PermissionLevel.Admin);
var bad = new AppSettings { PermissionLevelValue = 9, PcControlEnabled = true }; bad.Normalize();
Check("範囲外のレベルは2に落ちる", bad.Level == PermissionLevel.Full);
Check("権限の値は2と3だけ", (int)PermissionLevel.Full == 2 && (int)PermissionLevel.Admin == 3);

// 通話と合言葉の既定値。実機で詰めた数値なので、勝手に動いたら気づけるようにする。
var d = new AppSettings();
Check("猶予は1.5秒", d.VoiceCommandContinuationWaitMs == 1500);
Check("続きは既定で通話", d.VoiceCommandUseCall);
Check("返事の音量は180%", d.CallReplyVolumePercent == 180);
Check("マイクの持ち上げは250%", d.CallMicGainPercent == 250);
Check("天気の地点は未設定が既定", d.WeatherPlace == "" && d.WeatherLatitude is null);

var id = "123e4567-e89b-12d3-a456-426614174000";
Check("chat id", ChatUrl.ExtractChatId($"https://muse.ai/thread/{id}") == id);
Check("chat id other host", ChatUrl.ExtractChatId($"https://example.com/thread/{id}") is null);
Check("chat id http", ChatUrl.ExtractChatId($"http://muse.ai/thread/{id}") is null);
Check("chat id none", ChatUrl.ExtractChatId("https://muse.ai/") is null);

// 外部リンクは既定のブラウザへ。ログインの途中は中に残す
bool Out(string url, string from = "https://muse.ai/thread/x", bool win = false, bool redirected = false) =>
    ChatUrl.OpensInBrowser(url, from, win, redirected);
Check("link external new window", Out("https://github.com/a/b", win: true));
Check("link external same window", Out("https://github.com/a/b") && Out("http://example.com/"));
Check("link shim", Out("https://l.meta.ai/?u=https%3A%2F%2Fgithub.com%2F", win: true));
Check("link lookalike host", Out("https://muse.ai.example.com/") && Out("https://notmuse.ai/"));
Check("link muse stays", !Out("https://muse.ai/thread/y", win: true) && !Out("https://auth.muse.ai/login"));
Check("link login stays", !Out("https://auth.meta.com/oidc/?x=1") && !Out("https://www.facebook.com/aymh/")
    && !Out("https://www.instagram.com/aymh/", win: true) && !Out("https://accounts.google.com/o/oauth2/v2/auth", win: true));
Check("link social post goes out", Out("https://www.instagram.com/p/abc/") && Out("https://www.facebook.com/loginhelp-page"));
Check("link redirect stays", !Out("https://example.com/", redirected: true));
Check("link from login page stays", !Out("https://example.com/", from: "https://auth.meta.com/oidc/")
    && !Out("https://example.com/", from: "https://auth.muse.ai/"));
Check("link other schemes", !Out("about:blank", win: true) && !Out("blob:https://muse.ai/1", win: true)
    && !Out("file:///C:/Windows/System32/calc.exe", win: true) && !Out("ms-settings:", win: true));
// 通話用チャットの名前。候補は画面側が確からしい順に渡し、ここで採否を決める。
Check("名前は確からしい候補が先",
    CallChatText.PickTitle(new[] { "wake-muse 通話・操作テスト", "別の題名 | Muse" }) == "wake-muse 通話・操作テスト");
Check("空の候補は飛ばす", CallChatText.PickTitle(new string?[] { "", null, "  ", "通話" }) == "通話");
Check("製品名だけは名前にならない", CallChatText.PickTitle(new[] { "Muse", "muse.ai" }) == "");
Check("ページ題名の製品名を落とす", CallChatText.CleanTitle("通話 | Muse") == "通話");
Check("ダッシュ区切りも落とす", CallChatText.CleanTitle("通話 - Muse") == "通話");
Check("名前の中のMuseは残す", CallChatText.CleanTitle("Museのテスト") == "Museのテスト");
Check("改行と連続空白を1行に", CallChatText.CleanTitle(" 通話\n  テスト ") == "通話 テスト");
Check("URLは名前にならない", CallChatText.CleanTitle($"https://muse.ai/thread/{id}") == "");
Check("長すぎる塊は名前にならない", CallChatText.CleanTitle(new string('あ', 201)) == "");
Check("候補が全部駄目なら空", CallChatText.PickTitle(new[] { "", "Muse" }) == "");
Check("表示は名前と短縮ID",
    CallChatText.Describe(id, "wake-muse 通話・操作テスト") == "通話用チャット: wake-muse 通話・操作テスト（123e4567）");
Check("名前が無い旧設定は短縮IDと直し方",
    CallChatText.Describe(id, "") == "通話用チャット: 123e4567…（設定し直すと名前が出ます）");
Check("製品名だけ保存されていても名前扱いしない",
    CallChatText.Describe(id, "Muse") == "通話用チャット: 123e4567…（設定し直すと名前が出ます）");
Check("未設定", CallChatText.Describe("", "通話") == "通話用チャット: 未設定");
Check("短いIDはそのまま", CallChatText.ShortId("abc") == "abc");

// 引数が無ければ、実行ファイルと作業フォルダの両方から上へ探す。
// 相対パスだけだと、リポジトリの根以外から dotnet run した回に落ちる
string FindDefinitions()
{
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
        {
            var c = Path.Combine(d.FullName, "definitions", "ui-definitions.json");
            if (File.Exists(c)) return c;
        }
    return "definitions/ui-definitions.json";
}
var defsPath = args.Length > 0 ? args[0] : FindDefinitions();
var defs = File.ReadAllText(defsPath);
Check("bundled definitions valid", DefinitionsValidator.TryValidate(defs, out var v, out _) && v.Length > 0);
Check("definitions host change rejected",
    !DefinitionsValidator.TryValidate(defs.Replace("muse.ai/thread", "evil.example/thread"), out _, out _));
Check("definitions bad schema",
    !DefinitionsValidator.TryValidate(defs.Replace("\"schema\": 1", "\"schema\": 2"), out _, out _));
Check("definitions bad regex",
    !DefinitionsValidator.TryValidate(defs.Replace("(call|phone", "([call"), out _, out _));
Check("definitions not json", !DefinitionsValidator.TryValidate("nope", out _, out _));

// 既定の設定がそのまま保存できること。NaN が混ざると例外で保存全体が落ちる。
var fresh = new AppSettings();
string? freshJson = null;
try { fresh.Normalize(); freshJson = JsonSerializer.Serialize(fresh); } catch { }
Check("default settings serialize", freshJson is not null);
Check("default window position is null", fresh.WindowLeft is null && fresh.WindowTop is null);
var poisoned = new AppSettings { WindowLeft = double.NaN, WindowTop = double.PositiveInfinity,
    WindowWidth = double.NaN, WakeConfidence = double.NaN, CallChatId = id };
poisoned.Normalize();
var roundTrip = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(poisoned));
Check("normalize rescues call chat", roundTrip?.CallChatId == id && roundTrip.WindowLeft is null);

// 中継の寿命管理。ローカルの中継だけを面倒見て、外のサーバーには触らない。
Check("relay local port", RelayLogic.LocalPort("http://127.0.0.1:8091") == 8091);
Check("relay localhost port", RelayLogic.LocalPort("http://localhost:8090/") == 8090);
Check("relay remote not managed", RelayLogic.LocalPort("https://pc.tail1234.ts.net") is null);
Check("relay lan not managed", RelayLogic.LocalPort("http://192.168.1.5:8090") is null);
Check("relay empty url", RelayLogic.LocalPort("") is null);
Check("relay garbage url", RelayLogic.LocalPort("127.0.0.1:8091") is null);
Check("relay defaults on", new AppSettings().ManageRelayWithApp && new AppSettings().ManageFunnelWithApp);
Check("funnel ports", RelayLogic.IsValidFunnelPort(443) && RelayLogic.IsValidFunnelPort(8443)
    && RelayLogic.IsValidFunnelPort(10000) && !RelayLogic.IsValidFunnelPort(8091));
Check("restart delay grows", RelayLogic.RestartDelay(1) < RelayLogic.RestartDelay(3));
Check("restart delay capped", RelayLogic.RestartDelay(99) == TimeSpan.FromSeconds(60));
var funnelStatus = "https://test.tail1234.ts.net (Funnel on)\n|-- /api proxy http://127.0.0.1:8091/api\n";
Check("funnel route found", RelayLogic.FunnelStatusHasOurRoute(funnelStatus, 8091));
Check("funnel other port not ours", !RelayLogic.FunnelStatusHasOurRoute(funnelStatus, 8090));
Check("funnel no config", !RelayLogic.FunnelStatusHasOurRoute("No serve config", 8091));
Check("funnel root only not ours",
    !RelayLogic.FunnelStatusHasOurRoute("https://x.ts.net\n|-- / proxy http://127.0.0.1:8091\n", 8091));
Check("funnel url", RelayLogic.ExtractFunnelUrl(funnelStatus) == "https://test.tail1234.ts.net");
Check("funnel url none", RelayLogic.ExtractFunnelUrl("No serve config") is null);

// ホームの自動読み直し。一過性の失敗だけを、間隔を広げて3回まで。
var reload = new WebReloadPolicy();
Check("timed out は読み直す", reload.OnFailure(0, false) == TimeSpan.FromSeconds(2));
Check("間隔が広がる", reload.OnFailure(0, false) == TimeSpan.FromSeconds(5)
    && reload.OnFailure(503, false) == TimeSpan.FromSeconds(10));
Check("3回で止まる", reload.OnFailure(0, false) is null && reload.Attempts == 3);
reload.Reset();
Check("数え直せる", reload.Attempts == 0 && reload.OnFailure(429, false) == TimeSpan.FromSeconds(2));
var busy = new WebReloadPolicy();
Check("通話中は仕掛けない", busy.OnFailure(0, true) is null);
Check("通話中は回数も消費しない", busy.Attempts == 0
    && busy.OnFailure(0, false) == TimeSpan.FromSeconds(2));
foreach (var http in new[] { 400, 401, 403, 404, 200, 301 })
    Check($"http {http} は叩き続けない", new WebReloadPolicy().OnFailure(http, false) is null);
foreach (var http in new[] { 0, 408, 429, 500, 502, 503 })
    Check($"http {http} は一過性", new WebReloadPolicy().OnFailure(http, false) is not null);
Check("ログのURLはクエリの値を伏せる",
    WebReloadPolicy.RedactUrl("https://muse.ai/thread/abc?token=secret&x=1#frag")
    == "https://muse.ai/thread/abc?token=*&x=*");
Check("UUIDは素通し",
    WebReloadPolicy.RedactUrl($"https://muse.ai/?thread={id}") == $"https://muse.ai/?thread={id}");
Check("空のURL", WebReloadPolicy.RedactUrl("") == "(none)" && WebReloadPolicy.RedactUrl(null) == "(none)");


// ── Aura の声の見た目 ── 状態は実信号からだけ。ここは判定の線を固める
Check("ノイズは表示量0", AuraLevels.FromRatio(0.0002, 0.0006) == 0);
Check("しきい値ちょうどは0", AuraLevels.FromRatio(0.0006, 0.0006) == 0);
Check("5倍で約半分", Math.Abs(AuraLevels.FromRatio(0.003, 0.0006) - 0.47) < 0.03);
Check("大きい声は1で頭打ち", AuraLevels.FromRatio(0.5, 0.0006) == 1);
Check("変な値は0", AuraLevels.FromRatio(double.NaN, 0.001) == 0
    && AuraLevels.FromRatio(0.01, 0) == 0 && AuraLevels.FromRemoteRms(-1) == 0);
Check("相手の静けさは小さい", AuraLevels.FromRemoteRms(0.001) < 0.1);
Check("相手の返事で育つ", AuraLevels.FromRemoteRms(0.03) > 0.45
    && AuraLevels.FromRemoteRms(0.12) == 1);

var smoother = new LevelSmoother();
Check("立ち上がりは速い", smoother.Next(1, 40) > 0.7);
var peak = smoother.Value;
Check("落ちるのはゆっくり", smoother.Next(0, 40) > peak * 0.7);
for (var i = 0; i < 60; i++) smoother.Next(0, 40);
Check("静かなら0へ戻る", smoother.Value == 0);

// 通話のターン分け。相手の声・自分の声・その間の待ちだけを見る
var turn = new CallTurnTracker();
Check("通話の最初は静か", turn.Observe(0, 0.0005, 0) == VoiceVisualState.InCall);
Check("相手が喋れば発話中", turn.Observe(120, 0.0005, 0.05) == VoiceVisualState.Speaking);
Check("息継ぎでは顔が往復しない", turn.Observe(240, 0.0005, 0) == VoiceVisualState.Speaking);
Check("保持を過ぎれば静か", turn.Observe(600, 0.0005, 0) == VoiceVisualState.InCall);
// 自分が1秒喋る
for (var t = 720; t <= 1800; t += 120) turn.Observe(t, 0.03, 0);
Check("自分の声は聞き取り", turn.State == VoiceVisualState.Listening);
Check("言い終わり直後はまだ聞き取り", turn.Observe(2100, 0.0005, 0) == VoiceVisualState.Listening);
Check("無音650msで考え中", turn.Observe(2600, 0.0005, 0) == VoiceVisualState.Thinking);
Check("考え中は返事まで続く", turn.Observe(6000, 0.0005, 0) == VoiceVisualState.Thinking);
Check("返事が来れば発話中", turn.Observe(6120, 0.0005, 0.04) == VoiceVisualState.Speaking);
Check("返事のあとは考え中へ戻らない", turn.Observe(8000, 0.0005, 0) == VoiceVisualState.InCall);
// 短い物音では考え中に入らない
turn.Observe(8200, 0.03, 0);
Check("物音1回では考え中にならない", turn.Observe(9500, 0.0005, 0) == VoiceVisualState.InCall);
// 喋ったのに返事が来ないまま25秒過ぎたら、考えているふりをやめる
for (var t = 10000; t <= 11200; t += 120) turn.Observe(t, 0.03, 0);
Check("待ちの間は考え中", turn.Observe(12500, 0.0005, 0) == VoiceVisualState.Thinking);
Check("25秒で静けさへ戻す", turn.Observe(38000, 0.0005, 0) == VoiceVisualState.InCall);
// 相手が喋っている間の回り込みで、自分の発話として数えない
var echo = new CallTurnTracker();
for (var t = 0; t <= 2000; t += 120) echo.Observe(t, 0.02, 0.06);
Check("相手の声が優先", echo.State == VoiceVisualState.Speaking);
Check("回り込みでは考え中にならない", echo.Observe(4000, 0.0005, 0) == VoiceVisualState.InCall);
// 騒がしい部屋ではフロアが育ち、ノイズを声と読まなくなる
var noisy = new CallTurnTracker();
for (var t = 0; t <= 60000; t += 120) noisy.Observe(t, 0.0028, 0);
Check("フロアが学習される", noisy.MicThreshold > 0.005);
turn.Reset();
Check("通話ごとに数え直す", turn.State == VoiceVisualState.InCall
    && turn.Observe(0, 0.0005, 0) == VoiceVisualState.InCall);

// 窓を右へ広げる置き方。左端は原則そのままで、画面端では窓ごと寄せる
var work = new ExpansionGeometry.Rect(0, 0, 1920, 1040);
var mid = ExpansionGeometry.Expand(new(400, 100, 470, 735), work);
Check("真ん中では右へ同じ幅", mid == new ExpansionGeometry.Rect(400, 100, 940, 735));
var edge = ExpansionGeometry.Expand(new(1400, 100, 470, 735), work);
Check("画面端では左へ寄せる", edge.Left == 1920 - 940 && edge.Width == 940);
Check("寄せても高さと上端は同じ", edge.Top == 100 && edge.Height == 735);
var left2 = ExpansionGeometry.Expand(new(-1600, 50, 470, 735),
    new ExpansionGeometry.Rect(-1920, 0, 1920, 1040));
Check("左のモニターでもその中へ収める", left2.Left >= -1920 && left2.Left + left2.Width <= 0);
var narrow = ExpansionGeometry.Expand(new(50, 0, 470, 735),
    new ExpansionGeometry.Rect(0, 0, 800, 600));
Check("狭い画面では作業領域で頭打ち", narrow.Width == 800 && narrow.Left == 0);
var tiny = ExpansionGeometry.Expand(new(0, 0, 470, 735),
    new ExpansionGeometry.Rect(0, 0, 400, 600));
Check("元の幅より狭くはしない", tiny.Width == 470);


// ── 窓の割り振り（モックv3）── 既定940、通話中はミューズ280〜470・チャット下限360
Check("既定は940x800", new AppSettings().WindowWidth == 940 && new AppSettings().WindowHeight == 800);
Check("移行の印は最初は無い", !new AppSettings().WideLayoutMigrated);
var oldSettings = JsonSerializer.Deserialize<AppSettings>("{\"WindowWidth\":470,\"WindowLeft\":1400}");
Check("旧設定は印なしで幅が残る",
    oldSettings is { WindowWidth: 470, WideLayoutMigrated: false });

CallLayout.Plan At(double w) => new CallLayout().Begin(w);
Check("940は470と470", At(940) == new CallLayout.Plan(true, 470, 470));
Check("1280はミューズ470固定で余りはチャット", At(1280) == new CallLayout.Plan(true, 470, 810));
Check("広げた分は全部チャット", At(2000) == new CallLayout.Plan(true, 470, 1530));
Check("830ちょうどは470と360", At(830) == new CallLayout.Plan(true, 470, 360));
Check("829はチャット360を守りミューズが縮む", At(829) == new CallLayout.Plan(true, 469, 360));
Check("680はモック通り320と360", At(680) == new CallLayout.Plan(true, 320, 360));
Check("641は281と360", At(641) == new CallLayout.Plan(true, 281, 360));
Check("640ちょうどは280と360で開いたまま", At(640) == new CallLayout.Plan(true, 280, 360));
Check("639はチャットを畳んでミューズ全幅", At(639) == new CallLayout.Plan(false, 639, 0));
Check("400でもミューズ全幅", At(400) == new CallLayout.Plan(false, 400, 0));
Check("境界の数字は取り分から出る",
    CallLayout.FoldBelow == 640 && CallLayout.WideAt == 830 && CallLayout.RestoreAt == 660);

// 自動で畳んだ回だけ660で戻す。640で戻すと境目の往復で瞬く
var lay = new CallLayout();
lay.Begin(940);
Check("639で自動で畳む", !lay.Resize(639).ChatVisible && lay.AutoFolded);
Check("640へ戻してもまだ畳んだまま", !lay.Resize(640).ChatVisible);
Check("659でもまだ", !lay.Resize(659).ChatVisible);
Check("660で戻す", lay.Resize(660) == new CallLayout.Plan(true, 300, 360) && !lay.AutoFolded);
Check("戻した後645でも開いたまま", lay.Resize(645).ChatVisible);
Check("もう一度639で畳む", !lay.Resize(639).ChatVisible && lay.AutoFolded);
// 狭い窓で始まった通話も同じ。650で始まれば最初から開いている
var narrowStart = new CallLayout();
Check("630で始まれば畳んだ状態", !narrowStart.Begin(630).ChatVisible && narrowStart.AutoFolded);
Check("650まで広げてもまだ畳んだまま", !narrowStart.Resize(650).ChatVisible);
Check("660で開く", narrowStart.Resize(660).ChatVisible);
Check("650で始まれば開いている", new CallLayout().Begin(650) == new CallLayout.Plan(true, 290, 360));

// 手で畳んだ回は、広げても勝手に戻さない
var manual = new CallLayout();
manual.Begin(940);
manual.FoldManually();
Check("手で畳むとミューズ全幅", manual.Current(940) == new CallLayout.Plan(false, 940, 0));
Check("広げても出てこない", !manual.Resize(1280).ChatVisible);
Check("狭くして広げ直しても出てこない",
    !manual.Resize(600).ChatVisible && !manual.Resize(940).ChatVisible && !manual.AutoFolded);
manual.OpenManually(940);
Check("押せば開く", manual.Current(940) == new CallLayout.Plan(true, 470, 470));
// 通話ごとに決め直す。前の通話で畳んでいても引きずらない
manual.FoldManually();
Check("次の通話は開いた状態から", manual.Begin(940).ChatVisible);

// 狭い窓でチャットボタン。アプリ側が640まで広げてから実幅を渡す
var widened = new CallLayout();
widened.Begin(500);
widened.OpenManually(640);
Check("640まで広げれば280と360", widened.Current(640) == new CallLayout.Plan(true, 280, 360));
Check("その後639へ縮めれば自動で畳む", !widened.Resize(639).ChatVisible && widened.AutoFolded);
// 作業領域が狭くて640に届かない回は、その場で開いて狭い間は畳み直さない
var cramped = new CallLayout();
cramped.Begin(500);
cramped.OpenManually(600);
Check("600ではミューズ280を守り残りがチャット",
    cramped.Current(600) == new CallLayout.Plan(true, 280, 320));
Check("狭いまま動かしても畳み直さない", cramped.Resize(590).ChatVisible);
Check("640以上へ戻れば普通の配分", cramped.Resize(680) == new CallLayout.Plan(true, 320, 360));
Check("その後は639で自動で畳む", !cramped.Resize(639).ChatVisible);

// 640まで広げる置き方。作業領域に入る範囲で止まり、元の幅より狭くしない
Check("真ん中では左端そのまま",
    ExpansionGeometry.WidenTo(new(400, 100, 500, 800), work, 640)
    == new ExpansionGeometry.Rect(400, 100, 640, 800));
var widenEdge = ExpansionGeometry.WidenTo(new(1600, 100, 500, 800), work, 640);
Check("画面端では窓ごと左へ寄せる", widenEdge.Width == 640 && widenEdge.Left == 1920 - 640);
var widenCramped = ExpansionGeometry.WidenTo(new(50, 0, 500, 800),
    new ExpansionGeometry.Rect(0, 0, 600, 700), 640);
Check("作業領域が狭ければ入る範囲で止まる", widenCramped.Width == 600 && widenCramped.Left == 0);
Check("すでに足りていれば動かさない",
    ExpansionGeometry.WidenTo(new(300, 50, 700, 800), work, 640)
    == new ExpansionGeometry.Rect(300, 50, 700, 800));
var widenLeft = ExpansionGeometry.WidenTo(new(-500, 50, 500, 800),
    new ExpansionGeometry.Rect(-1920, 0, 1920, 1040), 640);
Check("左のモニターでもその中へ収める", widenLeft.Width == 640 && widenLeft.Left + 640 <= 0);

// 起動時の大きさ。移行は1回だけ940へ広げて画面内へ寄せ、その後は尊重する
var migrated = StartupGeometry.Resolve(new(400, 100, 470, 800), work, true);
Check("移行で940へ広がる", migrated == new ExpansionGeometry.Rect(400, 100, 940, 800));
Check("画面端の窓は収まる所へ寄せる",
    StartupGeometry.Resolve(new(1400, 100, 470, 800), work, true).Left == 1920 - 940);
Check("すでに広い窓は縮めない",
    StartupGeometry.Resolve(new(100, 50, 1200, 800), work, true).Width == 1200);
Check("狭い作業領域ではそこまで",
    StartupGeometry.Resolve(new(300, 0, 470, 800), new(0, 0, 800, 900), true)
    == new ExpansionGeometry.Rect(0, 0, 800, 800));
var tallMigration = StartupGeometry.Resolve(new(100, 100, 470, 800), new(0, 0, 1920, 700), true);
Check("高さも入らなければ作業領域まで", tallMigration.Height == 700 && tallMigration.Top == 0);
var leftMonitor = StartupGeometry.Resolve(new(-500, 50, 470, 800),
    new ExpansionGeometry.Rect(-1920, 0, 1920, 1040), true);
Check("移行で主モニターへ引っ越さない",
    leftMonitor.Width == 940 && leftMonitor.Left >= -1920 && leftMonitor.Left + 940 <= 0);
Check("移行済みは狭いまま尊重する",
    StartupGeometry.Resolve(new(1400, 100, 470, 800), work, false)
    == new ExpansionGeometry.Rect(1400, 100, 470, 800));
Check("900の上限はもう無い",
    StartupGeometry.Resolve(new(100, 50, 1500, 800), work, false).Width == 1500);
Check("作業領域より広い保存値だけ抑える",
    StartupGeometry.Resolve(new(0, 50, 2500, 800), work, false).Width == 1920);
Check("壊れた小さい幅は380へ",
    StartupGeometry.Resolve(new(100, 50, 200, 800), work, false).Width == 380);
Check("移行済みの位置には触らない",
    StartupGeometry.Resolve(new(1800, 900, 470, 800), work, false)
    == new ExpansionGeometry.Rect(1800, 900, 470, 800));

// 終了ボタンが特定できない回の受け口。判定も受け皿も画面側で、窓は印だけ読む
var diagCard = CallDiag.Parse(
    "card score=9999 mode=card scale=2.10 avatar=video-held reason=no-end "
    + "others=none move=kept end=none muteBtn=ok muted=false(label)");
Check("カード表示に留まっている回を見分ける",
    diagCard.CardWithoutEnd && diagCard.Reason == "no-end" && diagCard.EndFound == false);
Check("アバター表示では理由を出さない",
    !CallDiag.Parse("mode=avatar avatar=video end=ok muteBtn=ok").CardWithoutEnd);
Check("アバターが無いだけのカードも理由は同じではない",
    CallDiag.Parse("mode=card avatar=none best=none end=ok").Reason == ""
    && !CallDiag.Parse("mode=card avatar=none best=none end=ok").CardWithoutEnd);
Check("印が無い回は分からないまま",
    CallDiag.Parse("mode=unapplied muted=null(-)").EndFound is null
    && CallDiag.Parse("").Mode == "" && CallDiag.Parse(null).EndFound is null);

// 「触ってよい範囲」は入れたい人だけのつまみ。既定も、項目の無い
// 既存設定もオフで、今まで制限なしだった人を勝手に制限しない。
Check("範囲は既定でオフ", !new AppSettings().AccessScopeEnabled);
var legacySettings = JsonSerializer.Deserialize<AppSettings>(
    "{\"PermissionLevelValue\":2,\"PcControlEnabled\":true,\"WakeEnabled\":true}")!;
legacySettings.Normalize();
Check("既存設定はオフのまま読める",
    !legacySettings.AccessScopeEnabled && legacySettings.PcOn
    && legacySettings.AccessFolders.Count == 0 && legacySettings.AccessShellCommands.Count == 0);
Check("動詞は既定で全部オン",
    legacySettings.AccessVerbMedia && legacySettings.AccessVerbVolume && legacySettings.AccessVerbWeather
    && legacySettings.AccessVerbStatus && legacySettings.AccessVerbVoice);
var messy = new AppSettings
{
    AccessScopeEnabled = true,
    AccessFolders = new() { " C:\\work ", "C:\\WORK", "", "  " },
    AccessApps = new() { "chrome", "Chrome" },
};
messy.Normalize();
Check("一覧は空と重複を落とす",
    messy.AccessFolders.Count == 1 && messy.AccessFolders[0] == "C:\\work"
    && messy.AccessApps.Count == 1);
var scopeRoundTrip = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(messy))!;
Check("範囲は保存して読み直せる",
    scopeRoundTrip.AccessScopeEnabled && scopeRoundTrip.AccessFolders[0] == "C:\\work");

// 設定画面は開いた時点の一覧を掴む。保存で一覧の実体が入れ替わると、
// その後の追加・削除が保存済みの設定へ届かない
var heldScope = new AppSettings
{
    AccessScopeEnabled = true,
    AccessFolders = new() { "C:\\work" },
    AccessApps = new() { "chrome" },
    AccessShellCommands = new() { "git" },
};
var heldFolders = heldScope.AccessFolders;
var heldApps = heldScope.AccessApps;
var heldCommands = heldScope.AccessShellCommands;
heldScope.Normalize(); // 別の経路の保存と同じ掃除
heldFolders.Add("C:\\other");
heldApps.Remove("chrome");
heldCommands.Add("dotnet build");
heldScope.Normalize();
var heldReload = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(heldScope))!;
Check("保存のあとも掴んだ一覧への追加が残る",
    heldReload.AccessFolders.Contains("C:\\other")
    && !heldReload.AccessApps.Contains("chrome")
    && heldReload.AccessShellCommands.Contains("dotnet build"));
Check("保存は一覧の実体を差し替えない",
    ReferenceEquals(heldFolders, heldScope.AccessFolders)
    && ReferenceEquals(heldApps, heldScope.AccessApps)
    && ReferenceEquals(heldCommands, heldScope.AccessShellCommands));

// 接続の URL とメール。値はダミー。パスワードは扱わない
var bridge = new AppSettings
{
    BridgeUrl = "http://127.0.0.1:18090",
    BridgeEmail = "app@example.invalid",
};
bridge.BridgeUrl = "http://127.0.0.1:18091";
bridge.BridgeEmail = "relay@example.invalid";
var bridgeReload = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(bridge))!;
Check("URLとメールは保存して読み直せる",
    bridgeReload.BridgeUrl == "http://127.0.0.1:18091"
    && bridgeReload.BridgeEmail == "relay@example.invalid");
var settingsUi = File.ReadAllText(Path.Combine(
    Path.GetDirectoryName(Path.GetFullPath(defsPath))!, "..", "src", "WakeMuse", "Views", "SettingsWindow.cs"));
Check("URLの編集は設定へ書く",
    settingsUi.Contains("s.BridgeUrl = url.Text.Trim()")
    && settingsUi.Contains("url.TextChanged"));
Check("メールの編集は設定へ書く",
    settingsUi.Contains("s.BridgeEmail = email.Text.Trim()")
    && settingsUi.Contains("email.TextChanged"));

// ── 下部の並び ── 位置は窓幅だけで決まる。要素の出し入れは入力に無いので、
// パネルが出ても停止が出ても中央は動かない（2026-12-20 の崩れの再発防止）
foreach (var w in new double[] { 400, 500, 560, 639, 640, 660, 700, 830, 940, 1280, 1920 })
{
    var b = BarLayout.Compute(w);
    Check($"オーブは{w}でも窓の真ん中", b.OrbCenterX == w / 2 && b.OrbX + BarLayout.OrbHit / 2 == w / 2);
    Check($"歯車とパネルは{w}でも左右対称",
        b.GearX == w - (b.PanelX + BarLayout.SideHit));
    Check($"通話は{w}でもオーブの右脇の定位置",
        b.CallX + BarLayout.CallSize / 2 - b.OrbCenterX == BarLayout.CallOffset);
    Check($"音声入力は{w}でもオーブを挟んで通話と対称",
        b.OrbCenterX - (b.DictationX + BarLayout.CallSize / 2) == BarLayout.CallOffset);
    // 当たり判定が重ならない。400 は窓の最小幅で、一番きつい回
    Check($"要素は{w}でも重ならない",
        b.GearX + BarLayout.SideHit <= b.StopX
        && b.StopX + BarLayout.StopSize <= b.DictationX
        && b.DictationX + BarLayout.CallSize <= b.OrbX + 16
        && b.OrbX + BarLayout.OrbHit <= b.CallX
        && b.CallX + BarLayout.CallSize <= b.PanelX
        && b.PanelX + BarLayout.SideHit <= w);
}
Check("940の並び", BarLayout.Compute(940) is
    { GearX: 22, StopX: 68, OrbCenterX: 470, OrbX: 436, DictationX: 372, CallX: 520, PanelX: 874 });
Check("歯車とパネルは同じ当たり判定", BarLayout.SideHit == 44);
// 縦線がある回は線から右端までの面の真ん中（2026-12-22）。窓全体の
// 真ん中だと、線の右の面の中では左へ寄って見える
Check("線78・940では面の真ん中509", BarLayout.Compute(940, 78).OrbCenterX == 509);
Check("線が無ければ窓の真ん中", BarLayout.Compute(940, 0).OrbCenterX == 470);
Check("停止は線の右", BarLayout.Compute(940, 78).StopX == 88);
Check("狭くても通話とパネルは重ならない",
    BarLayout.Compute(400, 78).CallX + BarLayout.CallSize <= BarLayout.Compute(400, 78).PanelX);
Check("右すぎる線は信じない", BarLayout.Compute(940, 800).OrbCenterX == 470);
Check("壊れた幅でも落ちない", BarLayout.Compute(0).OrbCenterX == 0
    && BarLayout.Compute(double.NaN).OrbCenterX == 0);
// 歯車のホバーの円は、ページ側のボタン寸法に内接する（2026-12-22）。
// 角丸の四角に戻ると muse.ai のサイドバーと形が食い違う
Check("ホバーの円は正方形に内接", BarLayout.HoverRadius(44, 44) == 22);
Check("ホバーの円は短い辺に合わせる", BarLayout.HoverRadius(36, 40) == 18
    && BarLayout.HoverRadius(40, 36) == 18);
Check("ホバーの円は壊れた寸法でも0", BarLayout.HoverRadius(0, 44) == 0
    && BarLayout.HoverRadius(double.NaN, 44) == 0);
// ホバーの円盤の直径は muse.ai 実物の画素計測（ボタン72×45で
// 直径35、ベタ単色）。高さに比例し、幅を超えないこと
Check("ホバーの円盤は実測どおり72x45で35", BarLayout.HoverDiscDiameter(72, 45) == 35);
Check("ホバーの円盤は高さに比例", Math.Abs(BarLayout.HoverDiscDiameter(44, 44) - 44 * 35.0 / 45.0) < 1e-9);
Check("ホバーの円盤は幅を超えない", BarLayout.HoverDiscDiameter(30, 45) == 30);
Check("ホバーの円盤は壊れた寸法でも0", BarLayout.HoverDiscDiameter(0, 44) == 0
    && BarLayout.HoverDiscDiameter(double.NaN, 44) == 0);

// ── 起動時の自己差し替え（2026-12-22）── 印とハッシュの照合と、
// 手渡しの判断。起動役から起動された回は二度手渡ししない
var _mk = SelfUpdate.ParseMarker(SelfUpdate.SerializeMarker(new SelfUpdate.Marker("AB12CD")));
Check("差し替えの印は往復する", _mk is not null && _mk.DllSha256 == "AB12CD");
Check("差し替えの印は壊れた JSON で null", SelfUpdate.ParseMarker("{") is null
    && SelfUpdate.ParseMarker("") is null && SelfUpdate.ParseMarker("{}") is null);
Check("差し替えのハッシュ照合は大小不問", SelfUpdate.HashMatches(_mk, "ab12cd")
    && !SelfUpdate.HashMatches(_mk, "AB12CE") && !SelfUpdate.HashMatches(null, "AB12CD"));
Check("手渡しは印と起動役があるときだけ", SelfUpdate.ShouldHandOff(true, true, Array.Empty<string>())
    && !SelfUpdate.ShouldHandOff(false, true, Array.Empty<string>())
    && !SelfUpdate.ShouldHandOff(true, false, Array.Empty<string>()));
Check("手渡しは起動役からの回ではしない",
    !SelfUpdate.ShouldHandOff(true, true, new[] { SelfUpdate.AppliedArg }));

// ── 通話先の決定（2026-12-22 夜、入口基準）── 声は通話用へ遷移、ボタンは今のページ
// バックグラウンドからなら通話用。遷移が要るかどうかまでここで決まる
var dedicated = "aaaaaaaa-1111-2222-3333-444444444444";
var other = "bbbbbbbb-1111-2222-3333-444444444444";
string Thread(string x) => $"https://muse.ai/thread/{x}";
Check("コピーの待機先は通話用があっても左のチャット",
    CallMirror.Decide(Thread(other)) == new CallStandby.Target(other, "mirror"));
Check("コピーの待機先はチャットでないページでは無い",
    !CallMirror.Decide("https://muse.ai/").HasTarget);
Check("今のページで始める回はコピーが持っていればコピーの面",
    CallMirror.ChoosePage(targetDedicated: false, mirrorHoldsTarget: true) == CallMirror.Page.Mirror);
Check("今のページで始める回もコピーが無ければ主の面",
    CallMirror.ChoosePage(targetDedicated: false, mirrorHoldsTarget: false) == CallMirror.Page.Primary);
Check("通話用で始める回はコピーがあっても主の面",
    CallMirror.ChoosePage(targetDedicated: true, mirrorHoldsTarget: true) == CallMirror.Page.Primary);
Check("声で別のチャットを開いていれば通話用へ遷移してから始める",
    CallRouting.Decide(CallEntry.Voice, Thread(other), dedicated) == new CallRouting.Target(dedicated, true, true));
Check("声でも通話用にいれば遷移しない",
    CallRouting.Decide(CallEntry.Voice, Thread(dedicated), dedicated) == new CallRouting.Target(dedicated, true, false));
Check("声でホームを開いていれば通話用へ",
    CallRouting.Decide(CallEntry.Voice, "https://muse.ai/", dedicated) == new CallRouting.Target(dedicated, true, true));
Check("声で通話用が未設定なら今のページで始める（遷移なし）",
    CallRouting.Decide(CallEntry.Voice, Thread(other), "") == new CallRouting.Target(other, false, false));
Check("声で通話用が未設定でチャットも開いていなければ始められない",
    !CallRouting.Decide(CallEntry.Voice, "https://muse.ai/", "").CanStart);
Check("ボタンなら別のチャットでもそのページで始める（遷移なし）",
    CallRouting.Decide(CallEntry.Button, Thread(other), dedicated) == new CallRouting.Target(other, false, false));
Check("ボタンで通話用を開いていればそのまま",
    CallRouting.Decide(CallEntry.Button, Thread(dedicated), dedicated) == new CallRouting.Target(dedicated, true, false));
Check("ボタンでホームなら通話用へ（そのページでは始められない）",
    CallRouting.Decide(CallEntry.Button, "https://muse.ai/", dedicated) == new CallRouting.Target(dedicated, true, true));
Check("ボタンで通話用が未設定なら今のページで始める",
    CallRouting.Decide(CallEntry.Button, Thread(other), "") == new CallRouting.Target(other, false, false));
Check("ボタンで通話用が未設定でチャットも開いていなければ始められない",
    !CallRouting.Decide(CallEntry.Button, "https://muse.ai/", "").CanStart);
Check("外部のページは今のチャットにしない",
    CallRouting.Decide(CallEntry.Voice, $"https://example.com/thread/{other}", dedicated).Navigate
    && CallRouting.Decide(CallEntry.Button, $"https://example.com/thread/{other}", dedicated).Navigate);
Check("IDの大文字小文字で取り違えない",
    !CallRouting.Decide(CallEntry.Voice, Thread(dedicated.ToUpperInvariant()), dedicated).Navigate);
Check("ログの名前はIDを含まない",
    CallRouting.Decide(CallEntry.Button, Thread(other), dedicated).Describe == "current"
    && CallRouting.Decide(CallEntry.Voice, Thread(other), dedicated).Describe == "dedicated-nav");
Check("入口は声の経路だけ声になる",
    CallRouting.EntryOf("wake-word") == CallEntry.Voice
    && CallRouting.EntryOf("wake-command") == CallEntry.Voice
    && CallRouting.EntryOf("tap") == CallEntry.Button
    && CallRouting.EntryOf("tray-call") == CallEntry.Button);

// ── 音声入力（2026-12-22）── 押す・もう一度・さらにもう一度と、
// ミュート／通話中で始まらないこと
Check("待機で押せば録音", DictationRules.Tap(DictationState.Idle, false, false) == DictationTap.Start);
Check("録音中にもう一度で文字起こしへ", DictationRules.Tap(DictationState.Recording, false, false) == DictationTap.Stop);
Check("送信待ちでさらにもう一度で送信", DictationRules.Tap(DictationState.SendReady, false, false) == DictationTap.Send);
Check("文字起こし中の連打は受けない", DictationRules.Tap(DictationState.Transcribing, false, false) == DictationTap.None);
Check("開始中と送信中も受けない",
    DictationRules.Tap(DictationState.Starting, false, false) == DictationTap.None
    && DictationRules.Tap(DictationState.Sending, false, false) == DictationTap.None);
Check("失敗のあとは押し直せる", DictationRules.Tap(DictationState.Failed, false, false) == DictationTap.Start);
Check("ミュート中は始まらない", DictationRules.Tap(DictationState.Idle, true, false) == DictationTap.None);
Check("通話中は始まらない", DictationRules.Tap(DictationState.Idle, false, true) == DictationTap.None);
Check("録音済みの分を止める操作は塞がない",
    DictationRules.Tap(DictationState.Recording, true, false) == DictationTap.Stop);
Check("通話中は送信待ちでも送らない",
    DictationRules.Tap(DictationState.SendReady, false, true) == DictationTap.None);
Check("長押しで取り消せるのは録音中と送信待ち",
    DictationRules.CanCancel(DictationState.Recording)
    && DictationRules.CanCancel(DictationState.SendReady)
    && !DictationRules.CanCancel(DictationState.Idle)
    && !DictationRules.CanCancel(DictationState.Transcribing));
Check("長押しは600ms", DictationRules.LongPressMs == 600);
Check("押せない顔は待機なのに始められない回だけ",
    DictationRules.Blocked(DictationState.Idle, true, false)
    && DictationRules.Blocked(DictationState.Idle, false, true)
    && !DictationRules.Blocked(DictationState.Recording, true, false)
    && !DictationRules.Blocked(DictationState.Idle, false, false));
Check("合言葉を止めるのはマイクを持っている間だけ",
    DictationRules.HoldsMicrophone(DictationState.Starting)
    && DictationRules.HoldsMicrophone(DictationState.Recording)
    && !DictationRules.HoldsMicrophone(DictationState.Transcribing)
    && !DictationRules.HoldsMicrophone(DictationState.SendReady));
Check("合言葉を受けないのは音声入力の流れが終わるまで（送信待ちを含む）",
    DictationRules.SuppressesWakeWord(DictationState.Starting)
    && DictationRules.SuppressesWakeWord(DictationState.Recording)
    && DictationRules.SuppressesWakeWord(DictationState.Transcribing)
    && DictationRules.SuppressesWakeWord(DictationState.SendReady)
    && DictationRules.SuppressesWakeWord(DictationState.Sending)
    && !DictationRules.SuppressesWakeWord(DictationState.Idle)
    && !DictationRules.SuppressesWakeWord(DictationState.Failed));
WebChecks.Run(Check);   // 空振りの戻し方と、通話の覆いの外し方
BoundaryChecks.Run(Check, Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(defsPath))!)!);   // 見た目と機能の境目

// ── 右の通話専用の待機先 ── 通話用があれば常に通話用、無ければ左へ追従
Check("通話用があれば左が別のチャットでも待機先は通話用",
    CallStandby.Decide(Thread(other), dedicated) == new CallStandby.Target(dedicated, "dedicated"));
Check("通話用があればホームや設定でも待機先は通話用",
    CallStandby.Decide("https://muse.ai/", dedicated).ChatId == dedicated
    && CallStandby.Decide("https://muse.ai/settings", dedicated).ChatId == dedicated);
Check("外部のページへは追従しない",
    CallStandby.Decide($"https://example.com/thread/{other}", dedicated).ChatId == dedicated);
Check("通話用が未設定なら左のチャットへ追従する",
    CallStandby.Decide(Thread(other), "") == new CallStandby.Target(other, "follow"));
Check("通話用が未設定でチャットも開いていなければ待機先が無い",
    !CallStandby.Decide("https://muse.ai/", "").HasTarget);
Check("待機先は声の行き先と一致する（通話用がある回）",
    new[] { Thread(other), Thread(dedicated), "https://muse.ai/" }
        .All(u => CallStandby.Decide(u, dedicated).ChatId
               == CallRouting.Decide(CallEntry.Voice, u, dedicated).ChatId));
Check("待機先はボタンの行き先と一致する（通話用が無い回）",
    new[] { Thread(other), Thread(dedicated) }
        .All(u => CallStandby.Decide(u, "").ChatId
               == CallRouting.Decide(CallEntry.Button, u, "").ChatId));


// ── 隠れている間の左の待機（2026-12-22）── 隠れた回だけ左も通話用へ。
// 書きかけは向こうが持っているので判定に入らない。止めるのは音声入力の途中だけ
Check("隠れて別のチャットなら左も移す",
    HiddenStandby.ParkMark(true, Thread(other), dedicated, DictationState.Idle, true) == other);
Check("隠れてメインチャットなら main の印で覚える",
    HiddenStandby.ParkMark(true, "https://muse.ai/", dedicated, DictationState.Idle, true) == ChatUrl.MainChat);
Check("見えている回は前面から外れていても移さない",
    HiddenStandby.ParkMark(false, Thread(other), dedicated, DictationState.Idle, true) == "");
Check("もう通話用にいる回は移さない",
    HiddenStandby.ParkMark(true, Thread(dedicated), dedicated, DictationState.Idle, true) == "");
Check("入力欄が読めない回は移さない（ルートはログイン画面でも同じURL）",
    HiddenStandby.ParkMark(true, "https://muse.ai/", dedicated, DictationState.Idle, false) == ""
    && HiddenStandby.ParkMark(true, Thread(other), dedicated, DictationState.Idle, false) == "");
Check("音声入力の途中は移さない（こちらの状態と入力欄がずれる）",
    new[] { DictationState.Starting, DictationState.Recording, DictationState.Transcribing,
            DictationState.SendReady, DictationState.Sending }
        .All(d => HiddenStandby.ParkMark(true, Thread(other), dedicated, d, true) == ""));
Check("音声入力が失敗で止まっている回は移してよい",
    HiddenStandby.ParkMark(true, Thread(other), dedicated, DictationState.Failed, true) == other);
Check("通話用が未設定なら移さない",
    HiddenStandby.ParkMark(true, Thread(other), "", DictationState.Idle, true) == "");
Check("チャットではないページは移さない",
    HiddenStandby.ParkMark(true, "https://muse.ai/settings", dedicated, DictationState.Idle, true) == ""
    && HiddenStandby.ParkMark(true, $"https://example.com/thread/{other}", dedicated, DictationState.Idle, true) == "");
Check("戻る先の印はそのページに一致する",
    ChatUrl.MatchesChat(Thread(other), HiddenStandby.ParkMark(true, Thread(other), dedicated, DictationState.Idle, true))
    && ChatUrl.MatchesChat("https://muse.ai/", ChatUrl.MainChat)
    && !ChatUrl.MatchesChat(Thread(dedicated), ChatUrl.MainChat));
// 呼び出しの線引き。マウスとホットキーは戻す、声とトレイの「通話」はそのまま
Check("トレイ・タスクバー・ホットキーは元のページへ戻す",
    new[] { "tray", "taskbar", "hotkey", "settings" }.All(HiddenStandby.ReturnsToChat));
Check("声とトレイの通話と受話器は通話用のまま",
    new[] { "wake-word", "wake-command", "tray-call", "tap", "" }.All(x => !HiddenStandby.ReturnsToChat(x)));

// ── バーの動き ── 収まればタイマーを止められる形
Check("遷移は両端で張り付く",
    AuraMotion.EaseOutCubic(0) == 0 && AuraMotion.EaseOutCubic(1) == 1
    && AuraMotion.EaseOutCubic(2) == 1 && AuraMotion.EaseOutCubic(-1) == 0);
Check("受話器は少し行き過ぎて戻る",
    AuraMotion.EaseOutBack(1) == 1 && AuraMotion.EaseOutBack(0.8) > 1);
Check("ホバーは目標へ張り付いて止まる",
    AuraMotion.Approach(0.999, 1, 16, 70) == 1
    && AuraMotion.Approach(0.001, 0, 16, 70) == 0);
Check("押下の方がホバーより速い",
    AuraMotion.Approach(0, 1, 16, 45) > AuraMotion.Approach(0, 1, 16, 70));
Check("呼吸は0から1を往復する",
    Math.Abs(AuraMotion.Pulse(0)) < 0.001
    && Math.Abs(AuraMotion.Pulse(AuraMotion.PulseMs / 2) - 1) < 0.001);
Check("呼び出し中の揺れは取る形の周りだけ",
    Math.Abs(AuraMotion.RingDegrees(155)) <= 9.001 && AuraMotion.RingDegrees(0) == 0);

// ── 設定ウィンドウの置き場所 ── 開くたび26pxずれたのは開始位置を
// 指定していなかったため。中央へ寄せて作業領域へ収める計算を固める
var area = new WindowPlacement.Rect(0, 0, 1920, 1040);
var owner = new WindowPlacement.Rect(500, 100, 940, 813);
Check("所有者の中央に置く",
    WindowPlacement.CenterOnOwner(owner, 540, 800, area) == (700.0, 106.5));
Check("何回計算しても同じ場所（ずれて並ばない）",
    Enumerable.Range(0, 5).All(_ =>
        WindowPlacement.CenterOnOwner(owner, 540, 800, area) == (700.0, 106.5)));
Check("所有者が右端でも作業領域の中に収まる",
    WindowPlacement.CenterOnOwner(new(1700, 100, 940, 813), 540, 800, area).Left == 1380);
Check("所有者が上端でも題名が出る",
    WindowPlacement.CenterOnOwner(new(500, 0, 940, 300), 540, 800, area).Top == 0);
Check("置く窓の方が背が高い回も下が出ない",
    WindowPlacement.CenterOnOwner(new(500, 600, 940, 400), 540, 800, area).Top == 240);
Check("作業領域より大きい窓は左上を合わせる",
    WindowPlacement.CenterOnOwner(owner, 2400, 1400, area) == (0.0, 0.0));
// 左のモニター（負の座標）でも同じ計算で通る
var leftArea = new WindowPlacement.Rect(-1920, 0, 1920, 1040);
Check("負の座標のモニターでも中央に置く",
    WindowPlacement.CenterOnOwner(new(-1500, 100, 940, 813), 540, 800, leftArea)
    == (-1300.0, 106.5));
Check("壊れた所有者は作業領域の左上へ落とす",
    WindowPlacement.CenterOnOwner(new(double.NaN, 0, 940, 813), 540, 800, area) == (0.0, 0.0)
    && WindowPlacement.CenterOnOwner(owner, 0, 800, area) == (0.0, 0.0));

// ── 503と白画面 ── 遷移の失敗と、成功したのに描けていない回は
// 別のカウンタ。同じにすると成功のたびに数え直されて永久に読み直す
var navFail = new WebReloadPolicy();
Check("503が続いても3回で止まる",
    navFail.OnFailure(503, false) == TimeSpan.FromSeconds(2)
    && navFail.OnFailure(503, false) == TimeSpan.FromSeconds(5)
    && navFail.OnFailure(503, false) == TimeSpan.FromSeconds(10)
    && navFail.OnFailure(503, false) is null);
Check("上限の後も回数は増えない", navFail.Attempts == 3 && navFail.OnFailure(0, false) is null);
navFail.Reset();
Check("成功の後はまた2秒から", navFail.OnFailure(503, false) == TimeSpan.FromSeconds(2));
// 失敗の種類が混ざっても上限は1つ。timed out の後に503が来る回がある
var mixed = new WebReloadPolicy();
mixed.OnFailure(0, false); mixed.OnFailure(503, false); mixed.OnFailure(429, false);
Check("種類が混ざっても上限は共通", mixed.OnFailure(500, false) is null);
// 認証や見つからない回は、間に挟まっても一過性の回数を消費しない
var between = new WebReloadPolicy();
between.OnFailure(503, false);
Check("404は回数を消費しない",
    between.OnFailure(404, false) is null && between.Attempts == 1
    && between.OnFailure(503, false) == TimeSpan.FromSeconds(5));

var blank = new BlankPagePolicy();
Check("白画面は間隔を広げて3回まで",
    blank.OnBlank(false) == TimeSpan.FromSeconds(2)
    && blank.OnBlank(false) == TimeSpan.FromSeconds(5)
    && blank.OnBlank(false) == TimeSpan.FromSeconds(10));
Check("上限を過ぎたら諦めたと分かる", blank.OnBlank(false) is null && blank.GaveUp);
Check("諦めた後も読み直し続けない", blank.OnBlank(false) is null && blank.Attempts == 3);
blank.OnContentConfirmed();
Check("描けた回で畳む", blank.Attempts == 0 && !blank.GaveUp
    && blank.OnBlank(false) == TimeSpan.FromSeconds(2));
// 遷移の成功そのものでは畳まない。成功したのに白いのがこの不具合で、
// 畳む口は中身の確認と手動の読み直しだけにしてある
var blankAgain = new BlankPagePolicy();
blankAgain.OnBlank(false); blankAgain.OnBlank(false);
blankAgain.OnManualReload();
Check("手で読み直したら上限を持ち越さない",
    blankAgain.Attempts == 0 && blankAgain.OnBlank(false) == TimeSpan.FromSeconds(2));
var blankBusy = new BlankPagePolicy();
Check("通話中は白画面でも読み直さず回数も消費しない",
    blankBusy.OnBlank(true) is null && blankBusy.Attempts == 0
    && blankBusy.OnBlank(false) == TimeSpan.FromSeconds(2));
Check("通話を挟んでも連続回数は残る",
    blankBusy.OnBlank(true) is null && blankBusy.OnBlank(false) == TimeSpan.FromSeconds(5));

// ── UIAの走査の上限 ── 返す数だけでは、名前で絞って当たらない回に
// 木を全部歩いてしまう
long clock = 1000;
var budget = new UiWalkBudget(3, 8000, () => clock);
Check("歩いた数の上限で止まる",
    budget.TryVisit() && budget.TryVisit() && budget.TryVisit() && !budget.TryVisit());
Check("打ち切った理由が残る", budget.TruncatedBy == "visited" && budget.Visited == 3);
Check("一度切ったら別の根でも歩かない", !budget.TryVisit() && budget.Visited == 3);
clock = 1000;
var timed = new UiWalkBudget(4000, 8000, () => clock);
Check("時間の中では歩ける", timed.TryVisit());
clock = 9000;
Check("時間の上限で止まる", !timed.TryVisit() && timed.TruncatedBy == "time");
Check("所要が読める", timed.ElapsedMs == 8000);
clock = 0;
var fresh2 = new UiWalkBudget(4000, 8000, () => clock);
Check("歩き切れた回に印は付かない", fresh2.TryVisit() && fresh2.TruncatedBy is null);
Check("変な上限でも1つは歩ける", new UiWalkBudget(0, 0, () => 0L).MaxVisited == 1);

// ── 状態遷移のログ ── 監視の周期から毎回呼んでも、変化した回だけ
var states = new TransitionLog();
Check("最初の状態は1行", states.Note("call", "starting", 0) == "state call: starting");
Check("同じ状態の間は何も書かない",
    Enumerable.Range(1, 100).All(i => states.Note("call", "starting", i * 150) is null));
Check("変化した回に前の滞在時間が付く",
    states.Note("call", "active", 3000, "cardMs=2900")
    == "state call: starting -> active (after 3000ms) cardMs=2900");
Check("経路ごとに別々に数える",
    states.Note("dictation", "idle", 3100) == "state dictation: idle"
    && states.Note("call", "active", 3200) is null);
Check("空振りは最初だけ書く",
    states.Miss("call", "phone-button", 4000, "candidates=0") == "miss call: phone-button candidates=0"
    && Enumerable.Range(1, 20).All(i => states.Miss("call", "phone-button", 4000 + i * 150) is null));
Check("見つかった回に回数と所要が付く",
    states.Found("call", 7000) == "found call: phone-button misses=21 for=3000ms");
Check("空振りが無かった回は何も書かない", states.Found("call", 7100) is null);
states.Miss("nav", "composer", 8000);
var switched = states.Miss("nav", "phone", 9000) ?? "";
Check("別の空振りへ移った回は前を畳んでから書く",
    switched.StartsWith("miss-end nav: composer") && switched.Contains("\nmiss nav: phone"));
Check("全部の経路を1行で読める",
    states.Snapshot() == "call=active dictation=idle nav=-!phonex1");
Check("要約の改行は畳む",
    new TransitionLog().Note("call", "x", 0, "a\nb\r\n  c") == "state call: x a b c");
Check("長い要約は切る", (new TransitionLog().Note("call", "x", 0, new string('あ', 500)) ?? "").Length < 200);
Check("空の申告は書かない",
    states.Note("", "active", 0) is null && states.Note("call", "", 0) is null
    && states.Miss("call", "", 0) is null);
Check("時刻が戻っても負の滞在時間にならない",
    (new TransitionLog() is var back && back.Note("call", "a", 5000) is not null
     ? back.Note("call", "b", 1000) : null) == "state call: a -> b (after 0ms)");

// ── バーの色（2026-12-22）── 既定は今の色、使い手が変える。1組だけ
// （テーマ分けはしない）。欠けたキーと壊れた値は既定へ落ちる
Check("色の目録は表の18項目", BarColorCatalog.Entries.Count == 18);
Check("既定は今の色",
    BarColorCatalog.Resolve(new AppSettings())["OrbOwn"] == "#7C6CFF"
    && BarColorCatalog.Resolve(new AppSettings())["CallIdle"] == "#3ED6C5"
    && BarColorCatalog.Resolve(new AppSettings())["CallActive"] == "#FF5C6C"
    && BarColorCatalog.Resolve(new AppSettings())["DictIdle"] == "#58A6FF");
Check("16進は # 有無と大小をそろえる",
    BarColorCatalog.TryNormalizeHex("58a6ff", out var h1) && h1 == "#58A6FF"
    && BarColorCatalog.TryNormalizeHex("#3ED6C5", out _));
Check("壊れた16進は通らない",
    !BarColorCatalog.TryNormalizeHex("#12345", out _)
    && !BarColorCatalog.TryNormalizeHex("zzzzzz", out _)
    && !BarColorCatalog.TryNormalizeHex("", out _));
var colored = new AppSettings();
colored.BarColors["OrbOwn"] = "#112233";
Check("1組の上書きが効く",
    BarColorCatalog.Resolve(colored)["OrbOwn"] == "#112233");
colored.BarColors["OrbOther"] = "壊れた値";
colored.BarColors["UnknownKey"] = "#000000";
colored.Normalize();
Check("掃除で壊れた値と知らないキーが落ちる",
    !colored.BarColors.ContainsKey("OrbOther")
    && !colored.BarColors.ContainsKey("UnknownKey")
    && colored.BarColors["OrbOwn"] == "#112233");
var colorRoundTrip = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(colored))!;
Check("色は保存して読み直せる",
    colorRoundTrip.BarColors["OrbOwn"] == "#112233"
    && BarColorCatalog.Resolve(colorRoundTrip)["OrbOwn"] == "#112233");
Check("旧設定は色の上書きなしで読める",
    JsonSerializer.Deserialize<AppSettings>("{\"PermissionLevelValue\":2}")!
        .BarColors.Count == 0);
// テーマ別だった頃の旧設定は、今のテーマで効いている分が1組へ移る
var legacy = new AppSettings();
legacy.BarColorsDark["OrbOwn"] = "#445566";
legacy.BarColorsLight["OrbOwn"] = "#112233";
legacy.BarColorsLight["CallActive"] = "#FF5C6C";
Check("移行は今のテーマの分を採る",
    BarColorCatalog.MigrateLegacy(legacy, light: true)
    && legacy.BarColors["OrbOwn"] == "#112233"
    && !legacy.BarColors.ContainsKey("CallActive")
    && legacy.BarColorsDark.Count == 0 && legacy.BarColorsLight.Count == 0);
Check("移行は1組があれば触らない",
    !BarColorCatalog.MigrateLegacy(legacy, light: false)
    && legacy.BarColors["OrbOwn"] == "#112233");
// ── ホットキーの検証 ── 登録側が解釈できる形だけを通す
Check("ホットキーは修飾＋本体で通る",
    HotkeyText.IsValid("Ctrl+Alt+M") && HotkeyText.IsValid("Ctrl+F5")
    && HotkeyText.IsValid("Alt+Shift+1"));
Check("ホットキーは修飾なし・本体なし・壊れた値を弾く",
    !HotkeyText.IsValid("M") && !HotkeyText.IsValid("Ctrl+Alt")
    && !HotkeyText.IsValid("abc") && !HotkeyText.IsValid("")
    && !HotkeyText.IsValid("Ctrl+Alt+Enter"));

// ── 復帰の静止画（RestoreFrame） ─────────────────────────────
var frameStore = new RestoreFrameStore(2);
frameStore.Put(new RestoreFrame(new byte[10], $"https://muse.ai/thread/{id}", 940, 688, 1));
Check("静止画は同じスレッドで見つかる",
    frameStore.Find($"https://muse.ai/thread/{id}?x=1") is not null);
Check("静止画は別のスレッドでは見つからない",
    frameStore.Find("https://muse.ai/thread/12345678-1234-1234-1234-1234567890ab") is null);
Check("静止画はルート同士で見つかる",
    RestoreFrame.SamePage("https://muse.ai/", "https://muse.ai/"));
Check("静止画は大きさが違えば出さない",
    RestoreFrame.SizeMatches(940, 688, 940, 688)
    && !RestoreFrame.SizeMatches(1200, 688, 940, 688));
Check("通話の面の絵は全幅で撮った物だけが重なる",
    RestoreFrame.CallPaneMatches(940, 688, 937, 688)
    && RestoreFrame.CallPaneMatches(930, 680, 937, 688)
    && !RestoreFrame.CallPaneMatches(470, 688, 937, 688)
    && !RestoreFrame.CallPaneMatches(760, 688, 937, 688)
    && !RestoreFrame.CallPaneMatches(940, 400, 937, 688)
    && !RestoreFrame.CallPaneMatches(940, 688, 0, 688));
frameStore.Put(new RestoreFrame(new byte[10], "https://muse.ai/", 940, 688, 2));
frameStore.Put(new RestoreFrame(new byte[10], "https://muse.ai/thread/12345678-1234-1234-1234-1234567890ab", 940, 688, 3));
Check("静止画は容量を超えたら古い順に捨てる", frameStore.Count == 2);

var packed = new RestoreFrame([1, 2, 3], "https://muse.ai/", 940, 688, 1).Pack();
var opened = RestoreFrame.Unpack(packed, 5);
Check("起動の絵は同じ中身で戻る", opened is { Url: "https://muse.ai/", Width: 940, Height: 688, AtTick: 5 }
    && opened.Png.SequenceEqual(new byte[] { 1, 2, 3 }));
Check("壊れた絵は無いのと同じ", RestoreFrame.Unpack(packed[..^1], 5) is null
    && RestoreFrame.Unpack([], 5) is null && RestoreFrame.Unpack([9, 9, 9, 9, 9], 5) is null);
var side = new RestoreFrame([1], $"https://muse.ai/thread/{id}", 940, 688, 1);
Check("メイン以外のチャットの絵は残さない", !side.ForStartup && RestoreFrame.Unpack(side.Pack(), 5) is null);

// ── 起動直後のバー ── 読めなかっただけの回で、正しい位置の線を消さない
var gate = new RailSyncGate();
gate.OnSettled();
Check("描けた直後の空振りは今の姿を保つ", !gate.Judge(false, true, 900, 50));
Check("直後の間は続けて空振りしても保つ", !gate.Judge(false, true, 900, 700) && !gate.Judge(false, true, 900, 1300));
Check("読めたら当てる", gate.Judge(true, false, 900, 1900));
Check("同じ姿なら探さない", gate.ShouldScan("a") && gate.Judge(true, false, 900, 4000) && !gate.ShouldScan("a"));
Check("姿が変わったら探す", gate.ShouldScan("b"));
Check("幅が変わって列が無くなった回はすぐ従う", gate.Judge(false, true, 450, 60000));
var closing = new RailSyncGate();
closing.OnSettled(); closing.Judge(true, false, 900, 100);
Check("一覧を閉じた回は2回続けて確かめてから消す",
    !closing.Judge(true, true, 900, 60000) && closing.Judge(true, true, 900, 60600));
var watchClosing = new RailSyncGate();
watchClosing.OnSettled(); watchClosing.Judge(true, false, 900, 100);
Check("見張りと探索が揃った閉じは1回で消す",
    watchClosing.Judge(true, true, 900, 60000, confirmed: true));
Check("一覧だけ閉じたら探し直しは終わり", closing.ShouldScan("x") && closing.Judge(true, false, 900, 61000) && !closing.ShouldScan("x"));
var noRail = new RailSyncGate();
noRail.OnSettled(); noRail.ShouldScan("login");
var scans = 0;
while (scans < 100 && noRail.ShouldScan("login")) { noRail.Judge(false, false, 900, 60000); scans++; }
Check("列の無いページを探し続けない", scans == RailSyncGate.MaxRetries);
Check("姿が変われば数え直す", noRail.ShouldScan("chat"));
noRail.Judge(true, false, 900, 60000); noRail.OnSettled();
Check("読み直した後の空振りも前の姿を保つ", noRail.ShouldScan("chat") && !noRail.Judge(false, false, 900, 50));

// ── 返事の来ない読み込み ── 出し直しは1回だけ、チャットのページだけ
var slow = new SlowResponsePolicy();
// 実機の普段の返事は172〜235ms。遅いだけの回（実測8秒）まで切り捨てない
Check("見切りは普段の返事より十分長い", SlowResponsePolicy.WaitMs is >= 5000 and <= 8000);
Check("チャットのページは見張る", slow.ShouldWatch("https://muse.ai/", false)
    && slow.ShouldWatch($"https://muse.ai/thread/{id}", false));
Check("ログインの途中と外のページは出し直さない", !slow.ShouldWatch("https://muse.ai/login", false)
    && !slow.ShouldWatch("https://example.com/", false) && !slow.ShouldWatch("https://muse.ai/", true)
    && !slow.ShouldWatch(null, false));
Check("出し直しは1回だけ", slow.Take() && !slow.Take() && !slow.ShouldWatch("https://muse.ai/", false));
slow.OnSuccess();
Check("読めた後はまた1回使える", slow.ShouldWatch("https://muse.ai/", false) && slow.Take());

// 電話ボタン探索の記録。整形だけで、探索の条件はここでは見ない
var phoneLog = PhoneSearchLog.Format("right",
    """
    {"w":940,"h":800,"picked":{"label":"通話","top":14,"left":860,"w":36,"h":36,"off":false,"score":1145,"parts":"label:1000,square:40,right:105"},
     "cands":[{"label":"通話","top":14,"left":860,"w":36,"h":36,"off":false,"score":1145,"parts":"label:1000,square:40,right:105"}],
     "rejected":[{"label":"通話","top":220,"left":10,"w":36,"h":36,"off":false,"score":900,"parts":"label:1000","why":"top"}]}
    """);
Check("探索の記録は画面の大きさと押したボタンを残す",
    phoneLog[0] == "phone search side=right view=940x800 picked=通話 score=1145");
Check("探索の記録は候補の位置と点数の内訳を残す",
    phoneLog.Any(l => l.Contains("cand label=通話 top=14 left=860 w=36 h=36 off=0 score=1145")
        && l.Contains("parts=label:1000,square:40,right:105")));
Check("探索の記録は通話ボタンが外れた条件を残す",
    phoneLog.Any(l => l.Contains("reject label=通話") && l.Contains("why=top")));
Check("探索の記録は読めない結果でも落ちない",
    PhoneSearchLog.Format("left", "not-json")[0].StartsWith("phone search side=left unreadable"));
Check("通話ボタン待ちの間隔と上限", PhoneWait.IntervalMs == 250 && PhoneWait.TimeoutMs == 8000);
Check("通話ボタン待ちの経過を残す",
    PhoneWait.Scan(2, "phone disabled label=通話 n=1") == "phone wait scan=2 phone disabled label=通話 n=1"
    && PhoneWait.Enabled(3) == "phone wait enabled scan=3"
    && PhoneWait.Timeout(32) == "phone wait timeout scans=32 intervalMs=250 limitMs=8000");
var startLog = CallStartLog.Format(
    "tray-call", "dedicated", "hit", 0, "",
    12, 3, 80, 95, 110, 140, 0, 0,
    400, 520, 520, 120, "avatar-ok", 18.2, 41.0, 64000,
    CallStartLog.Tray(true, 0, "Parked"));
Check("開始の計測は入口と待ちの内訳を1行に残す",
    startLog.Contains("source=tray-call") && startLog.Contains("standby=hit")
    && startLog.Contains("showMs=12") && startLog.Contains("waitChatMs=80")
    && startLog.Contains("phoneWaitMs=0") && startLog.Contains("revealReason=avatar-ok")
    && startLog.Contains("scriptBytes=64000")
    && startLog.Contains("tray rightDedicated=1 rightW=0 leftPark=Parked"));
var stillLog = CallStartLog.Format(
    "tap", "current", "miss", 1, "miss-nav",
    0, 0, 3390, 3390, 3468, 4609, 1109, 4,
    5171, 6734, 6734, 1563, "avatar-ok", 10.1, 63.0, 53956,
    "", true, 355);
Check("開始の計測は静止画の使用と要求までの時間を残す",
    stillLog.Contains("still=1") && stillLog.Contains("stillMs=355")
    && startLog.Contains("still=0"));
// ── 通話の不変条件（手順B）──
var layout = new CallLayout();
foreach (var w in new[] { 640.0, 830.0, 831.0, 929.0, 940.0, 1411.0 })
{
    var plan = layout.Begin(w);
    Check($"幅{w:0}でも割り振りの合計は窓幅のまま",
        CallInvariants.SplitKeepsOuterWidth(w, plan));
    Check($"幅{w:0}の開始で窓の外形は入力のまま",
        CallInvariants.CallTransitionKeepsOuter(w, 873, w, 873));
    Check($"幅{w:0}の終了で窓の外形は入力のまま",
        CallInvariants.CallTransitionKeepsOuter(w, 875, w, 875));
}
Check("開始前後で外形が変わったら失敗",
    !CallInvariants.CallTransitionKeepsOuter(831, 873, 929, 875));
Check("通話のあいだの手動リサイズは開始の違反にしない",
    CallInvariants.SizeChangedBetweenCalls(929, 875, 831, 873)
    && CallInvariants.CallTransitionKeepsOuter(831, 873, 831, 873));
Check("開始の外形ログは変化が無い回も大きさを残す",
    CallMeasureLog.OuterTransition("start", "app", 831, 873, 831, 873)
        == "call window size start 831x873 source=app");
Check("開始で外形が変わったらアプリ側の変化として残す",
    CallMeasureLog.OuterTransition("start", "app", 929, 875, 831, 873)
        .Contains("changed start") && CallMeasureLog.OuterTransition("start", "app", 929, 875, 831, 873)
        .Contains("source=app"));
Check("手動リサイズとアプリの変更はログで区別する",
    CallMeasureLog.WindowSize("user", 929, 875, 831, 873, false).Contains("window size user")
    && CallMeasureLog.WindowSize("app", 600, 800, 640, 800, true).Contains("window size app"));
Check("終了ボタン探索の要約は候補数と不一致理由を残す",
    CallMeasureLog.EndSearch(1, 0, "n=2 best=180 label=Mute microphone why=below-min min=400 parts=mute:-900 marked=0")
        == "call end search poll=1 coverMs=0 n=2 best=180 label=Mute microphone why=below-min min=400 parts=mute:-900 marked=0");
Check("通知音の再生は名前と発生元を残す",
    CallMeasureLog.Chime("picked", "wake-picked", 40) == "chime play name=picked source=wake-picked vol=40"
    && CallMeasureLog.Chime("call", "wake-call", 60) == "chime play name=call source=wake-call vol=60");

// 通知音の波形。再生経路を差し替えても音の形が変わらないことを固定する。
// 長さは 60ms＋20ms の無音＋100ms、1音の回は 90ms。継ぎ目で波形が
// 跳ぶとビビリ音に聞こえるので、隣接差分は正弦波の理論上限以下にする。
{
    var csS = ChimeSamples.Build(48000, 2, 70, 880, 1320);
    Check("通知音の長さは2音で180ms", csS.Length == (int)(48000 * 0.18) * 2);
    var csSingle = ChimeSamples.Build(48000, 2, 70, 1046, 1046, single: true);
    Check("通知音の長さは1音で90ms", csSingle.Length == (int)(48000 * 0.09) * 2);
    var csPeak = 0f;
    foreach (var sv in csS) csPeak = Math.Max(csPeak, Math.Abs(sv));
    Check("通知音の振幅は上限以内で音量に比例する",
        csPeak <= ChimeSamples.PeakAmplitude && csPeak > ChimeSamples.PeakAmplitude * 0.6);
    var csSilent = true;
    foreach (var sv in ChimeSamples.Build(48000, 1, 0, 880, 1320)) csSilent &= sv == 0f;
    Check("音量0は無音", csSilent);
    var csGapOk = true;
    for (var csF = (int)(48000 * 0.06); csF < (int)(48000 * 0.08); csF++) csGapOk &= csS[csF * 2] == 0f;
    Check("2音の間は20msの無音", csGapOk);
    var csChannelsOk = true;
    for (var csI = 0; csI + 1 < csS.Length; csI += 2) csChannelsOk &= csS[csI] == csS[csI + 1];
    Check("全チャンネル同じ波形", csChannelsOk);
    var csBound = 2 * Math.PI * 1320 / 48000 * ChimeSamples.PeakAmplitude + 1e-4;
    var csJumpOk = true;
    for (var csI = 2; csI < csS.Length; csI++) csJumpOk &= Math.Abs(csS[csI] - csS[csI - 2]) <= csBound;
    Check("波形の跳びは正弦波の理論上限以下", csJumpOk);
    var csHeadTailOk = Math.Abs(csS[0]) < 1e-4 && Math.Abs(csS[^1]) < 0.01;
    Check("頭と尾はほぼゼロから始まり終わる", csHeadTailOk);
}
Check("通話の入口は同じ開始経路へ合流する",
    CallInvariants.SameStartPath("tray-call")
    && CallInvariants.SameStartPath("wake-word")
    && CallInvariants.SameStartPath("wake-command")
    && CallInvariants.SameStartPath("tap")
    && CallInvariants.SameStartPath("bar")
    && CallRouting.EntryOf("wake-word") == CallEntry.Voice
    && CallRouting.EntryOf("tray-call") == CallEntry.Button
    && CallRouting.EntryOf("tap") == CallEntry.Button);
Check("左パークのどの状態でも開始を止めない",
    new[] { "None", "Parking", "Parked", "Failed", "Returning" }
        .All(p => !CallInvariants.ParkBlocksStart(p)));
Check("セッションオフでも中継停止でも開始を止めない",
    !CallInvariants.SessionBlocksStart(false, false)
    && !CallInvariants.SessionBlocksStart(true, true));
Check("通話が終わったら左は元のページへ戻す",
    CallInvariants.ParkAfterCallDecision("Parked", false) == CallInvariants.ParkAfterCall.Return
    && CallInvariants.ParkAfterCallDecision("Parking", false) == CallInvariants.ParkAfterCall.Return);
Check("窓が隠れている回は通話終了で左を戻さない",
    CallInvariants.ParkAfterCallDecision("Parked", true) == CallInvariants.ParkAfterCall.Leave
    && CallInvariants.ParkAfterCallDecision("Failed", true) == CallInvariants.ParkAfterCall.Leave);
Check("移し損ねた回は通話終了で状態だけ畳む",
    CallInvariants.ParkAfterCallDecision("Failed", false) == CallInvariants.ParkAfterCall.ClearOnly);
Check("移していない回は通話終了でも左に触らない",
    CallInvariants.ParkAfterCallDecision("None", false) == CallInvariants.ParkAfterCall.Leave
    && CallInvariants.ParkAfterCallDecision("Returning", false) == CallInvariants.ParkAfterCall.Leave
    && CallInvariants.ParkAfterCallDecision(null, false) == CallInvariants.ParkAfterCall.Leave);
Check("開始の読み直しは描画の猶予のあと最大1回",
    !CallReadyPolicy.ShouldReload(200, 0, false)
    && CallReadyPolicy.ShouldReload(CallReadyPolicy.DrawGraceMs, 0, false)
    && !CallReadyPolicy.ShouldReload(4000, 1, false)
    && CallReadyPolicy.ShouldReload(100, 0, true)
    && !CallReadyPolicy.ShouldReload(100, 1, true));
Check("状態は待機から開始、通話、終了、待機へ戻る",
    CallPhaseMachine.Settled(CallPhaseMachine.End(CallPhaseMachine.Connected(
        CallPhaseMachine.Start(CallPhase.Standby)))) == CallPhase.Standby);
Check("読み直しがあった回は理由も残す",
    CallStartLog.Format("wake-word", "dedicated", "hit", 2, "not-drawn",
        8, 2, 13500, 13546, 13640, 15000, 1400, 5,
        15578, 17140, 17140, 1562, "avatar-ok", 20, 50, 64000)
        .Contains("reload=2 reloadWhy=not-drawn"));
Console.WriteLine(failed == 0 ? $"all {total} checks passed" : $"{failed}/{total} checks failed");
return failed == 0 ? 0 : 1;
