using System.Text.Json;
using System.Text.RegularExpressions;

namespace WakeMuse.Core;

/// <summary>
/// PC操作の土台と管理者モードの有無（2026-12-19 決定、2026-12-22 簡素化）。
///
/// 「機能はプレーンでなんでもできる、制限はプロンプト側」が方針で、
/// 見るだけ／作業場所の中だけ、といった弱い権限は捨てた。やらない方が
/// いいことの判断は、状況を持っている Muse 側のプロンプトが担う。
/// 設定の表に出るのは「管理者モード」のオンオフだけで、レベルの
/// 数字は保存値と機械向けの受け渡しの中だけに残る互換の表現。
/// </summary>
public enum PermissionLevel
{
    Full = 2,   // ファイル読み書き、シェル、合成入力、撮影、動詞全部
    Admin = 3,  // そこに管理者モード。常時管理者ではなく、そのつど開始し、再起動で通常権限
}

public sealed class AppSettings
{
    public bool WakeEnabled { get; set; } = true;
    public bool Muted { get; set; }
    public string WakePhrase { get; set; } = "ミューズ";
    public double WakeConfidence { get; set; } = 0.45;
    public string MicDeviceId { get; set; } = "";
    public string Hotkey { get; set; } = "Ctrl+Alt+M";
    public int PermissionLevelValue { get; set; } = 2;
    /// <summary>
    /// PC操作の有効・無効。2026-12-22 にセッションへ統合され、今は
    /// セッションの開閉と連動する鏡（開くと true、閉じると false、
    /// 起動時は常に false から始まる）。独立したスイッチは無い。
    /// null は旧設定（レベル0〜4）からの移行前。
    /// </summary>
    public bool? PcControlEnabled { get; set; }
    /// <summary>合言葉のあとの続きをそのまま聞く（通話で聞かせる）。切ると文字送信。</summary>
    public bool VoiceCommandUseCall { get; set; } = true;
    /// <summary>互換のためだけに残す旧キー（2026-12-22 設定項目は廃止）。
    /// 通話を終わらせる判断は Muse 側が call.end の道具で行い、
    /// アプリ側でこの値を読む場所は無い。</summary>
    public bool HangUpAfterCommand { get; set; } = true;
    public bool VoiceCommandEnabled { get; set; } = true;
    public int VoiceCommandContinuationWaitMs { get; set; } = 1500;
    public double VoiceCommandMaxSpeed { get; set; } = 2.0;
    public bool VoiceChimeEnabled { get; set; } = true;
    public int VoiceChimeVolumePercent { get; set; } = 70;
    /// <summary>互換のためだけに残す旧キー（2026-12-22 設定項目は廃止）。
    /// 状態（前面の題名を含む）は常に送る形に固定した。</summary>
    public bool VoiceContextEnabled { get; set; } = true;
    public bool VoiceContextComposer { get; set; } = true;
    /// <summary>通話中の実マイクの持ち上げ。離れた声のため。</summary>
    public int CallMicGainPercent { get; set; } = 250;
    /// <summary>返事の音量。システム音量とは別。</summary>
    public int CallReplyVolumePercent { get; set; } = 180;
    /// <summary>天気の地点。空なら台帳が args で渡した地点を覚えるまで取らない。</summary>
    public string WeatherPlace { get; set; } = "";
    public double? WeatherLatitude { get; set; }
    public double? WeatherLongitude { get; set; }
    public bool HideAfterCall { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool FirstRunDone { get; set; }
    public string CallChatId { get; set; } = "";
    public string CallChatTitle { get; set; } = "";
    public string BridgeUrl { get; set; } = "";
    public string BridgeEmail { get; set; } = "";
    /// <summary>DPAPIで包んだ接続パスワード（Base64）。平文では保存しない。</summary>
    public string BridgePasswordProtected { get; set; } = "";
    /// <summary>
    /// 中継（PocketBase）をアプリと一緒に起動・終了するか。既定はオン。
    /// PCを常時つけていない人が普通で、サービスの登録や自動起動の設定を
    /// 利用者にさせないため。常時起動で自分で管理したい人だけオフにする。
    /// </summary>
    public bool ManageRelayWithApp { get; set; } = true;
    /// <summary>Funnelの公開もアプリの寿命に合わせるか（起動で公開、終了で閉じる）。</summary>
    public bool ManageFunnelWithApp { get; set; } = true;
    /// <summary>pocketbase.exe の場所。データは同じフォルダの pb_data、ポートは中継URLから読む。</summary>
    public string PocketBaseExePath { get; set; } = "";
    /// <summary>tailscale.exe の場所。空なら自動で探す。</summary>
    public string TailscaleExePath { get; set; } = "";
    /// <summary>Funnelで公開されたURL（アプリが覚えたもの）。Muse側が使うのはこちら。</summary>
    public string FunnelUrl { get; set; } = "";
    /// <summary>Funnelの公開ポート。使えるのは 443／8443／10000。</summary>
    public int FunnelHttpsPort { get; set; } = 443;
    public string DefinitionsUrl { get; set; } =
        "https://raw.githubusercontent.com/kinghalo-dl/wake-muse/main/definitions/ui-definitions.json";
    // 未保存は null。double.NaN を既定にすると System.Text.Json が書けず、
    // 窓を一度隠すまで設定の保存そのものが全部落ちる（2026-12-18 実機で踏んだ）。
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    // モックv3（2026-12-20）の 940×800。既定の姿はチャットを開いた
    // 状態そのもので、普段はチャット全幅、通話中は左ミューズ・右チャット
    public double WindowWidth { get; set; } = CallLayout.DefaultWidth;
    // 高さはモックA案の 800 のまま。デッキに声の帯が入った分、チャットを潰さない高さ
    public double WindowHeight { get; set; } = 800;
    /// <summary>
    /// 940 幅への移行が済んだ印。無い回だけ初回に広げて画面内へ寄せ、
    /// その後は本人の大きさを尊重する（毎回広げ直さない）。
    /// </summary>
    public bool WideLayoutMigrated { get; set; }

    /// <summary>ページの左の列と一覧の線の、前回読めた姿。起動直後は
    /// ページがまだ描けていないので、位置が分かるまで待つとバーが
    /// 描き直される。前回の値を最初から置けば描き直しは起きない。
    /// ページ側が変われば次の読み取りで上書きされる。</summary>
    public double RailX { get; set; }
    public double RailW { get; set; }
    public string RailColor { get; set; } = "";
    public double ListX { get; set; }
    public double ListW { get; set; }
    public string ListColor { get; set; } = "";
    public double RailIconCx { get; set; }
    public double RailIconSize { get; set; }

    /// <summary>ページの背景色の前回読めた値（#RRGGBB）。起動直後と
    /// 最小化からの復帰直後はページがまだ描けておらず、色を読める
    /// 前に下地と覆いの色が要る。前回の値を最初から使えば、炭色の
    /// 既定や昔の背景が見える瞬間が無くなる。</summary>
    public string PageColorHex { get; set; } = "";

    /// <summary>
    /// 下部バーの色の上書き（2026-12-22 作者）。色の釣り合いはこちらで
    /// 詰めず、使い手が RGB で変えられる形にした。テーマ分けはしない
    /// （テーマは使い手が選ぶ物ではないため）。キーは BarColorCatalog
    /// の目録で、欠けたキーは既定の色。既定は今の色のままで、辞書が
    /// 空なら見た目は今までと変わらない。
    /// </summary>
    public Dictionary<string, string> BarColors { get; set; } = new();
    /// <summary>テーマ別だった頃の旧置き場。読み取り専用で残し、
    /// BarColorCatalog.MigrateLegacy が今のテーマの分を BarColors へ
    /// 写して空にする。移行が済めば常に空。</summary>
    public Dictionary<string, string> BarColorsDark { get; set; } = new();
    public Dictionary<string, string> BarColorsLight { get; set; } = new();

    /// <summary>
    /// 「触ってよい範囲」（ホワイトリスト）。既定はオフで、既存設定に
    /// この項目が無ければオフのまま読める。今まで制限なしで使っていた
    /// 人が、更新で勝手に制限されることは無い。入れたい人が入れる
    /// つまみで、オンのときだけ書いてないものを全部断る。判定は
    /// BridgeEngine の AccessScope が実行の直前に1か所で行う。
    /// </summary>
    public bool AccessScopeEnabled { get; set; }
    /// <summary>ファイルの読み書きとシェルの作業場所としてよいフォルダ。</summary>
    public List<string> AccessFolders { get; set; } = new();
    /// <summary>入力と撮影の相手、開いてよいアプリ。プロセス名・実行ファイル・題名。</summary>
    public List<string> AccessApps { get; set; } = new();
    /// <summary>
    /// 許可するシェルコマンドの頭（"git status" のような複数語も可）。
    /// 空なら範囲がオンの間シェルは止まる。任意のシェルが通ると
    /// フォルダの制限が見かけだけになるためで、設定画面でも
    /// シェルはこの一覧に書いた分だけ、という作りにしてある。
    /// </summary>
    public List<string> AccessShellCommands { get; set; } = new();
    /// <summary>動詞のカテゴリ。日常の操作なので既定は全部オン。</summary>
    public bool AccessVerbMedia { get; set; } = true;
    public bool AccessVerbVolume { get; set; } = true;
    public bool AccessVerbWeather { get; set; } = true;
    public bool AccessVerbStatus { get; set; } = true;
    public bool AccessVerbVoice { get; set; } = true;

    /// <summary>保存前の掃除。非有限の数値が1つでもあるとJSON全体が書けない。</summary>
    public void Normalize()
    {
        if (WindowLeft is { } l && !double.IsFinite(l)) WindowLeft = null;
        if (WindowTop is { } t && !double.IsFinite(t)) WindowTop = null;
        if (!double.IsFinite(WindowWidth)) WindowWidth = CallLayout.DefaultWidth;
        if (!double.IsFinite(WindowHeight)) WindowHeight = 800;
        if (!double.IsFinite(WakeConfidence)) WakeConfidence = 0.5;
        WakeConfidence = Math.Clamp(WakeConfidence, 0.2, 0.9);
        // 旧レベル（0オフ/1見るだけ/2作業場所/3フル/4管理者）からの移行。
        // 0と1は「PC操作オフ＋レベル2」、2と3は2、4は3。弱い権限を
        // 選んでいた人のPCを、移行で勝手に全開にはしない。
        if (PcControlEnabled is null)
        {
            PcControlEnabled = PermissionLevelValue >= 2;
            PermissionLevelValue = PermissionLevelValue >= 4 ? 3 : 2;
        }
        if (PermissionLevelValue is not (2 or 3)) PermissionLevelValue = 2;
        VoiceCommandContinuationWaitMs = Math.Clamp(VoiceCommandContinuationWaitMs, 300, 4000);
        CallReplyVolumePercent = Math.Clamp(CallReplyVolumePercent, 50, 400);
        CallMicGainPercent = Math.Clamp(CallMicGainPercent, 50, 600);
        // 一覧の実体は差し替えない。設定画面は開いた時点の一覧を掴んで
        // 追加・削除するので、保存のたびに別の一覧へ取り替えると、
        // その後の編集が保存済みの設定へ届かなくなる
        AccessFolders ??= new();
        AccessApps ??= new();
        AccessShellCommands ??= new();
        KeepClean(AccessFolders);
        KeepClean(AccessApps);
        KeepClean(AccessShellCommands);
        BarColors = BarColorCatalog.Clean(BarColors);
        BarColorsDark = BarColorCatalog.Clean(BarColorsDark);
        BarColorsLight = BarColorCatalog.Clean(BarColorsLight);
    }

    static void KeepClean(List<string> items)
    {
        var cleaned = CleanList(items);
        items.Clear();
        items.AddRange(cleaned);
    }

    static List<string> CleanList(List<string>? items) =>
        (items ?? new List<string>())
        .Select(i => (i ?? "").Trim())
        .Where(i => i.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public bool PcOn => PcControlEnabled ?? PermissionLevelValue >= 2;

    public PermissionLevel Level =>
        PermissionLevelValue == 3 ? PermissionLevel.Admin : PermissionLevel.Full;
}

/// <summary>
/// 命令の門。残してあるのは「知らない kind をシェルとして走らせない」と
/// 「管理者モードでないときの elevate」の2つだけだ。作業場所の範囲も
/// 電源系の遮断も承認も、ここには無い。制限はプロンプト側に置く方針で、
/// アプリが状況判断を焼き込むと、本人が頼んだことまで断る形になるためだ。
/// PC操作トグルがオフのときは、そもそも中継が止まっていて命令が届かない。
/// </summary>
public static class PermissionGate
{
    public static readonly string[] KnownKinds = { "shell", "capture", "input", "uia", "file", "verb" };

    /// <returns>断る理由。通してよければ null。</returns>
    public static string? Check(string kind, bool elevate, bool adminMode)
    {
        kind = (kind ?? "").Trim().ToLowerInvariant();
        if (!KnownKinds.Contains(kind))
            return $"知らない kind です: {kind}（shell / capture / input / uia / file / verb）。"
                   + "状態確認や緊急停止は muse_emergency へ置いてください";
        if (elevate && !adminMode)
            return "管理者権限の実行は管理者モード中だけです。"
                   + "設定でレベル3にして、アプリの表のトグルからそのつど始めてください";
        return null;
    }
}

/// <summary>
/// ホットキーの文字列の検証。登録側（Program.cs の RegisterHotkey）が実際に
/// 解釈できる形だけを通す: 修飾キー（Ctrl／Alt／Shift／Win）が1つ以上と、
/// 本体のキーが1つ（1文字か F1〜F24）。これを通らない文字列は登録が
/// 黙って失敗して効かなくなるので、設定の側で受け付けない。
/// </summary>
public static class HotkeyText
{
    static readonly string[] Modifiers = { "ctrl", "control", "alt", "shift", "win" };

    public static bool IsValid(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return false;
        var mods = 0; var keys = 0;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries))
        {
            if (part.Length == 0) return false;
            if (Modifiers.Contains(part.ToLowerInvariant())) { mods++; continue; }
            keys++;
            if (part.Length == 1) continue;
            if (part.StartsWith('F') && int.TryParse(part[1..], out var f) && f is >= 1 and <= 24) continue;
            return false;
        }
        return mods >= 1 && keys == 1;
    }
}

