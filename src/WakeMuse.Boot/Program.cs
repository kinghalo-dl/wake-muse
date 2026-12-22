using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace WakeMuse.Boot;

/// <summary>
/// 差し替えの約束事。値は WakeMuse.Core の SelfUpdate と一致させる。
/// 起動役は本体より前に動く物なので、本体の部品には依存しない
/// （旧版のフォルダでも単独で動くこと）。
/// </summary>
static class SelfUpdate
{
    public const string PendingDirName = "pending";
    public const string MarkerFileName = "update.json";
    public const string AppliedArg = "--boot-applied";
    public const string HandOffArg = "--from-app";

    public static string? ParseMarkerDllHash(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var hash = doc.RootElement.TryGetProperty("dllSha256", out var v)
                && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return string.IsNullOrWhiteSpace(hash) ? null : hash.Trim();
        }
        catch { return null; }
    }

    public static bool HashMatches(string? markerHash, string? dllSha256) =>
        !string.IsNullOrWhiteSpace(markerHash)
        && !string.IsNullOrWhiteSpace(dllSha256)
        && string.Equals(markerHash.Trim(), dllSha256.Trim(),
            StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 起動役。wake-muse 本体と同じフォルダに居て、仕事は2つだけ。
/// pending に新しいビルドがあれば、本体の終了を待って差し替えて
/// から本体を起動する。無ければそのまま本体を起動する。
/// 差し替えに失敗しても、今の版で起動する（起動不能にはしない）。
/// 記録はアプリフォルダの update.log に残す。
/// </summary>
public static class Program
{
    static string AppDir = AppContext.BaseDirectory;
    static string AppExe => Path.Combine(AppDir, "wake-muse.exe");
    static string PendingDir => Path.Combine(AppDir, SelfUpdate.PendingDirName);
    static string LogPath => Path.Combine(AppDir, "update.log");

    public static int Main(string[] args)
    {
        var pass = args.Where(a => a != SelfUpdate.HandOffArg).ToArray();
        try { Run(pass); }
        catch (Exception ex)
        {
            Log("boot error: " + ex.Message);
            Launch(pass);
        }
        return 0;
    }

    static void Run(string[] pass)
    {
        CleanOld();
        var markerPath = Path.Combine(PendingDir, SelfUpdate.MarkerFileName);
        if (!File.Exists(markerPath))
        {
            // 印が無ければ差し替えは無い。本体が動いている回は
            // 二重に起動しない（本体側の単一化に任せる）
            if (!AppRunning()) Launch(pass);
            return;
        }
        var markerHash = SelfUpdate.ParseMarkerDllHash(
            File.ReadAllText(markerPath));
        var pendingDll = Path.Combine(PendingDir, "wake-muse.dll");
        if (markerHash is null || !File.Exists(pendingDll)
            || !SelfUpdate.HashMatches(markerHash, Sha256(pendingDll)))
        {
            Log("pending rejected (marker or dll hash mismatch)");
            QuarantinePending();
            if (!AppRunning()) Launch(pass);
            return;
        }
        // 本体が終わるまで待つ。手渡しで来た回は本体が終了する
        // ところで、直接起動の回は最初から居ない
        if (!WaitForExit(TimeSpan.FromSeconds(60)))
        {
            Log("app still running after 60s; leaving pending for next start");
            return;
        }
        if (Swap(markerHash))
        {
            Directory.Delete(PendingDir, recursive: true);
            Log("update applied: dll " + markerHash[..12]);
        }
        else
        {
            QuarantinePending();
        }
        Launch(pass);
    }

    /// <summary>
    /// pending の中身をアプリフォルダへ写す。先に今の wake-muse.exe /
    /// wake-muse.dll を update-backup へ控え、写した後のハッシュが
    /// 印と合わなければ控えから戻す。自分のファイル（起動役自身）は
    /// 退避してから写す（実行中でも名前の変更はできる）。
    /// </summary>
    static bool Swap(string markerHash)
    {
        var backup = Path.Combine(AppDir, "update-backup");
        try
        {
            Directory.CreateDirectory(backup);
            foreach (var name in new[] { "wake-muse.exe", "wake-muse.dll" })
            {
                var cur = Path.Combine(AppDir, name);
                if (File.Exists(cur))
                    File.Copy(cur, Path.Combine(backup, name), overwrite: true);
            }
            foreach (var src in Directory.EnumerateFiles(
                PendingDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(PendingDir, src);
                if (rel == SelfUpdate.MarkerFileName) continue;
                var dst = Path.Combine(AppDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                CopyOver(src, dst);
            }
            var installed = Path.Combine(AppDir, "wake-muse.dll");
            if (!SelfUpdate.HashMatches(markerHash, Sha256(installed)))
            {
                Log("installed dll hash mismatch; restoring backup");
                foreach (var name in new[] { "wake-muse.exe", "wake-muse.dll" })
                {
                    var bak = Path.Combine(backup, name);
                    if (File.Exists(bak))
                        CopyOver(bak, Path.Combine(AppDir, name));
                }
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log("swap failed: " + ex.Message);
            return false;
        }
    }

    static void CopyOver(string src, string dst)
    {
        try { File.Copy(src, dst, overwrite: true); }
        catch (IOException)
        {
            // 実行中で掴まれているファイルは、退避してから写す
            var old = dst + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(dst, old);
            File.Copy(src, dst, overwrite: true);
        }
    }

    static void QuarantinePending()
    {
        try
        {
            var dst = Path.Combine(AppDir,
                "pending-failed-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.Move(PendingDir, dst);
            Log("pending quarantined -> " + Path.GetFileName(dst));
        }
        catch (Exception ex) { Log("quarantine failed: " + ex.Message); }
    }

    static void CleanOld()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(AppDir, "*.old"))
            {
                try { File.Delete(f); } catch { /* 次の回で消す */ }
            }
        }
        catch { }
    }

    static bool AppRunning() => FindApp() is not null;

    static Process? FindApp()
    {
        foreach (var p in Process.GetProcessesByName("wake-muse"))
        {
            try
            {
                if (string.Equals(p.MainModule?.FileName, AppExe,
                    StringComparison.OrdinalIgnoreCase)) return p;
            }
            catch { /* 他人のプロセスは数えない */ }
            p.Dispose();
        }
        return null;
    }

    static bool WaitForExit(TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < limit)
        {
            if (!AppRunning()) return true;
            Thread.Sleep(250);
        }
        return !AppRunning();
    }

    static void Launch(string[] pass)
    {
        if (!File.Exists(AppExe)) { Log("app exe missing"); return; }
        var args = pass.Concat(new[] { SelfUpdate.AppliedArg })
            .Select(a => "\"" + a.Replace("\"", "\\\"") + "\"");
        Process.Start(new ProcessStartInfo
        {
            FileName = AppExe,
            Arguments = string.Join(" ", args),
            WorkingDirectory = AppDir,
            UseShellExecute = false,
        });
    }

    static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    static void Log(string msg)
    {
        try
        {
            File.AppendAllText(LogPath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}\n");
        }
        catch { }
    }
}
