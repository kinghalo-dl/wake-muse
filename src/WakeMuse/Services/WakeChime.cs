using NAudio.CoreAudioApi;
using NAudio.Wave;
using WakeMuse.Core;

namespace WakeMuse.Services;

/// <summary>
/// 合言葉を聞いた瞬間の反応音。
///
/// ここが体感の要になる。通話が立つまでには専用チャットへの遷移と確認が
/// 入るので、無音のままだと「聞こえたのか、もう一度言うべきか」が分からず、
/// 結局もう一度呼ぶことになる。音は検出のスレッドから即座に出し、UI への
/// 受け渡しも遷移も待たない。短い上昇2音で、承認の通知音（NotifyChime）
/// とは音程を変えてある。聞き分けが付かないと反応音の意味が無い。
///
/// 大きさと有効・無効は設定で触れる。システム音量とは別に持つのは、
/// 配信や動画のために下げた音量に反応音まで引きずられないためだ。
///
/// 出力デバイスは開いたまま1本だけ持つ。鳴らすたびにデバイスを
/// 開いていた頃は、開く仕事そのものが音の頭に乗っていた。反応音は
/// 「聞こえた」の合図なので、デバイスを開く数十ミリ秒がそのまま
/// 体感の遅れになる。
///
/// 再生は WASAPI 共有モードで、デバイスのミックス形式のまま流す。
/// 以前の waveOut（22050Hz、レイテンシ50ms、バッファ2枚）では
/// バッファ不足で約10ms の無音が周期的に割り込み、音の途中に
/// ビビリ音が入った（2026-12-23 実機のループバック録音で切り分け
/// 済み: 同じ音を WASAPI と単純再生ではきれいに鳴り、waveOut
/// 経路だけ再生時間が 180ms の設計から 209ms へ伸び、波形の
/// 跳びも正弦波の理論値の約3倍になった）。波形の生成は
/// ChimeSamples に分けてあり、音の形は変えていない。
///
/// 持ったままにすると、既定の出力先を変えた回に古いデバイスへ
/// 鳴らし続ける恐れがある。デバイスが消えた・使えなくなった回は
/// PlaybackStopped に例外が付くか再生状態が落ちるので、その回に
/// 捨てて次の音で開き直す。生きているデバイスのまま既定だけが
/// 別の生きているデバイスへ移った回は、失敗が出ないので拾えない。
/// その回はアプリの再起動で合う。音が止まるより、古い先で鳴る
/// 方がましだという線引きになる。
/// </summary>
public static class WakeChime
{
    static WasapiOut? _player;
    static BufferedWaveProvider? _buffer;
    static WaveFormat? _format;
    static readonly object Lock = new();

    /// <param name="volumePercent">0〜100。0 なら鳴らさない。</param>
    public static void Play(int volumePercent, string source = "wake-call") =>
        PlayTones(volumePercent, 880, 1320, name: "call", source: source);

    /// <summary>
    /// 言い終わって録音が畳めたときの音。検出の瞬間には鳴らさない。
    /// 続きの頭に被って録音にも入るし、スピーカーから回り込んだ音を
    /// 声と読む恐れもある。聞こえたことの合図は録音の顔が担い、
    /// 音は「もう喋らなくていい」の合図としてここで出す。
    /// 通話へ行くときの上昇とは逆向きにして、聞き分けが付くようにする。
    /// </summary>
    public static void PlayHeard(int volumePercent, string source = "command-heard") =>
        PlayTones(volumePercent, 1320, 990, name: "heard", source: source);

    /// <summary>
    /// 合言葉を拾えて、続きを待っているときの短い1音。検出の瞬間には
    /// 出さない。続きを言い出している回では声に被るためで、静かなまま
    /// 500ms過ぎた回にだけ出す。通話へ行く上昇2音より短く小さくして、
    /// 「聞いている」と「通話が始まる」が混ざらないようにする。
    /// </summary>
    public static void PlayPicked(int volumePercent, string source = "wake-picked") =>
        PlayTones(Math.Max(1, volumePercent * 2 / 3), 1046, 1046, single: true,
            name: "picked", source: source);

