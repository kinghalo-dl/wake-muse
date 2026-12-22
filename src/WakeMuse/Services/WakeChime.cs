using NAudio.Wave;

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
/// 出力デバイスは開いたまま1本だけ持つ。以前は鳴らすたびに
/// WaveOutEvent を作って waveOut を開き、終わったら捨てていた。
/// 列挙はしていなかった（既定デバイスを名指しで開く）が、開く
/// 仕事そのものが音の頭に乗る。反応音は「聞こえた」の合図なので、
/// デバイスを開く数十ミリ秒がそのまま体感の遅れになる。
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
    static WaveOutEvent? _player;
    static BufferedWaveProvider? _buffer;
    static readonly object Lock = new();
    static readonly WaveFormat Format = new(22050, 16, 1);

    /// <param name="volumePercent">0〜100。0 なら鳴らさない。</param>
    public static void Play(int volumePercent) => PlayTones(volumePercent, 880, 1320);

    /// <summary>
    /// 言い終わって録音が畳めたときの音。検出の瞬間には鳴らさない。
    /// 続きの頭に被って録音にも入るし、スピーカーから回り込んだ音を
    /// 声と読む恐れもある。聞こえたことの合図は録音の顔が担い、
    /// 音は「もう喋らなくていい」の合図としてここで出す。
    /// 通話へ行くときの上昇とは逆向きにして、聞き分けが付くようにする。
    /// </summary>
    public static void PlayHeard(int volumePercent) => PlayTones(volumePercent, 1320, 990);

    /// <summary>
    /// 合言葉を拾えて、続きを待っているときの短い1音。検出の瞬間には
    /// 出さない。続きを言い出している回では声に被るためで、静かなまま
    /// 500ms過ぎた回にだけ出す。通話へ行く上昇2音より短く小さくして、
    /// 「聞いている」と「通話が始まる」が混ざらないようにする。
    /// </summary>
    public static void PlayPicked(int volumePercent) =>
        PlayTones(Math.Max(1, volumePercent * 2 / 3), 1046, 1046, single: true);

    /// <summary>文字にならなかった・送れなかったとき。画面を見ていなくても分かるように。</summary>
    public static void PlayFailed(int volumePercent) => PlayTones(volumePercent, 520, 390);


    static void PlayTones(int volumePercent, double first, double second, bool single = false)
    {
        if (volumePercent <= 0) return;
        // 検出のスレッドを止めない。初回と開き直しの回だけ、デバイスを
        // 開く数十ミリ秒を裏で払う。普段は開いているバッファへ入れるだけだ
        _ = Task.Run(() =>
        {
            try
            {
                lock (Lock)
                {
                    var pcm = BuildPcm(Math.Clamp(volumePercent, 0, 100), first, second, single);
                    // 1回転んでも、この音自体は諦めない。デバイスを変えた
                    // 直後の最初の合言葉が無音になるのが一番困る回だからだ
                    if (!Queue(pcm))
                    {
                        Drop();
                        Queue(pcm);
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
    static bool Queue(byte[] pcm)
    {
        try
        {
            if (_player is null || _buffer is null) Open();
            else if (_player.PlaybackState != PlaybackState.Playing) return false;
            // 前の音の残りは捨てる。合図が2つ重なると、どちらの意味か
            // 分からなくなる。デバイスへ渡り終えた分（数十ミリ秒）は
            // 取り消せないので、短い重なりは残る
            _buffer!.ClearBuffer();
            _buffer.AddSamples(pcm, 0, pcm.Length);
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
        // 空の間は無音を流す（ReadFully の既定）。バッファは短くする。
        // 既定の300msのままだと、入れた音が無音の後ろに並んで
        // 反応音そのものが遅れて聞こえる
        var buffer = new BufferedWaveProvider(Format)
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true,
        };
        var player = new WaveOutEvent { DesiredLatency = 50, NumberOfBuffers = 2 };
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
        Log.Write($"chime device opened ms={Environment.TickCount64 - started}");
    }

    static void Drop()
    {
        try { _player?.Dispose(); } catch { /* 消えたデバイスの後始末で落とさない */ }
        _player = null;
        _buffer = null;
    }

    static byte[] BuildPcm(int volumePercent, double first, double second, bool single = false)
    {
        const int rate = 22050;
        // 2音だけ。長くすると発話の頭に被るので合計0.2秒弱。1音の回は90ms
        var a = Tone(rate, first, single ? 0.09 : 0.06);
        var gap = new float[single ? 0 : (int)(rate * 0.02)];
        var b = single ? [] : Tone(rate, second, 0.10);
        var samples = new float[a.Length + gap.Length + b.Length];
        a.CopyTo(samples, 0);
        gap.CopyTo(samples, a.Length);
        b.CopyTo(samples, a.Length + gap.Length);
        var amplitude = 20000 * volumePercent / 100.0;
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var n = (short)Math.Clamp(samples[i] * amplitude, short.MinValue, short.MaxValue);
            bytes[i * 2] = (byte)(n & 0xFF);
            bytes[i * 2 + 1] = (byte)((n >> 8) & 0xFF);
        }

        return bytes;
    }

    static float[] Tone(int rate, double hz, double seconds)
    {
        var count = (int)(rate * seconds);
        var data = new float[count];
        var fade = Math.Max(1, rate / 200);
        for (var i = 0; i < count; i++)
        {
            var env = 1.0;
            if (i < fade) env = i / (double)fade;
            else if (i > count - fade) env = (count - i) / (double)fade;
            data[i] = (float)(Math.Sin(2 * Math.PI * hz * i / rate) * env);
        }

        return data;
    }
}
