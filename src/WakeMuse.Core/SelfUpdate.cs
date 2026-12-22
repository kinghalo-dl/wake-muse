using System.Text.Json;

namespace WakeMuse.Core;

/// <summary>
/// 起動時の自己差し替え（2026-12-22）。前の形は外部の見張り
/// （swap.ps1）が「プロセスが居ない瞬間」をポーリングで見る形で、
/// 速い再起動を見逃した。置き場所はアプリフォルダの pending 1か所
/// だけに統一し、流れは次のとおり。
///
/// 1. 配る側は新しいビルドを pending へ置き、update.json に
///    wake-muse.dll の SHA-256 を書く
/// 2. 本体は起動の最初に pending を見たら、起動役
///    （wake-muse-boot.exe）へ渡して終わる
/// 3. 起動役は本体の終了を待って pending の中身をアプリフォルダへ
///    写し、写した DLL のハッシュが印と一致したら pending を消して
///    本体を起動する。失敗したら pending を退避して今の版で起動する
///
/// 起動役が本体を起動する回は AppliedArg を付けるので、本体は
/// 二度手渡ししない。再起動の速さには依存しない（次に起動する
/// ときには必ず新しい版になる）。
/// </summary>
public static class SelfUpdate
{
    public const string PendingDirName = "pending";
    public const string MarkerFileName = "update.json";
    public const string BootExeName = "wake-muse-boot.exe";
    public const string AppliedArg = "--boot-applied";
    public const string HandOffArg = "--from-app";

    public sealed record Marker(string DllSha256);

    public static string SerializeMarker(Marker marker) =>
        JsonSerializer.Serialize(new Dictionary<string, string>
        { ["dllSha256"] = marker.DllSha256 });

    public static Marker? ParseMarker(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var hash = doc.RootElement.TryGetProperty("dllSha256", out var v)
                && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return string.IsNullOrWhiteSpace(hash) ? null : new Marker(hash.Trim());
        }
        catch { return null; }
    }

    /// <summary>印のハッシュと DLL のハッシュが一致するか（大文字小文字は不問）。</summary>
    public static bool HashMatches(Marker? marker, string? dllSha256) =>
        marker is not null && !string.IsNullOrWhiteSpace(dllSha256)
        && string.Equals(marker.DllSha256.Trim(), dllSha256.Trim(),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 本体が起動役へ手渡すべきか。pending の印があり、起動役が
    /// 居て、まだ起動役から起動された回でないときだけ。
    /// </summary>
    public static bool ShouldHandOff(bool markerExists, bool bootExists,
        IEnumerable<string> args) =>
        markerExists && bootExists && !args.Contains(AppliedArg);
}
