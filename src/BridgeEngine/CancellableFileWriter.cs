namespace WakeMuse.BridgeEngine;

/// <summary>
/// 取り消しに耐えるファイル配送。
///
/// 宛先へ直接は書かない。同じフォルダの一時ファイルへ書き切ってから、
/// TryCommit の中で名前を変更する。期限や緊急停止が先なら名前変更は起きず、
/// 一時ファイルも消えるので、宛先は元のまま残る。名前変更が先なら
/// その一瞬が終わるまで取り消しが待つ。どちらの順でも、半端なファイルや
/// 「止めたはずなのに書き終えていた」は生まれない。
/// </summary>
public static class CancellableFileWriter
{
    public static async Task<long> WriteAsync(WorkContext context, string path,
        Stream source, int chunkSize = 81920)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = full + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        long total = 0;
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, chunkSize, useAsync: true))
            {
                var buffer = new byte[chunkSize];
                while (true)
                {
                    context.ThrowIfCancelled();
                    var read = await source.ReadAsync(buffer.AsMemory(), context.Token)
                        .ConfigureAwait(false);
                    if (read == 0) break;
                    await file.WriteAsync(buffer.AsMemory(0, read), context.Token)
                        .ConfigureAwait(false);
                    total += read;
                }
                await file.FlushAsync(context.Token).ConfigureAwait(false);
            }

            // ここが確定点。取り消しと直列化されているので、どちらが先かが決め切れる
            if (!context.TryCommit(() => File.Move(temp, full, overwrite: true)))
                throw new OperationCanceledException(context.Token);
            context.LogLine($"保存しました: {full} ({total} bytes)");
            return total;
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    public static Task<long> WriteAsync(WorkContext context, string path, byte[] bytes) =>
        WriteAsync(context, path, new MemoryStream(bytes, writable: false));
}
