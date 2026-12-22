using NAudio.CoreAudioApi;
using WakeMuse.Core;
using WakeMuse.Native;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 設定を変えたときに、値の保存と一緒に起こすこと。画面は値を直接
/// 書かず、ここの操作を呼ぶ。保存は既定で知らせなし（notify: false）。
/// 知らせるのはホットキーだけで、登録し直しが要るためだ。
/// </summary>
internal sealed class SettingsControl(FeatureContext f)
{
    AppSettings S => f.S;

    /// <param name="save">連続で変わる物（スライダー、入力欄）は false で
    /// 値だけ入れておき、落ち着いてから Save を1回呼ぶ。</param>
    public void Edit(Action<AppSettings> change, bool save = true)
    {
        change(S);
        if (save) Save();
    }

    public void Save() => f.Store.Save(notify: false);

    public void SetHotkey(string text) { S.Hotkey = text; f.Store.Save(); }

    /// <summary>テーマ別だった頃の色を、今のテーマで効いている分を正として1組へ移す。</summary>
    public void MigrateBarColors(bool light)
    {
        if (BarColorCatalog.MigrateLegacy(S, light)) Save();
    }

    public void SetStartWithWindows(bool on)
    {
        S.StartWithWindows = on;
        StartupRegistration.Apply(on);
        Save();
    }

    /// <summary>中継の設定が変わった。保存して、繋ぎ直して、起こし方を合わせる。</summary>
    public void ApplyRelay()
    {
        Save();
        f.Bridge.ResetConnection();
        _ = f.Relay.ReconfigureAsync();
    }

    // ── 合言葉 ──
    public void SetWakeEnabled(bool on) { S.WakeEnabled = on; Save(); WakeChanged(); }
    public void SetMicrophone(string id) { S.MicDeviceId = id; Save(); WakeChanged(); }
    public void WakeChanged() { f.Refresh(); f.NoteWakeState(); }

    /// <summary>今つながっているマイク。読めなかった回は null。</summary>
    public Task<List<(string Name, string Id)>?> ListMicrophonesAsync() => Task.Run(() =>
    {
        try
        {
            var found = new List<(string Name, string Id)>();
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (d)
                {
                    try { found.Add((d.FriendlyName ?? "", d.ID)); }
                    catch { /* 読めないデバイスは候補から外す */ }
                }
            }
            return found;
        }
        catch { return null; }
    });

    // ── 通話用チャット ──
    /// <summary>今見ているチャットを通話用にする。チャットの画面でなければ false。</summary>
    public async Task<bool> UseCurrentChatForCallsAsync()
    {
        var id = ChatUrl.ExtractChatId(f.Chat.Url);
        if (id is null) return false;
        S.CallChatId = id;
        S.CallChatTitle = await f.Chat.TitleOfAsync(id);
        Save();
        return true;
    }

    /// <summary>通話用チャットの名前を取り直す。名前が変わったら true。</summary>
    public async Task<bool> BackfillCallChatTitleAsync()
    {
        var id = S.CallChatId.Trim();
        if (id.Length == 0) return false;
        var title = await f.Chat.TitleOfAsync(id);
        if (title.Length == 0 || S.CallChatId.Trim() != id || S.CallChatTitle == title) return false;
        S.CallChatTitle = title;
        Save();
        return true;
    }

    /// <summary>範囲の候補に出す、今開いている窓。途中で読めなくなったらそこまでを返す。</summary>
    public IReadOnlyList<(string Process, string Title)> ListOpenWindows()
    {
        var found = new List<(string Process, string Title)>();
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var executables = new Dictionary<int, string>();
            foreach (var w in WindowProbe.TopLevelWindows())
            {
                if (!WindowProbe.IsOnScreen(w.Handle) || w.Title.Length == 0) continue;
                var process = WindowProbe.ProcessNameOf(
                    WindowProbe.WithExecutable(w, executables));
                if (process is null || !seen.Add(process + "\0" + w.Title)) continue;
                found.Add((process, w.Title));
            }
        }
        catch { }
        return found;
    }
}