public static class ChatUrl
{
    static readonly Regex Uuid = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");

    /// <summary>「このチャットを通話用にする」用。muse.ai のURLからIDを取る。</summary>
    public static string? ExtractChatId(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        if (u.Scheme != "https" || !u.Host.Equals("muse.ai", StringComparison.OrdinalIgnoreCase))
            return null;
        var m = Uuid.Match(u.AbsolutePath);
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    /// <summary>スレッドIDを持たない唯一のチャットの印。IDの無さ自体が
    /// メインチャットの特定になる（2026-12-22 作者指摘）。ただしルートは
    /// ログイン画面や読み込み途中でも同じURLなので、呼び側は入力欄が
    /// 読めたことと合わせて判定すること。</summary>
    public const string MainChat = "main";

    public static bool IsMainChatUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Scheme == "https"
        && u.Host.Equals("muse.ai", StringComparison.OrdinalIgnoreCase)
        && u.AbsolutePath is "/" or "";

    /// <summary>チャットのID（または MainChat）がこのURLのものか。</summary>
    public static bool MatchesChat(string? url, string? chatId) =>
        chatId == MainChat ? IsMainChatUrl(url)
        : !string.IsNullOrEmpty(chatId)
          && (url ?? "").Contains(chatId, StringComparison.OrdinalIgnoreCase);

    /// <summary>URLから戻る先の印。スレッドはID、ルートは MainChat。</summary>
    public static string? ChatMark(string? url) =>
        ExtractChatId(url) ?? (IsMainChatUrl(url) ? MainChat : null);

    public static bool IsMuseUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Scheme == "https"
        && (u.Host.Equals("muse.ai", StringComparison.OrdinalIgnoreCase)
            || u.Host.EndsWith(".muse.ai", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 既定のブラウザへ渡すリンクか。muse.ai のチャットから外のサイトへ
    /// 出るときだけ true。ログインの途中（転送、ログイン用のページ、
    /// そこから先の遷移）を外へ出すとログインが完了しないので中に残す。
    /// </summary>
    public static bool OpensInBrowser(string? target, string? from, bool newWindow, bool redirected)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var u)
            || u.Scheme is not ("http" or "https")) return false;
        if (IsMuseUrl(target) || IsLoginPage(u) || redirected) return false;
        return newWindow || Uri.TryCreate(from, UriKind.Absolute, out var f)
            && f.Host.Equals("muse.ai", StringComparison.OrdinalIgnoreCase);
    }

