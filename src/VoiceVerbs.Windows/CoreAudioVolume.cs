using NAudio.CoreAudioApi;

namespace WakeMuse.VoiceVerbs.Windows;

/// <summary>
/// 既定の出力デバイスの音量。シェルでも取れるが、Add-Type のコンパイルで
/// 毎回数百ミリ秒払う。NAudio が既に入っているので実装はこれだけになる。
/// デバイスは既定が変わり得る（ヘッドセットを挿す等）ので、命令ごとに
/// 取り直す。安い操作なので保持しない。
/// </summary>
public sealed class CoreAudioVolume : IAudioVolume
{
    // FriendlyName はプロパティストアの読み取りで、音量そのものより高い。
    // デバイスIDが前回と同じなら名前も同じなので、前回の分を使う。
    // デバイス自体は今までどおり命令ごとに取り直すので、既定が
    // 変わった回は ID が違ってその場で読み直す
    readonly object _nameLock = new();
    string? _nameDeviceId;
    string? _name;

    static T WithEndpoint<T>(Func<MMDevice, T> body)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return body(device);
    }

    public VolumeState Get() => WithEndpoint(device =>
    {
        var volume = device.AudioEndpointVolume;
        return new VolumeState(
            (int)Math.Round(Math.Clamp(volume.MasterVolumeLevelScalar, 0f, 1f) * 100),
            volume.Mute, NameOf(device));
    });

    string? NameOf(MMDevice device)
    {
        string? id;
        try { id = device.ID; }
        catch { id = null; }
        lock (_nameLock)
        {
            if (id is not null && string.Equals(id, _nameDeviceId, StringComparison.Ordinal))
                return _name;
            string? name;
            try { name = device.FriendlyName; }
            catch { name = null; }
            // 読めなかった回は覚えない。一時的な失敗を覚えると、
            // デバイスが変わるまで名前なしのままになる
            if (id is not null && name is not null) { _nameDeviceId = id; _name = name; }
            return name;
        }
    }

    public void SetVolume(int value) => WithEndpoint(device =>
    {
        device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(value, 0, 100) / 100f;
        return true;
    });

    public void SetMuted(bool muted) => WithEndpoint(device =>
    {
        device.AudioEndpointVolume.Mute = muted;
        return true;
    });
}
