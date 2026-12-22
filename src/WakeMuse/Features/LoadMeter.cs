using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 起動から30秒と、復帰から10秒の重さをログに残す。1秒ごとに、本体と
/// WebView2 の CPU（1コアを100とした値）と、画面のスレッドが塞がった
/// 最長時間を並べる。最後に、左のページが50ms以上塞がった回数と合計を
/// 足す。どこが重いかを、実機の操作なしで分けるための物だ。
/// </summary>
internal sealed class LoadMeter(FeatureContext f)
{
    const int GapStepMs = 50;
    bool _running;

    /// <summary>ページが塞がった分を文書ごとに数え始める。</summary>
    public const string PageJs = """
        (() => {
          if (window.__wakeLong) return;
          const s = window.__wakeLong = [0, 0, 0];
          try {
            new PerformanceObserver(l => { for (const e of l.getEntries()) {
              s[0]++; s[1] += e.duration; s[2] = Math.max(s[2], e.duration); } })
              .observe({ type: 'longtask', buffered: true });
          } catch { }
        })()
        """;

    public async Task RunAsync(string label, int seconds)
    {
        if (_running || f.Chat.Core is not { } core) return;
        _running = true;
        try
        {
            if (label != "startup")
                await core.ExecuteScriptAsync("window.__wakeLong && window.__wakeLong.fill(0)");
            var last = new Dictionary<int, double>();
            var app = new List<string>(); var web = new List<string>(); var gaps = new List<string>();
            await SampleAsync(core, last);
            var at = Stopwatch.GetTimestamp();
            for (var i = 0; i < seconds; i++)
            {
                double gap = 0;
                while (Stopwatch.GetElapsedTime(at).TotalMilliseconds < 1000)
                {
                    var t = Stopwatch.GetTimestamp();
                    await Task.Delay(GapStepMs);
                    gap = Math.Max(gap, Stopwatch.GetElapsedTime(t).TotalMilliseconds - GapStepMs);
                }
                var ms = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
                at = Stopwatch.GetTimestamp();
                var (mine, theirs) = await SampleAsync(core, last);
                app.Add($"{mine / ms * 100:0}"); web.Add($"{theirs / ms * 100:0}"); gaps.Add($"{gap:0}");
            }
            var raw = await core.ExecuteScriptAsync("window.__wakeLong || []");
            var busy = JsonSerializer.Deserialize<double[]>(raw) ?? [];
            Log.Write($"load ({label}): step=1s cpu app={string.Join(",", app)} web={string.Join(",", web)} "
                    + $"uiGapMs={string.Join(",", gaps)} "
                    + (busy.Length == 3 ? $"pageBusy n={busy[0]:0} sumMs={busy[1]:0} maxMs={busy[2]:0}" : "pageBusy ?"));
        }
        catch (Exception ex) { Log.Write($"load ({label}): " + ex.Message); }
        finally { _running = false; }
    }

    /// <summary>前回からの CPU 時間。途中で生まれたプロセスは、生まれてからの分を数える。</summary>
    static async Task<(double App, double Web)> SampleAsync(CoreWebView2 core, Dictionary<int, double> last)
    {
        var ids = core.Environment.GetProcessInfos().Select(p => p.ProcessId).ToArray();
        return await Task.Run(() =>
        {
            double Used(int id)
            {
                try
                {
                    using var p = Process.GetProcessById(id);
                    var now = p.TotalProcessorTime.TotalMilliseconds;
                    var used = now - last.GetValueOrDefault(id);
                    last[id] = now;
                    return Math.Max(0, used);
                }
                catch { return 0; }   // もう終わったプロセス
            }
            return (Used(Environment.ProcessId), ids.Sum(Used));
        });
    }
}