    /// <summary>文字にならなかった・送れなかったとき。画面を見ていなくても分かるように。</summary>
    public static void PlayFailed(int volumePercent, string source = "command-failed") =>
        PlayTones(volumePercent, 520, 390, name: "failed", source: source);


    static void PlayTones(int volumePercent, double first, double second, bool single = false,
        string name = "call", string source = "unknown")
    {
        if (volumePercent <= 0) return;
        Log.Write(WakeMuse.Core.CallMeasureLog.Chime(name, source, volumePercent));
        // 検出のスレッドを止めない。初回と開き直しの回だけ、デバイスを
        // 開く数十ミリ秒を裏で払う。普段は開いているバッファへ入れるだけだ
        _ = Task.Run(() =>
        {
            try
            {
                lock (Lock)
                {
                    // 1回転んでも、この音自体は諦めない。デバイスを変えた
                    // 直後の最初の合言葉が無音になるのが一番困る回だからだ
                    if (!Queue(volumePercent, first, second, single))
                    {
                        Drop();
                        Queue(volumePercent, first, second, single);
                    }
                }
            }
            catch
            {
                // 音が出せない環境では、画面の遷移だけで知らせる
            }
        });
    }

    /// <summary>開いているデバイスへ音を入れる。開いていなければ開く。</summary>
    static bool Queue(int volumePercent, double first, double second, bool single)
    {
        try
        {
            if (_player is null || _buffer is null || _format is null) Open();
            else if (_player.PlaybackState != PlaybackState.Playing) return false;
            var samples = ChimeSamples.Build(_format!.SampleRate, _format.Channels,
                Math.Clamp(volumePercent, 0, 100), first, second, single);
            var bytes = ToBytes(_format, samples);
            // 前の音の残りは捨てる。合図が2つ重なると、どちらの意味か
            // 分からなくなる。デバイスへ渡り終えた分（数十ミリ秒）は
            // 取り消せないので、短い重なりは残る
            _buffer!.ClearBuffer();
            _buffer.AddSamples(bytes, 0, bytes.Length);
            return true;
        }
        catch
        {
            return false;
        }
    }

    static void Open()
    {
        var started = Environment.TickCount64;
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        // デバイスのミックス形式のまま流す。形式変換を挟まないのが
        // WASAPI 共有モードで乱れない条件になる
        var format = device.AudioClient.MixFormat;
        // 空の間は無音を流す（ReadFully の既定）。バッファは短くする。
        // 既定の300msのままだと、入れた音が無音の後ろに並んで
        // 反応音そのものが遅れて聞こえる
        var buffer = new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true,
        };
        var player = new WasapiOut(AudioClientShareMode.Shared, 50);
        player.PlaybackStopped += (_, e) =>
        {
            // デバイスが消えた・使えなくなった回。捨てておけば次の音が開き直す
            if (e.Exception is null) return;
            lock (Lock)
            {
                if (ReferenceEquals(_player, player)) Drop();
            }
            Log.Write("chime device lost: " + e.Exception.Message);
        };
        player.Init(buffer);
        player.Play();
        _buffer = buffer;
        _player = player;
        _format = format;
        Log.Write($"chime device opened ms={Environment.TickCount64 - started}");
    }

    static void Drop()
    {
        try { _player?.Dispose(); } catch { /* 消えたデバイスの後始末で落とさない */ }
        _player = null;
        _buffer = null;
        _format = null;
    }

    /// <summary>ミックス形式に合わせたバイト列へ変換する。通常は float、まれに 16bit PCM。</summary>
    static byte[] ToBytes(WaveFormat format, float[] samples)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            var bytes = new byte[samples.Length * 4];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            return bytes;
        }
        var pcm = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var n = (short)Math.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)(n & 0xFF);
            pcm[i * 2 + 1] = (byte)((n >> 8) & 0xFF);
        }
        return pcm;
    }
}
