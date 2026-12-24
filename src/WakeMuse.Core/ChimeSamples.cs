namespace WakeMuse.Core;

/// <summary>
/// 通知音の波形生成。再生はアプリ側の WakeChime が担い、ここは
/// 純粋関数だけにしておく。音の形（音程・長さ・継ぎ目）をテストで
/// 固定するための分離で、再生経路を差し替えても音そのものが
/// 変わらないことを保証する。
///
/// 形は実機で詰めた現行のまま: 上昇2音は 60ms＋20ms の無音＋100ms、
/// 1音の回は 90ms。頭と尾には約5ms のフェードを付け、継ぎ目で
/// 波形が跳ばないようにする。振幅の上限は旧 16bit 経路の
/// 20000/32767 と同じ聞こえになる値。
/// </summary>
public static class ChimeSamples
{
    public const float PeakAmplitude = 20000f / 32767f;

    /// <summary>全チャンネル同じ波形をインターリーブした float サンプル列を返す。</summary>
    public static float[] Build(int rate, int channels, int volumePercent,
        double first, double second, bool single = false)
    {
        var a = Tone(rate, first, single ? 0.09 : 0.06);
        var gapCount = single ? 0 : (int)(rate * 0.02);
        var b = single ? Array.Empty<float>() : Tone(rate, second, 0.10);
        var frames = a.Length + gapCount + b.Length;
        var amp = PeakAmplitude * Math.Clamp(volumePercent, 0, 100) / 100f;
        var samples = new float[frames * channels];
        for (var f = 0; f < frames; f++)
        {
            float v;
            if (f < a.Length) v = a[f];
            else if (f < a.Length + gapCount) v = 0f;
            else v = b[f - a.Length - gapCount];
            v *= amp;
            for (var c = 0; c < channels; c++) samples[f * channels + c] = v;
        }
        return samples;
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