    // Facebook と Instagram は普通のリンク先にもなるので、ログイン用の道だけを見る
    static bool IsLoginPage(Uri u)
    {
        if (u.Scheme != "https") return false;
        var host = u.Host.ToLowerInvariant();
        if (host is "auth.meta.com" or "accounts.meta.com" or "accounts.google.com" or "appleid.apple.com")
            return true;
        return host is "www.facebook.com" or "m.facebook.com" or "facebook.com"
                or "www.instagram.com" or "instagram.com"
            && Regex.IsMatch(u.AbsolutePath, @"^/(aymh|login|oidc|oauth|accounts/login|(v[\d.]+/)?dialog/oauth)(/|\.php|$)",
                RegexOptions.IgnoreCase);
    }

    public static string BuildThreadUrl(string template, string chatId) =>
        template.Replace("{chat_id}", Uri.EscapeDataString(chatId), StringComparison.OrdinalIgnoreCase)
                .Replace("{id}", Uri.EscapeDataString(chatId), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 通話用チャットの名前の整形と設定画面の1行表示。名前の候補は画面側のJSが
/// 確からしい順に並べて渡し（IDを含むリンクの文字が先、ページ題名が後）、
/// どれを名前として採るかはここで決める。IDだけ保存されていた旧設定では
/// 名前が空なので、短縮IDと「設定し直すと名前が出る」ことまで1行に入れる。
/// </summary>
public static class CallChatText
{
    // ページ題名の後ろに付く製品名。チャット名自体がこれらで終わる回は
    // 区切り記号まで含めて一致したときだけ落とす。
    static readonly Regex ProductSuffix = new(
        @"\s*[|·・\-–—]\s*(Muse|muse\.ai)\s*$", RegexOptions.IgnoreCase);
    static readonly string[] Generic = { "Muse", "muse.ai", "チャット", "Chats", "Chat", "ホーム", "Home" };

    /// <returns>名前として使える形。空・製品名だけ・URL・長すぎるものは ""。</returns>
    public static string CleanTitle(string? raw)
    {
        var t = Regex.Replace(raw ?? "", @"\s+", " ").Trim();
        t = ProductSuffix.Replace(t, "").Trim();
        if (t.Length == 0 || t.Length > 200) return "";
        if (Generic.Any(g => t.Equals(g, StringComparison.OrdinalIgnoreCase))) return "";
        if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "";
        return t;
    }

    /// <summary>候補を渡された順に見て、最初に名前として通ったものを採る。</summary>
    public static string PickTitle(IEnumerable<string?> candidates)
    {
        foreach (var c in candidates)
            if (CleanTitle(c) is { Length: > 0 } t) return t;
        return "";
    }

    public static string ShortId(string? chatId)
    {
        var id = (chatId ?? "").Trim();
        return id.Length > 8 ? id[..8] : id;
    }

    /// <summary>設定画面の1行。同名のチャットと取り違えないよう短縮IDも添える。</summary>
    public static string Describe(string? chatId, string? title)
    {
        var id = (chatId ?? "").Trim();
        if (id.Length == 0) return "通話用チャット: 未設定";
        var t = CleanTitle(title);
        return t.Length > 0
            ? $"通話用チャット: {t}（{ShortId(id)}）"
            : $"通話用チャット: {ShortId(id)}…（設定し直すと名前が出ます）";
    }
}

/// <summary>
/// 外部定義JSON（データだけ）のスキーマ検証。コードやCSSやURLのホスト変更は
/// 受け付けない。通らなければ呼び出し側が前回値か同梱値を使う。
/// </summary>
public static class DefinitionsValidator
{
    public const int SupportedSchema = 1;

    public static bool TryValidate(string json, out string version, out string error)
    {
        version = ""; error = "";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (Exception ex) { error = "JSONとして読めません: " + ex.Message; return false; }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) { error = "ルートがオブジェクトではありません"; return false; }
            if (!r.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out var sv) || sv != SupportedSchema)
            { error = $"schema が {SupportedSchema} ではありません"; return false; }
            if (!r.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(v.GetString()))
            { error = "version がありません"; return false; }
            version = v.GetString()!;

            foreach (var section in new[] { "urlTemplates", "vocabulary", "selectors",
                         "svgSignatures", "dimensions", "weights", "thresholds" })
                if (!r.TryGetProperty(section, out var s) || s.ValueKind != JsonValueKind.Object)
                { error = $"{section} がありません"; return false; }

            // URLの型は muse.ai の https だけ。定義の差し替えで行き先を変えさせない。
            foreach (var p in r.GetProperty("urlTemplates").EnumerateObject())
            {
                var t = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : "";
                var probe = t.Replace("{chat_id}", "x").Replace("{id}", "x");
                if (!ChatUrl.IsMuseUrl(probe)) { error = $"urlTemplates.{p.Name} が muse.ai の https ではありません"; return false; }
            }
            // 語彙は正規表現として通る文字列だけ、長さも絞る。
            foreach (var p in r.GetProperty("vocabulary").EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) { error = $"vocabulary.{p.Name} が文字列ではありません"; return false; }
                var s = p.Value.GetString() ?? "";
                if (s.Length is 0 or > 500) { error = $"vocabulary.{p.Name} の長さが不正です"; return false; }
                try { _ = new Regex(s); } catch { error = $"vocabulary.{p.Name} が正規表現として不正です"; return false; }
            }
            foreach (var name in new[] { "dimensions", "weights", "thresholds" })
                foreach (var p in r.GetProperty(name).EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetDouble(out var d)
                        || double.IsNaN(d) || double.IsInfinity(d) || Math.Abs(d) > 100000)
                    { error = $"{name}.{p.Name} が妥当な数値ではありません"; return false; }
                }
            foreach (var name in new[] { "selectors", "svgSignatures" })
                foreach (var p in r.GetProperty(name).EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String)
                    {
                        if ((p.Value.GetString() ?? "").Length > 500) { error = $"{name}.{p.Name} が長すぎます"; return false; }
                    }
                    else if (p.Value.ValueKind == JsonValueKind.Array)
                    {
                        if (p.Value.GetArrayLength() > 32 || p.Value.EnumerateArray().Any(e =>
                                e.ValueKind != JsonValueKind.String || (e.GetString() ?? "").Length > 500))
                        { error = $"{name}.{p.Name} が不正です"; return false; }
                    }
                    else { error = $"{name}.{p.Name} が不正です"; return false; }
                }
            return true;
        }
    }
}

