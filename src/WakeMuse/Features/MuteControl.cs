using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>アプリ側のミュート。通話中の公式のミュートとは別物で、こちらはマイク取得を止める。</summary>
internal sealed class MuteControl(FeatureContext f)
{
    public void Set(bool muted)
    {
        if (f.S.Muted == muted) { f.Refresh(); return; }
        f.S.Muted = muted;
        f.Store.Save(notify: false);
        // ミュートはマイク取得を止める約束なので、録音中ならその場で捨てる
        if (muted && f.Dictation.HoldsMicrophone) _ = f.Dictation.CancelAsync();
        // ミュート中はマイク取得自体を止める（WakeControl がリスナーを止める）
        Log.Write(f.S.Muted ? "muted (microphone capture stopped)" : "unmuted");
        f.Refresh();
        f.NoteWakeState();
    }
    public void Toggle() => Set(!f.S.Muted);
}
