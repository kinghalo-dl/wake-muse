using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>セッションの開閉。PC操作と中継の寿命もここで一緒に決まる。</summary>
internal sealed class SessionControl(FeatureContext f)
{
    /// <summary>
    /// セッションの開閉（2026-12-22 統合で正本はここ）。PC操作の
    /// オンオフはセッションに統合されたので、このトグル1つで全部が
    /// 動く。オンで PC操作が有効になり、中継が動き、セッションが
    /// 開いて命令が通る。オフで全部止まる（セッションの門を先に
    /// 閉じてから、中継を落とす）。窓のトグルと設定画面とトレイの全部がここを通る。
    /// 独立した PC操作スイッチはもう無い。
    /// </summary>
    public async Task SetAsync(bool on)
    {
        if (on)
        {
            if (!f.S.PcOn) await SetPcControlAsync(true);
            f.Bridge.SetSessionOpen(true);
        }
        else
        {
            f.Bridge.SetSessionOpen(false);
            if (f.S.PcOn) await SetPcControlAsync(false);
        }
        f.Refresh();
    }

    /// <summary>セッション統合後の内部の段。PC操作の保存値と中継の寿命だけを扱う。</summary>
    async Task SetPcControlAsync(bool on)
    {
        if (f.S.PcOn == on) { f.Refresh(); return; }
        f.S.PcControlEnabled = on;
        f.Store.Save(notify: false);
        Log.Write(on ? "pc control on (session)" : "pc control off (session closed, relay stops)");
        f.Refresh();
        // 切れば自分が起こした中継と公開をその場で閉じ、入れれば起こし直す
        await f.Relay.ReconfigureAsync();
        f.Bridge.ResetConnection();
        f.Refresh();
    }
}