/// <summary>
/// 中継の寿命管理のうち、判定だけの部分。プロセスの起動・終了や
/// tailscale の呼び出しはアプリ側にあり、ここは単体テストで固める。
/// </summary>
public static class RelayLogic
{
    /// <summary>Funnelへ出すのはAPIだけ。管理画面（/_/）はインターネットに出さない。</summary>
    public const string FunnelPath = "/api";

    /// <summary>
    /// アプリが面倒を見るローカルのポート。中継URLが 127.0.0.1／localhost の
    /// ときだけそのポートを返し、外のサーバーを指していたら null
    /// （他所で動いている中継を勝手に起こしたり落としたりしない）。
    /// </summary>
    public static int? LocalPort(string? bridgeUrl)
    {
        if (!Uri.TryCreate((bridgeUrl ?? "").Trim(), UriKind.Absolute, out var u)) return null;
        if (u.Scheme is not ("http" or "https")) return null;
        if (u.Host is not ("127.0.0.1" or "localhost" or "::1" or "[::1]")) return null;
        return u.IsDefaultPort ? (u.Scheme == "https" ? 443 : 80) : u.Port;
    }

    public static bool IsValidFunnelPort(int port) => port is 443 or 8443 or 10000;

    /// <summary>落ちた中継を起こし直す間隔。連打しないよう広げて、60秒で頭打ち。</summary>
    public static TimeSpan RestartDelay(int attempt) => TimeSpan.FromSeconds(
        attempt switch { <= 0 => 0, 1 => 2, 2 => 5, 3 => 15, 4 => 30, _ => 60 });

    /// <summary>
    /// tailscale funnel status の出力に、自分の公開（このポートの /api）が
    /// 含まれているか。JSONでも人間向け表示でも、転送先の表記は
    /// 127.0.0.1:PORT か localhost:PORT で出る。
    /// </summary>
    public static bool FunnelStatusHasOurRoute(string? statusOutput, int localPort)
    {
        if (string.IsNullOrWhiteSpace(statusOutput)) return false;
        var t = statusOutput;
        return (t.Contains($"127.0.0.1:{localPort}", StringComparison.Ordinal)
                || t.Contains($"localhost:{localPort}", StringComparison.OrdinalIgnoreCase))
               && t.Contains(FunnelPath, StringComparison.Ordinal);
    }

    static readonly Regex TsNet = new(@"https://[A-Za-z0-9.-]+\.ts\.net(?::\d+)?");

    /// <summary>tailscale の出力から公開URL（https://…ts.net）を1つ取る。</summary>
    public static string? ExtractFunnelUrl(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var m = TsNet.Match(output);
        return m.Success ? m.Value : null;
    }
}
