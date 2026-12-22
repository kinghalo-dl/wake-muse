using System.IO;
using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 実機確認だけの口。
/// %LOCALAPPDATA%\wake-muse\voice\ へ test-utterance.wav（16kHz モノラル
/// 16bit）と test-utterance.request を置くと、1回だけ本物の経路へ通す。
/// ブリッジの動詞にはしない。声の命令を外から作れる口を中継へ開ける理由は
/// 無く、ここは PC のファイルへ書ける人にしか触れない。
/// </summary>
internal sealed class VoiceTestPort(FeatureContext f)
{
    IUiTimer? _timer;

    public void Start(WakeWordListener wake)
    {
        if (_timer is not null) return;
        _timer = f.Ui.CreateTimer(TimeSpan.FromSeconds(1), () =>
        {
            try
            {
                var dir = VoiceRuntime.DataDirectory;
                // 実機確認のもう1つの口。左を通話用チャットかホームへ移す
                // だけのもので、任意のURLは受けない。本人のチャットを
                // 画面から探して開く形にしないための口だ。standby-blank は
                // 右を空にして、追従が間に合っていない回を再現する
                var nav = Path.Combine(dir, "test-navigate.request");
                if (File.Exists(nav) && !f.CallBusy)
                {
                    var what = "";
                    try { what = File.ReadAllText(nav).Trim(); } catch { }
                    File.Delete(nav);
                    f.Standby.Stop();
                    if (what == "call-chat" && f.Chat.Ready && f.S.CallChatId.Trim().Length > 0)
                        f.Chat.Core!.Navigate(
                            ChatUrl.BuildThreadUrl(f.Defs.ThreadTemplate, f.S.CallChatId.Trim()));
                    else if (what == "home" && f.Chat.Ready)
                        f.Chat.Core!.Navigate(f.Defs.HomeUrl);
                    else if (what == "standby-blank" && f.CallPage.Core is { } c)
                        c.Navigate("about:blank");
                    // 書きかけの確認用。固定の文字を編集コマンドで入れる
                    // （手で打ったのと同じ入力イベントが走る）。合成クリック
                    // では WebView2 の入力欄にキーボードの焦点が入らない
                    else if (what is "draft" or "clear-draft" or "left-state")
                        _ = TestLeftAsync(what);
                    else if (what == "back" && f.Chat.Ready && f.Chat.Core!.CanGoBack)
                        f.Chat.Core!.GoBack();
                    Log.Write("test navigate: " + what);
                }
                var glowReq = Path.Combine(dir, "test-glow.request");
                if (File.Exists(glowReq))
                {
                    var what = "";
                    try { what = File.ReadAllText(glowReq).Trim(); } catch { }
                    File.Delete(glowReq);
                    var glow = what == "listening"
                        ? VoiceVisualState.Listening : VoiceVisualState.Speaking;
                    f.Voice.TestGlow(glow, 12000);
                    Log.Write("test glow max " + glow);
                }
                var request = Path.Combine(dir, "test-utterance.request");
                if (!File.Exists(request) || f.Command.Busy || f.CallBusy) return;
                var mode = "";
                try { mode = File.ReadAllText(request).Trim(); } catch { }
                File.Delete(request);
                var wav = File.ReadAllBytes(Path.Combine(dir, "test-utterance.wav"));
                if (wav.Length < 44 || System.Text.Encoding.ASCII.GetString(wav, 0, 4) != "RIFF") return;
                var rate = BitConverter.ToInt32(wav, 24);
                var channels = BitConverter.ToInt16(wav, 22);
                var bits = BitConverter.ToInt16(wav, 34);
                if (rate != 16000 || channels != 1 || bits != 16)
                {
                    Log.Write($"test utterance: 形式が違う rate={rate} ch={channels} bits={bits}");
                    return;
                }
                var offset = 12; byte[]? pcm = null;
                while (offset + 8 <= wav.Length)
                {
                    var id = System.Text.Encoding.ASCII.GetString(wav, offset, 4);
                    var size = BitConverter.ToInt32(wav, offset + 4);
                    if (id == "data")
                    {
                        var n = Math.Min(size, wav.Length - offset - 8);
                        pcm = wav[(offset + 8)..(offset + 8 + n)];
                        break;
                    }
                    offset += 8 + size + (size % 2);
                }
                if (pcm is null || pcm.Length < 3200) return;
                Log.Write($"test utterance pcmMs={pcm.Length * 1000L / 32000}");
                _ = f.Command.OnRecordedAsync(new WakeWordListener.RecordedUtterance(
                        pcm, pcm.Length * 1000L / 32000, "state=Done test=1", Environment.TickCount64, false),
                    wake,
                    mode == "text" ? false : mode.StartsWith("probe") || mode is "call" or "none" ? true : null,
                    mode == "probe" ? 1 : mode == "probe2" ? 2 : mode == "probe3" ? 3 : 0, mode == "none");
            }
            catch (Exception ex) { Log.Write("test utterance failed: " + ex.Message); }
        });
        _timer.Start();
    }

    /// <summary>実機確認の口の続き。左の入力欄へ固定の書きかけを入れる・
    /// 消す・今の姿をログへ1行残す（中身は文字数だけ、IDは出さない）。</summary>
    async Task TestLeftAsync(string what)
    {
        if (!f.Chat.Ready) return;
        if (what == "draft")
        {
            await f.Chat.Core!.ExecuteScriptAsync("""
                (() => { const els=[...document.querySelectorAll('textarea,[contenteditable="true"],[role="textbox"]')]
                  .filter(e=>e.getBoundingClientRect().width>140);
                  const c=els.sort((a,b)=>b.getBoundingClientRect().bottom-a.getBoundingClientRect().bottom)[0];
                  if(!c) return 'none'; c.focus();
                  document.execCommand('insertText', false, 'DRAFTTEST12345'); return 'ok'; })()
                """);
            await Task.Delay(600);   // 向こうが書きかけを覚える間
        }
        else if (what == "clear-draft") await f.Composer.ActAsync("clear");
        var st = await f.Composer.ActAsync("state");
        Log.Write($"test left ({what}): page={f.Parking.PageLabel(f.Chat.Core!.Source)} "
                + $"composer={st.HasComposer} chars={st.Text.Length} "
                + $"draft={st.Text.Contains("DRAFTTEST12345")} park={f.Parking.Park} dictation={f.Dictation.State}");
    }
}
