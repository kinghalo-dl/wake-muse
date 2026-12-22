using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WakeMuse.Core;

namespace WakeMuse.Services;

public static class AppPaths
{
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wake-muse");
    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string LogFile => Path.Combine(Root, "wake-muse.log");
    public static string DefinitionsCache => Path.Combine(Root, "ui-definitions.json");
    public static string StartupFrame => Path.Combine(Root, "startup-frame.bin");
    public static string WebViewData => Path.Combine(Root, "WebView2");
}

public static class Log
{
    static readonly object Lock = new();
    static DateTime _housekeepingUtc = DateTime.MinValue;
    public static void Write(string message)
    {
        try
        {
            lock (Lock)
            {
                // 置き場の確認と大きさの確認は間引く。どちらも1行ごとに
                // やり直す意味は無く、初回は MinValue なので必ず通る。
                // 追記そのものは毎回で、開いたままのストリームは持たない。
                // 終了や落ちた回に書きかけを抱えるより、1行ごとの追記の
                // 方がこの量では安くて確実だ。間引きの間に置き場を消された
                // 回は下の catch が印を戻すので、次の1行で作り直す
                if (DateTime.UtcNow >= _housekeepingUtc)
                {
                    _housekeepingUtc = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                    Directory.CreateDirectory(AppPaths.Root);
                    if (File.Exists(AppPaths.LogFile) && new FileInfo(AppPaths.LogFile).Length > 2_000_000)
                        File.Move(AppPaths.LogFile, AppPaths.LogFile + ".1", overwrite: true);
                }
                File.AppendAllText(AppPaths.LogFile,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch { _housekeepingUtc = DateTime.MinValue; /* ログで落とさない */ }
    }
}

public sealed class SettingsStore
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public AppSettings Settings { get; private set; } = new();
    public event Action? Changed;

    public void Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                Settings = JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(AppPaths.SettingsFile), Json) ?? new();
        }
        catch (Exception ex) { Log.Write("settings load failed, using defaults: " + ex.Message); Settings = new(); }
    }
    public void Save(bool notify = true)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            Settings.Normalize();
            var tmp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, Json));
            File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex) { Log.Write("settings save failed: " + ex.Message); }
        if (notify) Changed?.Invoke();
    }

    // 接続パスワードは DPAPI（このユーザーだけ）で包む。平文は保存しない。
    public void SetBridgePassword(string password) =>
        Settings.BridgePasswordProtected = string.IsNullOrEmpty(password) ? ""
            : Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));
    public string BridgePassword()
    {
        try
        {
            return string.IsNullOrEmpty(Settings.BridgePasswordProtected) ? ""
                : Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(Settings.BridgePasswordProtected), null,
                    DataProtectionScope.CurrentUser));
        }
        catch { return ""; }
    }
}

/// <summary>
/// ボタンの探し方（データだけのJSON）。起動時に GitHub から取り、スキーマ検証を
/// 通ったものだけ使う。失敗したら前回のキャッシュ、それも無ければ同梱値。
/// 採点の計算・門・CSS・合言葉はアプリ側にあり、定義では差し替えられない。
/// </summary>
public sealed class DefinitionsService
{
    public string Json { get; private set; } = "{}";
    public string Version { get; private set; } = "?";
    public string Source { get; private set; } = "同梱";

    public string ThreadTemplate => Template("thread", "https://muse.ai/thread/{chat_id}");
    public string HomeUrl => Template("home", "https://muse.ai/");
    string Template(string name, string fallback)
    {
        try
        {
            using var d = JsonDocument.Parse(Json);
            var t = d.RootElement.GetProperty("urlTemplates").GetProperty(name).GetString();
            return string.IsNullOrWhiteSpace(t) ? fallback : t;
        }
        catch { return fallback; }
    }

    public void LoadLocal()
    {
        if (TryUse(ReadFile(AppPaths.DefinitionsCache), "キャッシュ")) return;
        TryUse(Embedded(), "同梱");
    }

    public async Task RefreshAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https")
        { Log.Write("definitions: URL が https ではないので取得しない"); return; }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("wake-muse/0.1");
            var text = await http.GetStringAsync(u);
            if (text.Length > 200_000) { Log.Write("definitions: 大きすぎるので捨てる"); return; }
            if (TryUse(text, "GitHub"))
            {
                Directory.CreateDirectory(AppPaths.Root);
                await File.WriteAllTextAsync(AppPaths.DefinitionsCache, text);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"definitions: 取得に失敗（{Source}の {Version} を使い続ける）: {ex.Message}");
        }
    }

    bool TryUse(string? json, string source)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        if (!DefinitionsValidator.TryValidate(json, out var version, out var error))
        { Log.Write($"definitions: {source} は検証を通らないので使わない: {error}"); return false; }
        Json = json; Version = version; Source = source;
        Log.Write($"definitions: {version}（{source}）");
        return true;
    }
    static string? ReadFile(string path) { try { return File.Exists(path) ? File.ReadAllText(path) : null; } catch { return null; } }
    static string? Embedded()
    {
        using var s = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("WakeMuse.ui-definitions.json");
        if (s is null) return null;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
