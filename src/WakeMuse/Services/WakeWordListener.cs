using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using WakeMuse.VoiceVerbs;

namespace WakeMuse.Services;

/// <summary>
/// 合言葉「ミューズ」の常時聞き取り（Vosk、オフライン日本語小モデル）。
///
/// 常時聞き取りの音の行き先はこのプロセスの中だけだ。マイクの PCM は
/// 16kHz モノラルへ落として Vosk へ渡し、直近3秒のリングバッファ
/// （合言葉の直後の続きの頭を欠けさせないため）を過ぎた分は捨てる。
/// 合言葉のあとに続きがあった回だけ、その発話が公式の音声入力へ流れる。
/// 聞き流した音を後から辿れる形では何も残さない。ログに残るのは
/// 検出の時刻と信頼度と、モデルの用意やデバイスの失敗といった運転の記録だけ。
/// ネットへ出るのは初回のモデル取得（受信のみ、48MB）だけになる。
///
/// 語彙は文法で合言葉周辺に絞る。合言葉の表記ゆれと [unk] に加えて、
/// ニュース／ヒューズのような音の近い語を「当て馬」として文法へ入れる。
/// 合言葉だけの文法だと近い音は全部合言葉に寄せられてしまうが、当て馬が
/// いれば認識器は近い方を選べる。当て馬に当たっても発火はしない。
///
/// Vosk へは NuGet の C# ラッパーを使わず、libvosk.dll を直接呼ぶ。
/// ラッパーは SWIG 生成で文字列を ANSI で渡すため、日本語の文法
/// （「ミューズ」そのもの）が壊れる恐れがある。こちらは全ての文字列を
/// UTF-8 のバイト列で渡し、結果も UTF-8 として読む。NuGet パッケージ
/// （Vosk 0.3.38、Apache-2.0）はネイティブ DLL 4本を出力先へコピーする
/// ためだけに参照している。
///
/// ミュートは「検出結果を無視する」形にはしない。止めるときは
/// WasapiCapture 自体を止めて破棄するので、Windows のマイク使用中表示は
/// このプロセスの分については本当に消える。
/// </summary>
internal sealed class WakeWordListener : IDisposable
{
    internal enum WakeStatus { Stopped, Preparing, Listening, Unavailable }

    internal sealed record WakeOptions(
        IReadOnlyList<string> Phrases,
        IReadOnlyList<string> Decoys,
        double ConfidenceThreshold,
        bool UsePartial,
        int PartialStableMs,
        int CooldownMs,
        int ResumeGraceMs,
        double InputGain,
        string ModelPath,
        bool AutoDownloadModel,
        string CaptureDeviceId,
        bool CommandEnabled = true,
        int ContinuationWaitMs = 1500,
        int RingMs = 6000,
        // 設定のマイクが本人の名指しか。ミキサーの選択（配信のマイク）を
        // 借りている回は false で、仮想マイクなら実マイクを先に掴める
        bool PreferredMicIsExplicit = false)
    {
        /// <summary>文法そのものの署名。合言葉と当て馬だけ。</summary>
        public string GrammarSignature => string.Join("\n",
            string.Join("|", Phrases), string.Join("|", Decoys));

        /// <summary>
        /// 認識器を作り直す必要のある分だけの署名。モデルは設定の文字列では
        /// なく、実際に解決できた置き場所で見る（空＝既定と、既定を名指し
        /// した回は同じモデルなので、作り直す理由が無い）。
        /// </summary>
        public string RecognizerSignature(string resolvedModelPath) =>
            string.Join("\n", resolvedModelPath, GrammarSignature);

        /// <summary>キャプチャ側の署名。ここだけ変わった回は認識器を残せる。</summary>
        public string CaptureSignature => CaptureDeviceId.Trim();

        /// <summary>
        /// 聞き取り全体をやり直す必要のある項目だけの署名。しきい値などは
        /// 入れない。認識器まで作り直すかどうかは、こちらでは決めずに
        /// <see cref="RecognizerSignature"/> で別に見る。1本にしていた頃は、
        /// ミュート解除やマイクの選び直しのようなキャプチャだけの用事でも
        /// 文法つき認識器と語尾の認識器を毎回作り直していた。
        /// </summary>
        public string RestartSignature => string.Join("\n",
            GrammarSignature,
            ModelPath.Trim(), AutoDownloadModel.ToString(), CaptureSignature);
    }

    // vosk-model-small-ja-0.22（Apache-2.0、Alpha Cephei）。zip 49,704,573 バイト、
    // 展開後およそ 94MB。リポジトリへは入れず、初回だけ公式配布元から取る。
    internal const string ModelName = "vosk-model-small-ja-0.22";
    private const string ModelUrl = "https://alphacephei.com/vosk/models/vosk-model-small-ja-0.22.zip";
    private const string ModelZipSha256 = "efa092d280153a77615e9e0c7d7283e93e600de3d19d3bec686c57ef19d52eac";
    private const int SampleRate = 16000;

    private readonly Action<string> _log;
    private readonly object _lock = new();
    // libvosk の認識器はスレッド安全ではない。ワーカーの1チャンクと、
    // 停止側のリセット／解放が重ならないよう、ネイティブ呼び出しはここで直列化する。
    private readonly object _recognizerLock = new();

    private WakeOptions? _options;
    private string _runningSignature = "";
    private int _generation;
    private WakeStatus _status = WakeStatus.Stopped;
    private bool _retryable;

    private IntPtr _model;
    private string _loadedModelPath = "";
    private IntPtr _recognizer;
    // 今の認識器（文法つきと語尾の2本）をどのモデルと文法で作ったか。
    // モデルを降ろした回と、作り直しに転んだ回は空へ戻す
    private string _recognizerSignature = "";
    private WasapiCapture? _capture;
    private MMDevice? _device;
    private BlockingCollection<AudioChunk>? _queue;
    private Task? _worker;

    // 検出の抑制はワーカー側の時刻で持つ。通話や録音のあとに聞き取りを
    // 戻した直後は、Muse の声の尻尾や自分の言い終わりで再発火しないよう
    // 猶予を置く。
    private long _ignoreUntilMs;
    // 音声入力の間だけ検出を止める印。キャプチャも認識器も生かしたままで、
    // 来た音を入り口で捨てる。以前は録音のたびにWASAPIを閉じて開き直し、
    // 認識器を作り直し、デバイスを列挙し直していた。それが開始と終了の
    // 瞬間だけPC全体を引っかけていた（2026-12-22 実機）
    private volatile bool _suspended;
    private string _partialKey = "";
    private long _partialSinceMs;

    // 「開けるのに音が1サンプルも来ない」デバイスを、しばらくの間だけ避ける。
    // 実機の NGENUITY - Microphone (HyperX Virtual Audio Device) がまさに
    // それで、ミキサーの選択も Windows の既定もこれなのに、8秒で
    // 776,640 サンプル全部が厳密に 0 だった（2026-12-18 実測）。本物の
    // マイクは静かな部屋でもノイズが乗るので、「全部 0」は故障と断定できる。
    // 避けるのは30分だけにして、NGENUITY 側を直したら再起動なしでも戻れる。
    private readonly Dictionary<string, long> _deadUntilMs = new();
    // 通話側が使うべき「合言葉が実際に掴んでいた」デバイス。通話開始時には
    // リスナーが止まり _device は破棄済みなので、ID と名前だけを写して残す。
    // 設定が自動の回や、死んだデバイスから移った先もここに入る。掴んだ
    // ときの設定IDも一緒に持つのは、あとで本人が設定を変えた回に、古い
    // 直近デバイスが新しい設定より優先されないようにするためだ。聞き取りの
    // 再開も同じ写しを読む（条件が揃った回は列挙せずに1台だけ引く）。
    private CaptureDeviceSnapshot? _lastCaptureDevice;
    // 診断ログ用。音そのものは残さず、直近のピークと掛けた増幅だけ持つ。
    private double _peakHold;
    private double _lastGain = 1;
    private long _lastLevelLogMs;

    // 合言葉のあとの発話。認識ワーカーが1本で持つ（キャプチャの
    // コールバックからは触らない）。_tailRecognizer は語尾を見るためだけの
    // 文法なし認識器で、発話の間だけ回し、途中結果はメモリの中で
    // 語尾の判定に使って捨てる。
    // 6秒。聞き直しは発話区間が閉じてから走るので、合言葉と続きの
    // 両方がリングに残っていないと、拾えても続きの頭が無い
    private readonly AudioRing _ring = new(6000);
    private readonly SpeechSegmentTracker _segments = new();
    // 聞き直しの認識器は持たない。libvosk の Reset() は語ごとの時刻
    // カウンタを0へ戻さないので、使い回すと数回目から合言葉の開始が
    // 区間より遥か後ろに出て、「区間の頭ではない」と捨て続ける
    // （2026-12-20 実機ログ。入れてから発火条件は一度も通っていなかった）。
    // 文法だけ持って、聞き直しのたびに作って捨てる
    private string _grammar = "";
    private long _lastRedecodeLogMs;
    private readonly VoiceActivity _vad = new();
    private IntPtr _tailRecognizer;
    private UtteranceSession? _utterance;
    private long _audioClockMs;
    // 常時側も同じ穴を持つ。Reset() で時刻は戻らないので、流した
    // 総時間から起点を計算する（理由は RecognizerClock に書いてある）
    private readonly RecognizerClock _recognizerClock = new(SampleRate);
    private long _lastChunkEndMs;

    /// <summary>検出から分岐が決まるまでの、進行中の発話。</summary>
    private sealed class UtteranceSession
    {
        public required UtteranceTracker Tracker;
        public required double Confidence;
        public required string Source;
        public required long DetectedWallMs;
        public bool AnnouncedRecording;
        public long LastTailCheckMs;
        public string TailText = "";
        public bool TailUnavailable;
    }

    /// <summary>録り終わった発話。PCM は 16kHz モノラル 16bit。</summary>
    internal sealed record RecordedUtterance(
        byte[] Pcm, long SpeechMs, string Describe, long DetectedWallMs, bool HitMax);

    internal WakeWordListener(Action<string> log) => _log = log;

    internal WakeStatus Status { get { lock (_lock) return _status; } }
    internal bool Retryable { get { lock (_lock) return _retryable; } }

    /// <summary>
    /// 実際に掴んだデバイスの写し。<paramref name="RequestedId"/> はそのときの
    /// 設定ID（空は自動）。<paramref name="PreferPhysical"/> はそのとき実際に
    /// 候補順へ渡した値で、感度設定の PreferPhysicalMic と「設定が本人の
    /// 名指しか」の両方を畳んである。どちらが変わっても並び順の前提が
    /// 変わるので、再開時に写しをそのまま使えるかどうかはこの値で見る。
    /// </summary>
    internal sealed record CaptureDeviceSnapshot(string Id, string FriendlyName, string RequestedId,
        bool PreferPhysical = true);

    /// <summary>
    /// 通話側へ渡す対象マイク。Origin は "last-capture"（合言葉が実際に
    /// 掴んでいたもの）/ "configured"（設定IDそのもの）/ "automatic"
    /// （候補順の先頭）のどれかに、落とし先の理由が付くことがある。
    /// </summary>
    internal sealed record CallMicTarget(string Id, string FriendlyName, string Origin);

    /// <summary>
    /// 通話側が掴むべきマイクを解決する（2026-12-19 本人決定。通話側が
    /// Windows 既定の NGENUITY 仮想マイクを掴み、合言葉側の設定マイクと
    /// 食い違っていた実機結果を受けた統一）。
    ///
    /// 順序は、直近の実デバイス → 設定ID → 候補順の自動、だ。直近を先に
    /// 置くのは、設定が自動の回も死んだデバイスから移った回も「今この
    /// マイクで合言葉が通った」という実績が一番確かなからで、設定IDだけ
    /// へ戻すと死んだデバイスをもう一度掴みに行くことになる。ただし
    /// 直近が今の設定と違う設定で掴んだもの、今は居ないもの、死んでいる
    /// 扱いのものなら使わず、その場で解決し直す。リスナーが一度も動いて
    /// いない回（合言葉オフで受話器タップ等）も同じその場解決に落ちる。
    ///
    /// その場解決は合言葉側とまったく同じ <see cref="CandidateDevices"/>
    /// の候補順（設定 → Windows 既定 → 仮想を後ろに回した残り）から、
    /// 死んでいる扱いを飛ばした先頭を取る。候補が1つも無い・列挙自体が
    /// 転んだ回は null で、通話側は既定マイクのまま始める。
    /// </summary>
    internal CallMicTarget? ResolveCallMic(string configuredId)
    {
        CaptureDeviceSnapshot? last;
        Dictionary<string, long> dead;
        lock (_lock)
        {
            last = _lastCaptureDevice;
            dead = new Dictionary<string, long>(_deadUntilMs, StringComparer.OrdinalIgnoreCase);
        }
        // 直近に実際に掴んでいたマイクが今の設定のものなら、列挙せずに
        // そのまま返す。WASAPI の全列挙は実機で422msかかり、音声入力の
        // 開始がそのぶん丸ごと遅れていた（2026-12-22 実測）。デバイスが
        // 抜けていれば Chromium 側の突き合わせが外れて既定へ落ちるので、
        // ここで居ることを確かめ直す理由が無い
        if (last is not null
            && string.Equals(last.RequestedId.Trim(), (configuredId ?? "").Trim(),
                StringComparison.OrdinalIgnoreCase)
            && !(dead.TryGetValue(last.Id, out var until) && until > Environment.TickCount64))
            return new CallMicTarget(last.Id, last.FriendlyName, "last-capture");
        // 列挙はロックの外で。WASAPI の列挙で聞き取りの開始・停止を待たせない
        return ResolveCallMicCore(configuredId ?? "", last, dead, _log);
    }

    private static CallMicTarget? ResolveCallMicCore(string configuredId,
        CaptureDeviceSnapshot? last, Dictionary<string, long> deadUntilMs, Action<string>? log)
    {
        var configured = (configuredId ?? "").Trim();
        var now = Environment.TickCount64;
        bool IsDead(string id) => deadUntilMs.TryGetValue(id, out var until) && until > now;
        List<MMDevice> candidates;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            candidates = CandidateDevices(enumerator, configured);
        }
        catch (Exception ex)
        {
            log?.Invoke($"call mic resolve failed: {ex.Message}");
            return null;
        }
        try
        {
            if (candidates.Count == 0) return null;
            // 名前とIDだけ先に写す。FriendlyName の読み取りはデバイスごとに
            // 転ぶことがあるので、1台の失敗で解決全体を落とさない
            var devices = new List<(string Id, string Name)>();
            foreach (var d in candidates)
            {
                try { devices.Add((d.ID, d.FriendlyName ?? "")); }
                catch { /* 読めないデバイスは候補から外す */ }
            }
            if (devices.Count == 0) return null;

            // 1. 直近の実デバイス。今の設定で掴んだものが、今も居て、生きている回だけ
            if (last is not null
                && string.Equals(last.RequestedId.Trim(), configured, StringComparison.OrdinalIgnoreCase))
            {
                var hit = devices.FirstOrDefault(d =>
                    string.Equals(d.Id, last.Id, StringComparison.OrdinalIgnoreCase));
                if (hit.Id is not null && !IsDead(hit.Id))
                    return new CallMicTarget(hit.Id, hit.Name, "last-capture");
            }

            // 2. 設定ID / 3. 自動。候補順の先頭が設定そのものなので、実際には
            // 「死んでいる扱いを飛ばした候補の先頭」1回で両方が決まる。
            // 全部死んでいる扱いなら合言葉側と同じく先頭へ戻す（無音かも
            // しれないマイクでも、既定任せより設定に近い）
            var allDead = devices.All(d => IsDead(d.Id));
            var picked = allDead ? devices[0] : devices.First(d => !IsDead(d.Id));
            var configuredPresent = configured.Length > 0 && devices.Any(d =>
                string.Equals(d.Id, configured, StringComparison.OrdinalIgnoreCase));
            var origin =
                configured.Length == 0 ? "automatic"
                : string.Equals(picked.Id, configured, StringComparison.OrdinalIgnoreCase) ? "configured"
                : configuredPresent ? "automatic-configured-dead"
                : "automatic-configured-missing";
            if (allDead) origin += "-all-dead";
            return new CallMicTarget(picked.Id, picked.Name, origin);
        }
        finally
        {
            foreach (var d in candidates) { try { d.Dispose(); } catch { /* */ } }
        }
    }

    /// <summary>
    /// 検出（信頼度、"partial" か "final"）。ワーカーのスレッドから呼ばれる。
    /// この時点では通話か命令かまだ分からないので、ここで通話を始めたり
    /// 反応音を鳴らしたりはしない。状態の採取のように、合言葉の瞬間にしか
    /// 取れないものだけをここで済ませる。
    /// </summary>
    internal event Action<double, string>? Detected;

    /// <summary>
    /// 合言葉のあと静かなまま500ms過ぎた。「拾えた」の反応音を出す合図で、
    /// 鳴らす区間はこちらの判定から既に外してある。続きを言い出している
    /// 回には出さない（声に被るし、録音の顔が合図になる）。
    /// </summary>
    internal event Action? ContinuationWaiting;

    /// <summary>続きがあった。録音の見た目を出す合図。</summary>
    internal event Action? CommandRecording;

    /// <summary>言い終わった。流し込む音が入っている。</summary>
    internal event Action<RecordedUtterance>? CommandRecorded;

    /// <summary>合言葉だけだった。従来通り通話へ行く。</summary>
    internal event Action<double, string, long>? WakeOnly;

    /// <summary>言い終わりの設定。発話のたびに聞く（「もっと待って」が次の一言から効く）。</summary>
    internal Func<EndpointingConfig>? Endpointing { get; set; }

    /// <summary>感度の調整値。区間のたびに聞く（「もっと敏感に」が次の一言から効く）。</summary>
    internal Func<WakeSensitivityConfig>? Sensitivity { get; set; }

    private WakeSensitivityConfig CurrentSensitivity() =>
        (Sensitivity?.Invoke() ?? WakeSensitivityConfig.Defaults).Clamped();

    /// <summary>今、合言葉のあとの発話を録っているか。</summary>
    internal bool RecordingCommand => _utterance is not null;

    /// <summary>
    /// 流し込みと送信の間は true。入力欄を1つの命令が使っている間に
    /// 次の命令を録り始めると、文字が混ざる。その間の合言葉は聞き流す。
    /// </summary>
    internal bool SuppressCommands { get; set; }

    internal event Action? StatusChanged;

    // ── UI のオーブへ渡す水準 ────────────────────────────────────────
    // 認識ワーカーがチャンクごとに書いて、UI は好きなときに読む。音その
    // ものは渡さず、0〜1 の表示量と「声がある」期限だけだ。声の線は
    // 発話の切り分けと同じ VAD しきい値（部屋のノイズの3倍）を使うので、
    // マイクごとの音量差はここでも吸収される。静かな間はイベントを
    // 出さない。UI 側のタイマーは声が来たときにだけ起きて、静かになれば
    // 自分で止まるためで、常駐中の描画負荷はゼロのままになる。
    private volatile float _uiLevel;
    private long _uiVoicedUntilMs;
    private bool _uiWasVoiced;
    private long _uiEventAtMs;

    /// <summary>直近チャンクの表示量（0〜1）。静かなら 0。</summary>
    internal double UiLevel => _uiLevel;

    /// <summary>声があったと言える期限（TickCount64）。途切れの保持込み。</summary>
    internal long UiVoicedUntilMs => Volatile.Read(ref _uiVoicedUntilMs);

    /// <summary>静けさから声へ変わった瞬間だけ。ワーカーのスレッドから呼ばれる。</summary>
    internal event Action? VoiceHeard;

    private void PublishUiLevel(AudioChunk chunk)
    {
        var level = WakeMuse.Core.AuraLevels.FromRatio(chunk.Rms, _vad.Threshold);
        _uiLevel = (float)level;
        var voiced = level > 0;
        if (voiced)
        {
            Volatile.Write(ref _uiVoicedUntilMs, Environment.TickCount64 + 400);
            // 音楽が鳴っている部屋では声と静けさが細かく往復するので、
            // UI を起こすのは 300ms に1回まで（水準自体は毎チャンク新しい）
            if (!_uiWasVoiced && Environment.TickCount64 - _uiEventAtMs > 300)
            {
                _uiEventAtMs = Environment.TickCount64;
                VoiceHeard?.Invoke();
            }
        }
        _uiWasVoiced = voiced;
    }

    private void ClearUiLevel()
    {
        _uiLevel = 0;
        _uiWasVoiced = false;
        Volatile.Write(ref _uiVoicedUntilMs, 0);
    }

    /// <summary>
    /// 聞き取りを始める。モデルの取得と読み込みは裏でやり、UI は待たせない。
    /// 既に同じ設定で聞いているなら、しきい値などの軽い項目だけ差し替える。
    /// </summary>
    internal void Start(WakeOptions options)
    {
        int gen;
        lock (_lock)
        {
            _options = options;
            if (_status is WakeStatus.Listening or WakeStatus.Preparing
                && _runningSignature == options.RestartSignature)
                return;
            gen = ++_generation;
            _runningSignature = options.RestartSignature;
            SetStatusLocked(WakeStatus.Preparing, retryable: false);
        }
        _ = Task.Run(() => PrepareAndStart(gen, options));
    }

    /// <summary>
    /// マイク取得を止める。unloadModel は合言葉オフと終了のときだけ true で、
    /// モデル（数百MB）も降ろす。ミュートと通話中の一時停止ではモデルと
    /// 認識器を残し、戻るときに読み込み直しで待たせない。取得自体は
    /// どちらでも止まるので、ミュートの約束はそのまま成り立つ。
    /// </summary>
    internal void Stop(bool unloadModel, string reason)
    {
        _suspended = false;
        lock (_lock)
        {
            _generation++;
            _runningSignature = "";
            StopCaptureLocked();
            if (unloadModel) UnloadModelLocked();
            SetStatusLocked(WakeStatus.Stopped, retryable: false);
        }
        _log($"stopped ({reason}{(unloadModel ? ", model unloaded" : "")})");
    }

    /// <summary>
    /// 音声入力の間、検出だけ止める。マイク取得もモデルも認識器も
    /// そのままなので、戻るときに開き直しも列挙も作り直しも要らない。
    /// ミュートと通話は今までどおり Stop で取得自体を止める。
    /// 止めている間の音は取得側の入り口で落とし、認識ワーカーも
    /// キューに残った分を捨てるので、戻した直後に遅れて発火しない。
    /// 戻すときは認識器をリセットし、短い猶予も置く。
    /// </summary>
    internal void SetSuspended(bool suspended)
    {
        if (_suspended == suspended) return;
        _suspended = suspended;
        if (suspended) { ClearUiLevel(); _log("suspended (dictation, capture kept)"); return; }
        _ignoreUntilMs = Environment.TickCount64 + 400;
        if (_recognizer != IntPtr.Zero)
            lock (_recognizerLock) { try { VoskNative.Reset(_recognizer); } catch { /* */ } }
        _partialKey = "";
        _log("resumed (capture was kept)");
    }

    public void Dispose() => Stop(unloadModel: true, "dispose");

    private void SetStatusLocked(WakeStatus status, bool retryable)
    {
        var changed = _status != status;
        _status = status;
        _retryable = retryable;
        if (changed) StatusChanged?.Invoke();
    }

    private void Fail(int gen, string reason, bool retryable)
    {
        lock (_lock)
        {
            if (gen != _generation) return;
            StopCaptureLocked();
            _runningSignature = "";
            SetStatusLocked(WakeStatus.Unavailable, retryable);
        }
        _log($"unavailable: {reason}");
    }

    private async Task PrepareAndStart(int gen, WakeOptions options)
    {
        try
        {
            var modelPath = await EnsureModelAsync(options).ConfigureAwait(false);
            if (modelPath is null)
            {
                Fail(gen, options.AutoDownloadModel
                    ? "モデルを用意できない（取得失敗か、置き場所に無い）"
                    : $"モデルが無い。{DefaultModelDirectory()} へ {ModelName} を展開するか、設定で自動取得を入れる",
                    retryable: false);
                return;
            }

            lock (_lock)
            {
                if (gen != _generation) return;
                StopCaptureLocked();
                if (_model == IntPtr.Zero || _loadedModelPath != modelPath)
                {
                    UnloadModelLocked();
                    VoskNative.SetLogLevel(-1);
                    var started = Environment.TickCount64;
                    _model = VoskNative.ModelNew(modelPath);
                    if (_model == IntPtr.Zero)
                    {
                        _runningSignature = "";
                        SetStatusLocked(WakeStatus.Unavailable, retryable: false);
                        _log($"unavailable: Vosk がモデルを読めない ({modelPath})");
                        return;
                    }
                    _loadedModelPath = modelPath;
                    _log($"model loaded in {Environment.TickCount64 - started}ms");
                }

                // 認識器はモデルと文法が変わった回と、無い回だけ作り直す。
                // ミュート解除・通話のあと・マイクの選び直しはキャプチャだけの
                // 用事で、文法つきと語尾の2本を作り直す理由が無い。
                // 使い回しても仮説は残らない（直前の StopCaptureLocked が
                // 両方をリセットしている）。時計の方は戻さない。libvosk の
                // Reset() は時刻カウンタを0へ戻さないので、総時間を戻して
                // よいのは作り直した回だけで、それは BuildRecognizerLocked
                // の中だけがやる。聞き直しの使い捨て認識器も同じ理由でそのまま
                var recognizerSignature = options.RecognizerSignature(modelPath);
                if (_recognizer == IntPtr.Zero || _recognizerSignature != recognizerSignature)
                {
                    if (!BuildRecognizerLocked(options))
                    {
                        _runningSignature = "";
                        SetStatusLocked(WakeStatus.Unavailable, retryable: false);
                        return;
                    }
                    _recognizerSignature = recognizerSignature;
                }
                else _log("recognizer reused (model and grammar unchanged)");

                if (!StartCaptureLocked(gen, options))
                {
                    _runningSignature = "";
                    SetStatusLocked(WakeStatus.Unavailable, retryable: true);
                    return;
                }

                _ignoreUntilMs = Environment.TickCount64 + Math.Clamp(options.ResumeGraceMs, 0, 10000);
                _partialKey = "";
                SetStatusLocked(WakeStatus.Listening, retryable: false);
            }
        }
        catch (DllNotFoundException ex)
        {
            // libvosk.dll が exe の隣に無い。フォルダごと入れ替えず exe だけ
            // コピーしたときにここへ来るので、原因が分かる文面にする。
            Fail(gen, $"libvosk.dll が exe の隣に無い（ビルド出力のフォルダごと入れ替える）: {ex.Message}", retryable: false);
        }
        catch (Exception ex)
        {
            Fail(gen, ex.Message, retryable: true);
        }
    }

    /// <summary>
    /// 文法つき認識器を作る。0.3.38 の libvosk には vosk_recognizer_set_grm が
    /// 無い（DLL のエクスポートで確認）ので、表記ゆれを変えたら作り直す。
    /// 語彙に無い語を含む句は落として件数だけ記録する。全部落ちたら失敗。
    /// </summary>
    private bool BuildRecognizerLocked(WakeOptions options)
    {
        // 途中で転んだ回に、古い署名が「今の認識器のもの」として残らないように
        _recognizerSignature = "";
        var buildStarted = Environment.TickCount64;
        lock (_recognizerLock)
        {
            if (_recognizer != IntPtr.Zero)
            {
                VoskNative.RecognizerFree(_recognizer);
                _recognizer = IntPtr.Zero;
            }
        }

        var wake = UsablePhrases(options.Phrases);
        var decoys = UsablePhrases(options.Decoys);
        var dropped = options.Phrases.Count(p => p.Trim().Length > 0) - wake.Count
            + options.Decoys.Count(p => p.Trim().Length > 0) - decoys.Count;
        if (wake.Count == 0)
        {
            _log("unavailable: 合言葉がモデルの語彙に1つも無い（表記ゆれを見直す）");
            return false;
        }

        // ここが2026-12-18まで合言葉が一度も発火しなかった主犯。
        // JsonSerializer の既定エンコーダーは日本語を \u30DF\u30E5... と
        // エスケープするが、libvosk の文法パーサーは \u エスケープを
        // 解釈せず、その文字列のまま語彙を引いて全部
        // "Ignoring word missing in vocabulary" で捨てる。結果、文法に
        // 残るのは [unk] だけになり、どんな声でも [unk] にしかならない。
        // FindWord の事前確認は素の日本語で引くので通ってしまい、
        // ログは "recognizer ready (wake=2 decoys=10 dropped=0)" と
        // 正常に見えていた。合成音声を直接流して初めて見えた。
        // だから文法は必ず素の UTF-8 で書き、実際に渡した中身をログへ残す。
        var grammar = JsonSerializer.Serialize(
            wake.Concat(decoys).Concat(new[] { "[unk]" }).Distinct(StringComparer.Ordinal).ToArray(),
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        _grammar = grammar;
        _recognizer = CreateGrammarRecognizer();
        if (_recognizer == IntPtr.Zero)
        {
            _log("unavailable: 文法つき認識器を作れない（モデルが lookahead 形式でない可能性）");
            return false;
        }
        // 認識器が新しくなった回だけ、流した総時間を0へ戻す
        _recognizerClock.ResetForNewRecognizer();

        // 語尾を見る文法なし認識器。合言葉用の文法のままでは、続きの発話は
        // 全部 [unk] に寄せられて「けど」も「から」も出てこない。
        // 0.3.38 には文法を外す口が無いので、認識器をもう1本持つ。
        // モデルは共有するので94MBを読み直すことはなく、作るのは一瞬。
        // 回すのは合言葉のあとの発話の間だけで、常時聞き取りでは触らない。
        lock (_recognizerLock)
        {
            if (_tailRecognizer != IntPtr.Zero)
            {
                VoskNative.RecognizerFree(_tailRecognizer);
                _tailRecognizer = IntPtr.Zero;
            }
            var started = Environment.TickCount64;
            _tailRecognizer = VoskNative.RecognizerNew(_model, SampleRate);
            if (_tailRecognizer != IntPtr.Zero)
            {
                VoskNative.SetWords(_tailRecognizer, 1);
                VoskNative.SetPartialWords(_tailRecognizer, 1);
                VoskNative.SetMaxAlternatives(_tailRecognizer, 0);
            }
            _log(_tailRecognizer != IntPtr.Zero
                ? $"tail recognizer ready in {Environment.TickCount64 - started}ms"
                : "tail recognizer unavailable (語尾なしの長さだけの判定で動く)");
        }
        _log($"recognizer ready in {Environment.TickCount64 - buildStarted}ms (wake={wake.Count} decoys={decoys.Count} dropped={dropped}) grammar={grammar}");
        return true;
    }

    /// <summary>
    /// 今の文法で認識器を1本作る。常時側と聞き直しで共通。
    /// 聞き直しは常時側へ区間を流し直さない。その後の常時側の状態が
    /// 区間の音で汚れて、続く声の判定がずれるためで、しかも認識器を
    /// 使い回すと Reset() でも時刻が累積したままになる。作成は
    /// 実測0〜1msなので、そのつど作って捨てるのが一番確実だ。
    /// 呼び出し側が _recognizerLock を持つか、モデルが動かない場面で呼ぶ。
    /// </summary>
    private IntPtr CreateGrammarRecognizer()
    {
        if (_model == IntPtr.Zero || _grammar.Length == 0) return IntPtr.Zero;
        var r = VoskNative.RecognizerNewGrammar(_model, SampleRate, _grammar);
        if (r != IntPtr.Zero)
        {
            VoskNative.SetWords(r, 1);
            VoskNative.SetPartialWords(r, 1);
            VoskNative.SetMaxAlternatives(r, 0);
        }
        return r;
    }

    private List<string> UsablePhrases(IReadOnlyList<string> phrases) =>
        phrases.Select(p => string.Join(" ", Tokens(p)))
            .Where(p => p.Length > 0)
            .Where(p => Tokens(p).All(t => VoskNative.FindWord(_model, t) >= 0))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static string[] Tokens(string phrase) =>
        phrase.Split(new[] { ' ', '　', '\t' }, StringSplitOptions.RemoveEmptyEntries);

    // ── マイク取得 ────────────────────────────────────────────────────────

    /// <summary>
    /// マイクを開く。まず覚えている直近のデバイスを1台だけ引き、使えない
    /// 回だけ従来の全列挙へ落ちる。列挙は実機で数百msかかるのに、ミュート
    /// 解除や通話のあとの再開では答えがほぼ毎回同じ1台だった。
    ///
    /// 写しが古くなる条件は全部ここで手当てする。設定IDが変わった回、
    /// 実マイク優先の前提が変わった回、死んでいる扱いの回は写しを使わない。
    /// 抜けていた・無効になっていた・録音側でなかった回と、開くのに転んだ
    /// 回は、その場で全列挙へ落ちる。音が来ない回は今まで通り1.5秒の無音
    /// 判定が乗り換えるので、開けたのに無音のデバイスを掴み続けることはない。
    /// </summary>
    private bool StartCaptureLocked(int gen, WakeOptions options)
    {
        var preferPhysical = CurrentSensitivity().PreferPhysicalMic && !options.PreferredMicIsExplicit;
        var pickStarted = Environment.TickCount64;
        var remembered = RememberedDeviceLocked(options, preferPhysical);
        if (remembered is not null)
        {
            var rememberedId = _lastCaptureDevice!.Id;
            if (TryStartCaptureLocked(gen, options, remembered, preferPhysical,
                    "remembered", Environment.TickCount64 - pickStarted))
                return true;
            // 開くのに転んだ1台は、列挙し直しても先頭に来ることが多い。
            // 他の候補が居る回はそちらへ回す（居なければ同じ1台をもう一度試す）
            return StartEnumeratedCaptureLocked(gen, options, preferPhysical, rememberedId);
        }
        return StartEnumeratedCaptureLocked(gen, options, preferPhysical, failedId: null);
    }

    /// <summary>
    /// 写しのデバイスが今もそのまま使えるなら、その1台だけを引いて返す。
    /// 使えない理由が「設定が変わった」だけの回は黙って null を返し、
    /// デバイス側の事情で落ちた回だけログに残す。
    /// </summary>
    private MMDevice? RememberedDeviceLocked(WakeOptions options, bool preferPhysical)
    {
        var last = _lastCaptureDevice;
        if (last is null
            || !string.Equals(last.RequestedId.Trim(), (options.CaptureDeviceId ?? "").Trim(),
                StringComparison.OrdinalIgnoreCase)
            || last.PreferPhysical != preferPhysical
            || (_deadUntilMs.TryGetValue(last.Id, out var until) && until > Environment.TickCount64))
            return null;
        MMDevice? device = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDevice(last.Id);
            // GetDevice は抜けたデバイスでも殻を返すことがある。開く前に、
            // 今も使える状態で、録音側であることを確かめる
            if (device.State == DeviceState.Active && device.DataFlow == DataFlow.Capture)
                return device;
            _log($"remembered mic is no longer usable ({last.FriendlyName}, state={device.State} flow={device.DataFlow}), enumerating");
        }
        catch (Exception ex)
        {
            _log($"remembered mic could not be opened ({last.FriendlyName}: {ex.Message}), enumerating");
        }
        try { device?.Dispose(); } catch { /* */ }
        return null;
    }

    /// <summary>従来の全列挙。候補順の先頭から、死んでいる扱いを飛ばして掴む。</summary>
    private bool StartEnumeratedCaptureLocked(int gen, WakeOptions options, bool preferPhysical,
        string? failedId)
    {
        var pickStarted = Environment.TickCount64;
        List<MMDevice> candidates;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            candidates = CandidateDevices(enumerator, options.CaptureDeviceId, preferPhysical);
        }
        catch (Exception ex)
        {
            _log($"unavailable: マイクを開けない: {ex.Message}");
            return false;
        }
        var pool = failedId is not null
            && candidates.Any(d => !string.Equals(d.ID, failedId, StringComparison.OrdinalIgnoreCase))
                ? candidates.Where(d => !string.Equals(d.ID, failedId, StringComparison.OrdinalIgnoreCase)).ToList()
                : candidates;
        var now = Environment.TickCount64;
        var device = pool.FirstOrDefault(d =>
            !(_deadUntilMs.TryGetValue(d.ID, out var until) && until > now));
        // 全部「死んでいる」扱いなら、避けるのをやめて先頭から試し直す。
        // 聞けないまま固まるより、無音かもしれないマイクを開く方がましだ。
        if (device is null && pool.Count > 0)
        {
            _deadUntilMs.Clear();
            device = pool[0];
        }
        foreach (var d in candidates)
            if (!ReferenceEquals(d, device)) d.Dispose();
        if (device is null)
        {
            _log("unavailable: 録音デバイスが無い");
            return false;
        }
        return TryStartCaptureLocked(gen, options, device, preferPhysical,
            "enumerated", Environment.TickCount64 - pickStarted);
    }

    /// <summary>
    /// 決まった1台を開く。転んだ回は後始末まで済ませて false を返すので、
    /// 呼び出し側はそのまま次の手を打てる。
    /// </summary>
    private bool TryStartCaptureLocked(int gen, WakeOptions options, MMDevice device,
        bool preferPhysical, string via, long pickMs)
    {
        _device = device;
        var openStarted = Environment.TickCount64;
        try
        {
            var queue = new BlockingCollection<AudioChunk>(128);
            _queue = queue;
            var capture = new WasapiCapture(_device, useEventSync: false, audioBufferMillisecondsLength: 50)
            {
                ShareMode = AudioClientShareMode.Shared,
            };
            var wf = capture.WaveFormat;
            var resampler = new MonoResampler(wf, SampleRate);
            var agc = new AutoGain();
            var filter = new WakeAudioFilter(SampleRate);
            var sensitivity = CurrentSensitivity();
            var sensitivityReadMs = Environment.TickCount64;
            var deviceId = _device.ID;
            var deviceName = _device.FriendlyName;
            var captureStartMs = Environment.TickCount64;
            // 音の時刻。サンプル数から数えるので、認識が遅れても
            // 無音の長さは狂わない。認識器の語ごとの時刻もこの物差しへ直す
            var audioClock = 0L;
            _audioClockMs = 0;
            // 認識器の物差しは戻さない。音の時刻は0へ戻るが認識器の時刻は
            // 累積したままで、最初のチャンクで起点が合い直る
            _lastChunkEndMs = 0;
            var rawPeak = 0.0;
            var signalChecked = false;
            capture.DataAvailable += (_, e) =>
            {
                if (_suspended || e.BytesRecorded <= 0) return;
                try
                {
                    var chunkPeak = RawPeak(e.Buffer, e.BytesRecorded, wf);
                    if (chunkPeak > rawPeak) rawPeak = chunkPeak;
                    _peakHold = Math.Max(chunkPeak, _peakHold * 0.98);
                    var t = Environment.TickCount64;

                    // 開いて1.5秒たっても1サンプルも動いていなければ、その
                    // デバイスは音を運んでいない。静かな部屋の本物のマイクでも
                    // ノイズで必ず動くので、ここは誤判定しない。次の候補へ移る。
                    if (!signalChecked && t - captureStartMs >= 1500)
                    {
                        signalChecked = true;
                        if (rawPeak == 0)
                        {
                            _log($"dead device: {deviceName} は1.5秒で1サンプルも動かない。次のマイクへ移る");
                            _ = Task.Run(() => SwitchAwayFromDeadDevice(gen, deviceId));
                            return;
                        }
                        _log($"signal ok ({deviceName}, peak={rawPeak.ToString("0.0000", CultureInfo.InvariantCulture)} in first 1.5s)");
                    }

                    // 声らしい大きさが来たら、10秒に1回だけ水準を残す。
                    // 「言ったのに発火しない」ときに、音が届いていたかどうかは
                    // この行が無いと分からない（前回はそれで原因が割れなかった）。
                    if (chunkPeak > 0.01 && t - _lastLevelLogMs > 10000)
                    {
                        _lastLevelLogMs = t;
                        _log($"level peak={chunkPeak.ToString("0.000", CultureInfo.InvariantCulture)} gain={_lastGain.ToString("0.0", CultureInfo.InvariantCulture)}");
                    }

                    var pcm = resampler.Convert(e.Buffer, e.BytesRecorded, 1.0);
                    // 増幅前の水準。声と無音の切り分けはこちらでやる。
                    // 増幅後の PCM で切ると、無音時に32倍まで持ち上がった
                    // 部屋のノイズを声と読む
                    var (rawRms, rawPcmPeak) = PcmLevel(pcm);
                    // 聞き直しは処理前の生音から整え直す。増幅済みの音へ
                    // 高域の棚を重ねても、落ちた回は戻らなかった（実測）
                    var rawPcm = (byte[])pcm.Clone();
                    filter.HighPassInPlace(pcm);
                    if (t - sensitivityReadMs > 2000)
                    {
                        sensitivityReadMs = t;
                        sensitivity = CurrentSensitivity();
                    }
                    // マイクごとの音量差はここで吸収する。SoloCast 2 は
                    // エンドポイントが +2.3dB、StreamCam は +40dB で、38dBも
                    // 違う。素のまま Vosk へ渡すと小さい方は雑音に埋もれる
                    // （合成音声では、ピーク0.02で信頼度0.62、雑音つきだと
                    // 認識そのものが出なかった）。
                    agc.Apply(pcm, _options?.InputGain ?? 1.0, sensitivity.MaxGain);
                    _lastGain = agc.Gain;
                    // 認識が追いつかないほど溜まったら古い音は捨てる。
                    // 合言葉は「今言ったこと」に反応するもので、数秒前の音を
                    // 律儀に処理しても遅れが増えるだけだ。
                    if (pcm.Length == 0) return;
                    var durationMs = Math.Max(1, (int)Math.Round(pcm.Length / 2.0 * 1000 / SampleRate));
                    var chunk = new AudioChunk(pcm, audioClock, durationMs, rawRms, rawPcmPeak, rawPcm);
                    audioClock += durationMs;
                    _audioClockMs = audioClock;
                    if (!queue.IsAddingCompleted && !queue.TryAdd(chunk))
                    {
                        // 認識が追いつかずに落とした音がある。時刻は進めた
                        // ままにするので、無音の長さは実時間と合ったままになる
                    }
                }
                catch { /* 1チャンクの変換失敗で聞き取りを落とさない */ }
            };
            capture.RecordingStopped += (_, e) =>
            {
                // デバイスが抜けた・既定が変わった等。自分で止めた場合は
                // 世代が進んでいるので、ここでは何もしない。
                if (e.Exception is not null)
                    Fail(gen, $"マイク取得が止まった: {e.Exception.Message}", retryable: true);
            };
            _capture = capture;
            _worker = Task.Run(() => RecognizeLoop(gen, queue));
            capture.StartRecording();
            // 実際に掴めたものだけを直近として残す。通話側と次の再開は
            // これを読む（停止後も読めるよう、デバイス自体ではなく写し）
            _lastCaptureDevice = new CaptureDeviceSnapshot(
                deviceId, deviceName, (options.CaptureDeviceId ?? "").Trim(), preferPhysical);
            _log($"listening ({deviceName}, {wf.SampleRate}Hz {wf.Channels}ch {wf.Encoding} {wf.BitsPerSample}bit -> {SampleRate}Hz mono, via={via} pick={pickMs}ms open={Environment.TickCount64 - openStarted}ms)");
            return true;
        }
        catch (Exception ex)
        {
            // 覚えていた1台で転んだ回は、このあと全列挙へ落ちて聞き取りが
            // 立つことがある。だからここでは unavailable とは書かない
            _log($"マイクを開けない (via={via}): {ex.Message}");
            // 開けなかったデバイスが直近に残っていると、通話側がもう一度
            // 同じものを掴みに行く。破棄の前に写しだけ落としておく
            try
            {
                if (_device is not null && _lastCaptureDevice is not null
                    && string.Equals(_lastCaptureDevice.Id, _device.ID, StringComparison.OrdinalIgnoreCase))
                    _lastCaptureDevice = null;
            }
            catch { /* IDも読めない回は写しをそのままにする */ }
            StopCaptureLocked();
            return false;
        }
    }

    /// <summary>
    /// 音を運んでいないデバイスから次の候補へ移る。マイクのコールバックの
    /// 中ではやらない（取得の停止がコールバックの完了を待つため）。
    /// </summary>
    private void SwitchAwayFromDeadDevice(int gen, string deviceId)
    {
        lock (_lock)
        {
            if (gen != _generation || _device?.ID != deviceId) return;
            var options = _options;
            if (options is null) return;
            _deadUntilMs[deviceId] = Environment.TickCount64 + 30 * 60 * 1000;
            // 死んだと分かったものを直近に残さない。移った先が掴めた時点で
            // 書き替わるが、移るのに転んだ回に古い写しが残ると通話側が
            // 無音のデバイスを掴みに行く
            if (_lastCaptureDevice is not null
                && string.Equals(_lastCaptureDevice.Id, deviceId, StringComparison.OrdinalIgnoreCase))
                _lastCaptureDevice = null;
            var newGen = ++_generation;
            StopCaptureLocked();
            if (!StartCaptureLocked(newGen, options))
            {
                _runningSignature = "";
                SetStatusLocked(WakeStatus.Unavailable, retryable: true);
                return;
            }
            // 乗り換え直後のクリック音だけ避ける。復帰の猶予（1.2秒）を
            // もう一度置くと、呼びかけの1回目を落とすことになる。
            _ignoreUntilMs = Environment.TickCount64 + 300;
            _partialKey = "";
            SetStatusLocked(WakeStatus.Listening, retryable: false);
        }
    }

    /// <summary>
    /// 録音デバイスの候補を、試す順に並べる。先頭はミキサーで選んでいる
    /// もの（配信のマイクと合言葉のマイクを揃えたい）、次が Windows の既定、
    /// そのあとは専用マイク → カメラのマイク → 仮想デバイスの順。
    ///
    /// 仮想を後ろへ回すのは、NGENUITY や NVIDIA Broadcast の仮想マイクは
    /// アプリ側の状態次第で無音を流し続けるからだ。実機ではミキサーの選択も
    /// 既定も NGENUITY の仮想で、音は1サンプルも来ていなかった。先頭の
    /// ままにはするが、無音だと分かった時点で本物のマイクへ移れるように、
    /// 候補は全部持っておく。
    /// </summary>
    private static List<MMDevice> CandidateDevices(MMDeviceEnumerator enumerator, string preferredId,
        bool preferPhysical = true)
    {
        var active = new List<MMDevice>();
        try { active.AddRange(enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)); }
        catch { /* 列挙できないときは既定だけ試す */ }

        string? defaultId = null;
        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            defaultId = def.ID;
            if (active.Count == 0)
                return new List<MMDevice> { enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia) };
        }
        catch { /* 既定が無い環境 */ }

        // 並べ替え自体は名前とIDだけの純粋な部品。仮想マイクを実マイクの
        // 後ろへ回す理由と条件は CaptureDeviceOrder に書いてある
        return CaptureDeviceOrder.Order(active, d => d.ID,
            d => { try { return d.FriendlyName ?? ""; } catch { return ""; } },
            preferredId, defaultId, preferPhysical);
    }

    /// <summary>生バッファのピーク（0〜1）。変換前の値で見るので、増幅で水増しされない。</summary>
    private static double RawPeak(byte[] buffer, int bytes, WaveFormat wf)
    {
        var peak = 0.0;
        if (wf.Encoding == WaveFormatEncoding.IeeeFloat && wf.BitsPerSample == 32)
        {
            for (var i = 0; i + 4 <= bytes; i += 4)
            {
                var v = Math.Abs(BitConverter.ToSingle(buffer, i));
                if (!float.IsNaN(v) && v > peak) peak = v;
            }
        }
        else if (wf.BitsPerSample == 16)
        {
            for (var i = 0; i + 2 <= bytes; i += 2)
            {
                var v = Math.Abs((short)(buffer[i] | (buffer[i + 1] << 8))) / 32768.0;
                if (v > peak) peak = v;
            }
        }
        else
        {
            // 想定外の形式では「動いているかどうか」だけ見る。
            for (var i = 0; i < bytes; i++)
                if (buffer[i] != 0) return 0.001;
        }
        return peak;
    }

    /// <summary>16bit PCM の RMS とピーク（0〜1）。</summary>
    private static (double Rms, double Peak) PcmLevel(byte[] pcm)
    {
        if (pcm.Length < 2) return (0, 0);
        double sum = 0, peak = 0;
        var n = pcm.Length / 2;
        for (var i = 0; i < n; i++)
        {
            var v = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8)) / 32768.0;
            sum += v * v;
            peak = Math.Max(peak, Math.Abs(v));
        }
        return (Math.Sqrt(sum / n), peak);
    }

    /// <summary>
    /// 入力水準を Vosk が読みやすい大きさへ寄せる、簡単なコンプレッサー。
    ///
    /// チャンク（50ms）ごとに、そのチャンク自身のピークを含めて包絡を
    /// 更新するので、言い始めの1チャンク目から既に適正な増幅が掛かる。
    /// 合言葉は半秒ほどしかないので、ゆっくり追従する AGC では間に合わない。
    /// 包絡は1チャンクで3%ずつ落ちるので、言い終わって数秒で元の感度へ戻る。
    /// 無音時の増幅は32倍で頭打ちにする。16倍では、ベッドから離れた声
    /// （生ピーク数千分の一）が Vosk の読みやすい水準に届かなかった。
    /// 設定の入力増幅はこの上への倍率として残す。
    /// </summary>
    private sealed class AutoGain
    {
        private double _envelope;
        public double Gain { get; private set; } = 1;

        public void Apply(byte[] pcm, double userGain, double maxGain = 64)
        {
            if (pcm.Length < 2) return;
            var peak = 0.0;
            for (var i = 0; i + 2 <= pcm.Length; i += 2)
            {
                var v = Math.Abs((short)(pcm[i] | (pcm[i + 1] << 8))) / 32768.0;
                if (v > peak) peak = v;
            }
            _envelope = Math.Max(peak, _envelope * 0.97);
            Gain = Math.Clamp(0.40 / Math.Max(_envelope, 0.002), 0.4, Math.Clamp(maxGain, 4, 256))
                * Math.Clamp(userGain, 0.1, 8);
            if (Math.Abs(Gain - 1) < 0.01) return;
            for (var i = 0; i + 2 <= pcm.Length; i += 2)
            {
                var v = (short)(pcm[i] | (pcm[i + 1] << 8));
                var o = (short)Math.Clamp(Math.Round(v * Gain), -32768, 32767);
                pcm[i] = (byte)(o & 0xFF);
                pcm[i + 1] = (byte)((o >> 8) & 0xFF);
            }
        }
    }

    private void StopCaptureLocked()
    {
        var started = Environment.TickCount64;
        var hadCapture = _capture is not null;
        // 先にマイクを止める。ミュートの約束は「取得自体を止める」なので、
        // 認識ワーカーの後始末より先にここが済んでいなければならない。
        if (_capture is not null)
        {
            try { if (_capture.CaptureState != CaptureState.Stopped) _capture.StopRecording(); }
            catch { /* */ }
            try { _capture.Dispose(); } catch { /* */ }
            _capture = null;
        }
        try { _queue?.CompleteAdding(); } catch { /* */ }
        _queue = null;
        _worker = null;
        try { _device?.Dispose(); } catch { /* */ }
        _device = null;
        if (_recognizer != IntPtr.Zero)
        {
            // ワーカーがまだ AcceptWaveform の中かもしれない。認識器を
            // 解放するのはモデルを降ろすときと作り直すときだけにして、
            // ここでは状態のリセットに留める（世代が進めばワーカーは抜ける）。
            lock (_recognizerLock)
            {
                try { VoskNative.Reset(_recognizer); } catch { /* */ }
            }
        }
        _partialKey = "";
        _utterance = null;
        _segments.Reset();
        _ring.Clear();
        _vad.ResetHangover();
        ResetTailRecognizer();
        ClearUiLevel();
        // 止める側の重さも実機ログで見られるように。認識器のリセットは
        // ワーカーの聞き直し1本分を待つことがあるので、ここが長い回は
        // redecode の decode= と並べて読む
        if (hadCapture) _log($"capture stopped in {Environment.TickCount64 - started}ms");
    }

    private void ResetTailRecognizer()
    {
        if (_tailRecognizer == IntPtr.Zero) return;
        lock (_recognizerLock)
        {
            try { VoskNative.Reset(_tailRecognizer); } catch { /* */ }
        }
    }

    private void UnloadModelLocked()
    {
        lock (_recognizerLock)
        {
            if (_recognizer != IntPtr.Zero)
            {
                try { VoskNative.RecognizerFree(_recognizer); } catch { /* */ }
                _recognizer = IntPtr.Zero;
            }
            if (_tailRecognizer != IntPtr.Zero)
            {
                try { VoskNative.RecognizerFree(_tailRecognizer); } catch { /* */ }
                _tailRecognizer = IntPtr.Zero;
            }
            _grammar = "";
            _recognizerSignature = "";
        }
        _utterance = null;
        _ring.Clear();
        if (_model != IntPtr.Zero)
        {
            try { VoskNative.ModelFree(_model); } catch { /* */ }
            _model = IntPtr.Zero;
            _loadedModelPath = "";
        }
    }

    // ── 認識と検出 ────────────────────────────────────────────────────────

    private void RecognizeLoop(int gen, BlockingCollection<AudioChunk> queue)
    {
        // 認識器はこの世代の間だけ使う。作り直しはロックの下で起きるが、
        // ワーカーは世代を見て抜けるので、古い認識器を掴んだまま回らない。
        IntPtr recognizer;
        lock (_lock) recognizer = _recognizer;
        if (recognizer == IntPtr.Zero) return;

        foreach (var chunk in queue.GetConsumingEnumerable())
        {
            if (gen != Volatile.Read(ref _generation)) return;
            // 音声入力で検出を止めている間は、チャンクをそのまま捨てる。
            // 取得側でも入り口で落としているが、止める直前にキューへ
            // 入った分がここに残る。それを律儀に認識すると、音声入力の
            // 開始直前に言った合言葉や、止めた瞬間に残っていた音で
            // 遅れて発火する。リングにも VAD にも入れず、キューを
            // 空にするところまでが「止める」の仕事だ
            if (_suspended) continue;
            var options = _options;
            if (options is null) return;
            try
            {
                _lastChunkEndMs = chunk.EndMs;
                _ring.Add(chunk);
                PublishUiLevel(chunk);

                // 合言葉のあとの発話を録っている間は、合言葉の認識は止める。
                // 不応期もあるし、発話の中の「ミューズ」で二重に発火させる
                // 意味が無い。音は録音と語尾の認識器へだけ渡す
                if (_utterance is not null)
                {
                    FeedUtterance(chunk, options);
                    continue;
                }

                _vad.Learn(chunk.Rms);
                string json;
                string source;
                lock (_recognizerLock)
                {
                    // 世代の確認をロックの中でやる。停止側は世代を進めてから
                    // リセット／解放するので、解放済みの認識器には触らない。
                    if (gen != Volatile.Read(ref _generation)) return;
                    // 流す直前に起点を今のチャンクへ合わせる。発話の間の
                    // 停止も、落としたチャンクも、ここで吸収される
                    _recognizerClock.NoteFeed(chunk.StartMs, chunk.Pcm.Length);
                    if (VoskNative.AcceptWaveform(recognizer, chunk.Pcm, chunk.Pcm.Length) != 0)
                    {
                        json = VoskNative.Result(recognizer);
                        source = "final";
                    }
                    else if (options.UsePartial)
                    {
                        json = VoskNative.PartialResult(recognizer);
                        source = "partial";
                    }
                    else continue;
                }
                if (source == "final") _partialKey = "";
                Check(json, source, options);
                // 常時側が拾わなかった発話区間だけ、整えて聞き直す。
                // 検出した回は発話の録音に入っているので、ここへは来ない
                if (_utterance is null) TrackSegment(chunk, options);
            }
            catch (Exception ex)
            {
                Fail(gen, $"認識で失敗: {ex.Message}", retryable: true);
                return;
            }
        }
    }

    // ── 合言葉のあとの発話 ────────────────────────────────────────────────

    /// <summary>
    /// 検出の直後。ここでは通話も命令も決めない。リングバッファから
    /// 録音を組み立てて、続きがあるかどうかを見るところまでが仕事だ。
    ///
    /// 合言葉の末尾は Vosk の語ごとの時刻を第一候補にする。ただし部分結果の
    /// 時刻は言い終わる前に出るので後ろへずれうるし、語ごとの出力が無い
    /// 版では取れない。そのときはリングの水準から、検出の手前で最後に
    /// 声が途切れた所を探す。どちらでも、録音の頭には余裕を持たせてある。
    /// </summary>
    private void BeginUtterance(double confidence, string source, double wakeEndSec, WakeOptions options, long wakeEndMsOverride = -1)
    {
        var now = _lastChunkEndMs;
        long wakeEnd;
        string how;
        var fromVosk = _recognizerClock.ToAudioMs(wakeEndSec);
        if (wakeEndMsOverride >= 0)
        {
            wakeEnd = Math.Min(wakeEndMsOverride, now);
            how = "redecode";
        }
        else if (fromVosk > now - 2500 && fromVosk <= now + 200)
        {
            wakeEnd = Math.Min(fromVosk, now);
            how = "vosk";
        }
        else
        {
            wakeEnd = WakeEndFromLevels(now);
            how = $"levels(vosk={fromVosk})";
        }

        var config = Endpointing?.Invoke() ?? EndpointingConfig.Defaults;
        var tracker = new UtteranceTracker(
            config, _vad, wakeEnd, _ring.Chunks,
            continuationWaitMs: options.ContinuationWaitMs);
        _utterance = new UtteranceSession
        {
            Tracker = tracker,
            Confidence = confidence,
            Source = source,
            DetectedWallMs = Environment.TickCount64,
        };

        // 語尾の認識器へは、録音の頭から今までの分を先に流す。検出の時点で
        // 続きが始まっている回でも、語尾の判定が頭から揃う
        ResetTailRecognizer();
        foreach (var c in tracker.Chunks) FeedTail(c, force: false);
        _log($"utterance begin wakeEnd={wakeEnd} how={how} now={now} "
             + $"ring={_ring.OldestMs}..{_ring.NewestMs} "
             + $"floor={_vad.Floor.ToString("0.0000", CultureInfo.InvariantCulture)} "
             + $"threshold={_vad.Threshold.ToString("0.0000", CultureInfo.InvariantCulture)} "
             + $"scale={config.Scale.ToString("0.00", CultureInfo.InvariantCulture)} {tracker.Describe()}");
        SettleUtterance(options);
    }

    /// <summary>
    /// 水準から合言葉の末尾を探す。検出の手前で声がまとまって途切れた
    /// 最後の所。見つからなければ検出の少し前を末尾とみなす。
    /// </summary>
    private long WakeEndFromLevels(long now)
    {
        var chunks = _ring.Chunks;
        // 後ろから見て、150ms以上の無音が最初に出た所が合言葉と続きの境目
        var quiet = 0L;
        for (var i = chunks.Count - 1; i >= 0; i--)
        {
            if (_vad.IsLoud(chunks[i]))
            {
                if (quiet >= 150) return chunks[i].EndMs;
                quiet = 0;
            }
            else quiet += chunks[i].DurationMs;
            if (now - chunks[i].StartMs > 2000) break;
        }
        return Math.Max(0, now - 300);
    }

    private void FeedUtterance(AudioChunk chunk, WakeOptions options)
    {
        var session = _utterance;
        if (session is null) return;
        session.Tracker.Add(chunk);
        FeedTail(chunk, force: false);

        // 無音の間も語尾を見直す。Vosk の途中結果は無音の開始時点では
        // 語尾まで届いていないことがあり、あとから「けど」が出てくる。
        // 声が続いている間は締切が自然に後ろへ動くので、見直す必要は無い
        var tracker = session.Tracker;
        if (tracker.State == UtteranceState.Recording
            && tracker.NowMs - tracker.LastSpeechEndMs > 100
            && tracker.NowMs - session.LastTailCheckMs >= 100)
        {
            session.LastTailCheckMs = tracker.NowMs;
            ReadTail(session);
        }
        SettleUtterance(options);
    }

    private void FeedTail(AudioChunk chunk, bool force)
    {
        var session = _utterance;
        if (session is null || session.TailUnavailable || _tailRecognizer == IntPtr.Zero) return;
        try
        {
            string? final = null;
            lock (_recognizerLock)
            {
                if (VoskNative.AcceptWaveform(_tailRecognizer, chunk.Pcm, chunk.Pcm.Length) != 0)
                    final = VoskNative.Result(_tailRecognizer);
            }
            // 無音で確定へ倒れると途中結果は空になる。確定した分は捨てずに
            // 語尾として持っておく（2026-12-19 の実測でここが危ないと分かっている）
            if (final is not null)
            {
                var text = string.Join(" ", ParseWords(final, "final").Select(w => w.Word));
                if (text.Trim().Length > 0)
                {
                    session.TailText = (session.TailText + " " + text).Trim();
                    session.Tracker.NoteTail(session.TailText);
                }
            }
        }
        catch (Exception ex)
        {
            // 語尾が取れなくても長さだけの判定で動く。発話を落とす理由にはしない
            session.TailUnavailable = true;
            _log("tail recognizer failed: " + ex.Message);
        }
    }

    private void ReadTail(UtteranceSession session)
    {
        if (session.TailUnavailable || _tailRecognizer == IntPtr.Zero) return;
        try
        {
            string json;
            lock (_recognizerLock) json = VoskNative.PartialResult(_tailRecognizer);
            var text = string.Join(" ", ParseWords(json, "partial").Select(w => w.Word));
            if (text.Trim().Length == 0) return;
            session.Tracker.NoteTail((session.TailText + " " + text).Trim());
        }
        catch { session.TailUnavailable = true; }
    }

    /// <summary>
    /// 分岐が決まったら知らせる。録音の見た目は続きが決まった瞬間に出し、
    /// 通話と命令はそれぞれ決まった時点で1回だけ。
    /// </summary>
    private void SettleUtterance(WakeOptions options)
    {
        var session = _utterance;
        if (session is null) return;
        var tracker = session.Tracker;

        if (tracker.ReadyForPickedChime)
        {
            // 先に判定から外してから鳴らしてもらう。順番が逆だと、
            // 回り込んだ反応音を続きと読む回が出る
            tracker.NoteChime(tracker.NowMs);
            _log($"utterance picked-chime {tracker.Describe()}");
            ContinuationWaiting?.Invoke();
        }
        if (tracker.State == UtteranceState.Recording && !session.AnnouncedRecording)
        {
            session.AnnouncedRecording = true;
            _log($"utterance recording {tracker.Describe()}");
            CommandRecording?.Invoke();
            return;
        }
        if (tracker.State is not (UtteranceState.Done or UtteranceState.WakeOnly)) return;

        _utterance = null;
        ResetTailRecognizer();
        // 合言葉の認識器は発話の間止めていた。途中の仮説はリセットで
        // 捨てるが、時刻カウンタは Reset() では戻らない。起点は次の
        // チャンクを流すときに流した総時間から合い直るので、ここでは触らない
        lock (_recognizerLock)
        {
            try { if (_recognizer != IntPtr.Zero) VoskNative.Reset(_recognizer); } catch { /* */ }
        }
        _partialKey = "";
        // 不応期は短く。言い終わった直後に次の命令を言うのは普通の使い方で、
        // 通話を始める前提の5秒を残すと2つ目が聞き流される。反応音の
        // 回り込みだけ避ければ足りる
        _ignoreUntilMs = Environment.TickCount64
            + (tracker.State == UtteranceState.WakeOnly ? 2000 : 600);

        if (tracker.State == UtteranceState.WakeOnly)
        {
            _log($"utterance wake-only {tracker.Describe()}");
            WakeOnly?.Invoke(session.Confidence, session.Source, session.DetectedWallMs);
            return;
        }
        var pcm = tracker.BuildPcm(SampleRate);
        _log($"utterance done {tracker.Describe()} pcmMs={pcm.Length * 1000L / (SampleRate * 2)}");
        CommandRecorded?.Invoke(new RecordedUtterance(
            pcm, tracker.SpeechMs, tracker.Describe(),
            session.DetectedWallMs, tracker.HitMaxUtterance));
    }

    private void Check(string json, string source, WakeOptions options)
    {
        var words = ParseWords(json, source);

        // 確定した語のうち、文法の語（合言葉と当て馬）に当たった分だけ残す。
        // 文法が合言葉周辺に絞られているので、これは聞き流した会話の
        // 文字起こしにはならない。[unk] だけの回は書かない。
        // 「言ったのに発火しない」ときに、当て馬に取られたのか、そもそも
        // 認識が出ていないのかは、この行で割れる。
        if (source == "final")
        {
            var real = words.Where(w => w.Word != "[unk]").ToList();
            if (real.Count > 0)
                _log("heard " + string.Join(" ", real.Select(w =>
                        $"{w.Word}:{w.Conf.ToString("0.000", CultureInfo.InvariantCulture)}"))
                    + $" peak={_peakHold.ToString("0.000", CultureInfo.InvariantCulture)}"
                    + $" gain={_lastGain.ToString("0.0", CultureInfo.InvariantCulture)}");
        }

        var hit = FindWake(words, options);
        var now = Environment.TickCount64;

        if (hit is null)
        {
            if (source == "partial") _partialKey = "";
            return;
        }

        var (phrase, confidence, wakeEndSec, _) = hit.Value;
        if (now < _ignoreUntilMs) return;

        if (confidence < Math.Clamp(options.ConfidenceThreshold, 0, 1))
        {
            // しきい値で落とした分も信頼度だけ残す。誤爆を数えるときに、
            // しきい値をどこへ置けばよいかはこの記録からしか決められない。
            // 部分結果は同じ発話で何度も来るので、確定のときだけ書く。
            if (source == "final")
                _log($"below-threshold conf={confidence.ToString("0.000", CultureInfo.InvariantCulture)} source=final");
            return;
        }

        if (source == "partial")
        {
            // 部分結果は言い終わる前に揺れる（ニュースの途中が一瞬
            // ミューズに見える等）。少しの間そのまま居座ったときだけ発火し、
            // 確定を待つ場合の遅れ（末尾の無音判定で0.5秒以上）も避ける。
            if (_partialKey != phrase)
            {
                _partialKey = phrase;
                _partialSinceMs = now;
                return;
            }
            if (now - _partialSinceMs < Math.Clamp(options.PartialStableMs, 0, 2000)) return;
        }

        _partialKey = "";
        _ignoreUntilMs = now + Math.Clamp(options.CooldownMs, 0, 60000);
        _log($"detected conf={confidence.ToString("0.000", CultureInfo.InvariantCulture)} source={source}");
        Detected?.Invoke(confidence, source);

        // ここから先は、続きがあるかどうかを見てから決める。以前は検出の
        // 瞬間に通話へ行っていたので、「ミューズ、止めて」の続きは通話が
        // 立つまでの数秒の間に消えていた。設定で命令を切っている環境では
        // 今まで通りその場で通話へ行く
        if (SuppressCommands)
            _log("detection ignored (前の命令を流し込んでいる)");
        else if (options.CommandEnabled)
            BeginUtterance(confidence, source, wakeEndSec, options);
        else
            WakeOnly?.Invoke(confidence, source, Environment.TickCount64);
    }

    /// <summary>
    /// 声らしい区間を追い、常時側が拾わなかった分を聞き直す。
    ///
    /// 2026-12-19 の布団からの呼びかけは、常時側には「ズ」しか残らなかった。
    /// 常時側の増幅は今のチャンクまでしか知らないので、言い始めの小さい
    /// 「ミュー」は中途半端な水準で入るし、布団で落ちた高域もそのままだ。
    /// 区間が全部見えている聞き直しでは、生音からハイパス・高域の棚・
    /// 区間ピークでの正規化を掛け直せる。合成音声を布団越しらしく劣化
    /// させた実測では、強い劣化・生ピーク0.01で常時側9/12が聞き直し込み
    /// 11/12になり、当て馬30本×4条件とノイズだけ60秒では誤爆ゼロだった
    /// （合成音声は条件が良いので、これは上限の目安）。
    ///
    /// 誤爆を止めている本体は今まで通り当て馬入りの完全一致で、聞き直しは
    /// それに「声らしい区間の頭に合言葉がある回だけ」という条件を足す。
    /// 動画の文の途中に出た近い音は、区間の頭ではないので数えない。
    /// </summary>
    private void TrackSegment(AudioChunk chunk, WakeOptions options)
    {
        var sensitivity = CurrentSensitivity();
        if (!sensitivity.Redecode || _model == IntPtr.Zero || _grammar.Length == 0) return;
        var (signal, fromMs, toMs, voicedMs) = _segments.Advance(
            chunk.StartMs, chunk.EndMs, _vad.IsLoud(chunk));
        if (signal == SpeechSegmentTracker.Signal.None) return;
        if (Environment.TickCount64 < _ignoreUntilMs) return;
        Redecode(signal, fromMs, toMs, voicedMs, options, sensitivity);
    }

    private void Redecode(SpeechSegmentTracker.Signal signal, long fromMs, long toMs, long voicedMs,
        WakeOptions options, WakeSensitivityConfig sensitivity)
    {
        // 言い始めは声のしきい値より小さいことがある。頭の400ms前から取る
        var takeFrom = fromMs - 400;
        var chunks = _ring.Chunks.Where(c => c.EndMs > takeFrom && c.StartMs < toMs).ToList();
        if (chunks.Count == 0) return;
        var offsetMs = chunks[0].StartMs;
        var pcm = WakeAudioFilter.PrepareRedecode(
            chunks.Select(c => c.RawPcm ?? c.Pcm).ToList(), sensitivity.Shelf, SampleRate);
        if (pcm.Length == 0) return;
        const int padMs = 300;

        var words = DecodePrepared(pcm, out var decodeMs);
        if (words is null) return;
        var windowDecodeMs = 0.0;
        var windowDecodes = 0;

        var hit = FindWake(words, options);
        long wakeStartMs = -1, wakeEndMs = -1;
        double confidence = 0;
        if (hit is not null)
        {
            // 語ごとの時刻はパッド込みの区間先頭から。音の時刻へ戻す
            wakeEndMs = offsetMs - padMs + (long)Math.Round(hit.Value.EndSec * 1000);
            wakeStartMs = offsetMs - padMs + (long)Math.Round(hit.Value.StartSec * 1000);
            confidence = hit.Value.Confidence;
        }
        var atHead = hit is not null
            && wakeStartMs - fromMs <= SpeechSegmentTracker.WakeAtHeadMs
            && wakeStartMs >= fromMs - 700;
        var fires = atHead && confidence >= sensitivity.RedecodeConfidence;

        // 続きがくっついた区間は、全体を1本で読むと頭の合言葉ごと飲まれる
        // （理由と誤爆の止め方は WakeHeadRescue）。全体で落ちた回だけ、
        // 頭の窓を長さを振って聞き直す。窓ごとに正規化し直すので、
        // 続きの大きいピークに合わせられて小さくなっていた合言葉も戻る
        var rescueNote = "";
        var rescued = false;
        if (!fires && toMs - fromMs >= WakeHeadRescue.MinSegmentMs)
        {
            var decoyTokens = options.Decoys.SelectMany(Tokens)
                .ToHashSet(StringComparer.Ordinal);
            var decoyAtHead = words.Any(w => decoyTokens.Contains(w.Word)
                && offsetMs - padMs + w.Start * 1000 - fromMs <= SpeechSegmentTracker.WakeAtHeadMs
                && offsetMs - padMs + w.Start * 1000 >= fromMs - 700);
            var hits = new List<WakeHeadRescue.Hit?>();
            if (!decoyAtHead)
            {
                // 判定を1つも変えずに本数を減らす分だけを削る。
                // 窓は区間の頭からの切り取りなので、チャンクの境目次第で
                // 隣の窓や区間全体と中身が同じになることがある（区間が
                // 800msなら1000msの窓は全体そのものだ）。同じ音を新しい
                // 認識器で読み直しても結果は同じなので、頭からの
                // チャンク数で控えて使い回す。認識器を使い捨てにしている
                // 理由（Reset() で時刻カウンタが戻らない）はそのまま残る。
                // 使い回すのは読み終えた語の並びだけで、認識器ではない
                var decoded = new Dictionary<int,
                    List<(string Word, double Conf, double Start, double End)>?>
                {
                    [chunks.Count] = words,
                };
                var validSoFar = 0;
                for (var n = 0; n < WakeHeadRescue.WindowMs.Length; n++)
                {
                    // 残りを全部読んでも2つに届かない時点で止める。
                    // 3つ外れた回に残る一番長い窓は、普段の声の区間で
                    // 毎回走っていた一番重い1本だ
                    if (!WakeHeadRescue.StillPossible(
                            validSoFar, WakeHeadRescue.WindowMs.Length - n))
                        break;
                    var windowMs = WakeHeadRescue.WindowMs[n];
                    var windowChunks = chunks.Where(c => c.StartMs < fromMs + windowMs).ToList();
                    if (windowChunks.Count == 0) { hits.Add(null); continue; }
                    if (!decoded.TryGetValue(windowChunks.Count, out var windowWords))
                    {
                        var windowPcm = WakeAudioFilter.PrepareRedecode(
                            windowChunks.Select(c => c.RawPcm ?? c.Pcm).ToList(), sensitivity.Shelf, SampleRate);
                        windowWords = null;
                        if (windowPcm.Length > 0)
                        {
                            windowWords = DecodePrepared(windowPcm, out var oneMs);
                            windowDecodeMs += oneMs;
                            windowDecodes++;
                        }
                        decoded[windowChunks.Count] = windowWords;
                    }
                    var windowHit = windowWords is null ? null : FindWake(windowWords, options);
                    var entry = windowHit is null ? null : new WakeHeadRescue.Hit(
                        offsetMs - padMs + (long)Math.Round(windowHit.Value.StartSec * 1000),
                        offsetMs - padMs + (long)Math.Round(windowHit.Value.EndSec * 1000),
                        windowHit.Value.Confidence, windowMs);
                    hits.Add(entry);
                    if (WakeHeadRescue.IsValid(entry, fromMs, sensitivity.RedecodeConfidence))
                        validSoFar++;
                }
            }
            var rescue = WakeHeadRescue.Decide(hits, fromMs, sensitivity.RedecodeConfidence, decoyAtHead);
            rescueNote = decoyAtHead
                ? " head-rescue=decoy-veto"
                : " head-rescue=" + string.Join(",", hits.Select((h, n) => h is null
                    ? $"{WakeHeadRescue.WindowMs[n]}:-"
                    : $"{WakeHeadRescue.WindowMs[n]}:{h.Confidence.ToString("0.000", CultureInfo.InvariantCulture)}@{h.WakeStartMs - fromMs}"))
                  // 2つに届かないと分かって読まなかった窓。読んで外れた窓と混ぜない
                  + (hits.Count < WakeHeadRescue.WindowMs.Length
                      ? $",skip{WakeHeadRescue.WindowMs.Length - hits.Count}" : "");
            if (rescue is not null)
            {
                wakeStartMs = rescue.WakeStartMs;
                wakeEndMs = rescue.WakeEndMs;
                confidence = rescue.Confidence;
                hit ??= ("", confidence, 0, 0);
                fires = true;
                rescued = true;
            }
        }

        // 診断ログ。文法の語だけなので聞き流した会話の文字起こしには
        // ならない。「言ったのに拾わない」回に、区間ができたか、聞き直しで
        // 何が見えたか、水準はどれくらいだったかがこの1行で割れる。
        // 動画の声で区間が続く間は、文法の語が出た回と30秒に1回だけ残す
        var real = words.Where(w => w.Word != "[unk]").ToList();
        var now = Environment.TickCount64;
        if (real.Count > 0 || fires || rescueNote.Contains("@") || now - _lastRedecodeLogMs > 30000)
        {
            _lastRedecodeLogMs = now;
            _log($"redecode {signal.ToString().ToLowerInvariant()} seg={toMs - fromMs}ms voiced={voicedMs}ms "
                 + $"peak={chunks.Max(c => c.Peak).ToString("0.000", CultureInfo.InvariantCulture)} "
                 + $"floor={_vad.Floor.ToString("0.0000", CultureInfo.InvariantCulture)} "
                 + $"thr={_vad.Threshold.ToString("0.0000", CultureInfo.InvariantCulture)} "
                 + $"words={(real.Count > 0 ? string.Join(" ", real.Select(w => $"{w.Word}:{w.Conf.ToString("0.000", CultureInfo.InvariantCulture)}")) : "-")} "
                 + $"wake={(hit is null ? "-" : confidence.ToString("0.000", CultureInfo.InvariantCulture))} "
                 + $"head={(hit is null ? "-" : (wakeStartMs - fromMs).ToString(CultureInfo.InvariantCulture))} "
                 + $"need={sensitivity.RedecodeConfidence.ToString("0.00", CultureInfo.InvariantCulture)} "
                 // 全体1本の所要と、頭の窓を振った回はその合計と本数。
                 // 音の整え（PrepareRedecode）は含まない
                 + $"decode={decodeMs.ToString("0.0", CultureInfo.InvariantCulture)}ms"
                 + (windowDecodes > 0
                     ? $"+{windowDecodeMs.ToString("0.0", CultureInfo.InvariantCulture)}ms/{windowDecodes}" : "")
                 + $" fires={fires}{rescueNote}");
        }
        if (!fires) return;

        _segments.Reset();
        _partialKey = "";
        _ignoreUntilMs = now + Math.Clamp(options.CooldownMs, 0, 60000);
        _log($"detected conf={confidence.ToString("0.000", CultureInfo.InvariantCulture)} source=redecode-{signal.ToString().ToLowerInvariant()}{(rescued ? "-head" : "")}");
        Detected?.Invoke(confidence, "redecode");
        if (SuppressCommands)
            _log("detection ignored (前の命令を流し込んでいる)");
        else if (options.CommandEnabled)
            BeginUtterance(confidence, "redecode", -1, options, wakeEndMsOverride: wakeEndMs);
        else
            WakeOnly?.Invoke(confidence, "redecode", Environment.TickCount64);
    }

    /// <summary>
    /// 整えた音を新しい認識器で1本読む。そのつど作って捨てる。使い回して
    /// Reset() する形では語ごとの時刻が累積し、数回目から head が
    /// 数千〜数万msになって区間の頭の判定が二度と通らなかった
    /// （2026-12-20、head=15480で信頼度0.671の「ミューズ」を捨てた実機ログ）。
    /// 新しい認識器なら時刻はパッド込みの区間先頭から始まることが保証される。
    /// </summary>
    private List<(string Word, double Conf, double Start, double End)>? DecodePrepared(byte[] pcm,
        out double elapsedMs)
    {
        // 区間ごとに全体1本＋頭の窓4本まで走る。回数を測らずに減らすと
        // 誤爆の止め方まで崩れるので、まずは1本の重さをログへ出す。
        // TickCount64 は刻みが粗くて数msの仕事には使えないため Stopwatch で、
        // 認識器ロックの待ちも含める（ワーカーが実際に止まる時間だからだ）
        var started = Stopwatch.GetTimestamp();
        elapsedMs = 0;
        try
        {
            return DecodePreparedCore(pcm);
        }
        finally
        {
            elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        }
    }

    private List<(string Word, double Conf, double Start, double End)>? DecodePreparedCore(byte[] pcm)
    {
        var words = new List<(string Word, double Conf, double Start, double End)>();
        lock (_recognizerLock)
        {
            var recognizer = CreateGrammarRecognizer();
            if (recognizer == IntPtr.Zero) return null;
            try
            {
                var step = SampleRate / 20 * 2; // 50ms
                for (var i = 0; i < pcm.Length; i += step)
                {
                    var n = Math.Min(step, pcm.Length - i);
                    var part = new byte[n];
                    Array.Copy(pcm, i, part, 0, n);
                    if (VoskNative.AcceptWaveform(recognizer, part, n) != 0)
                        words.AddRange(ParseWords(VoskNative.Result(recognizer), "final"));
                }
                words.AddRange(ParseWords(VoskNative.FinalResult(recognizer), "final"));
            }
            finally
            {
                try { VoskNative.RecognizerFree(recognizer); } catch { /* */ }
            }
        }
        return words;
    }

    /// <summary>
    /// 語の並びの中から合言葉の句を探す。部分一致は使わない。アミューズの
    /// 中にミューズが入っているように、文字列の包含で見ると当て馬を
    /// 置いた意味が消えるためだ。信頼度は句の中で一番低い語の値。
    /// </summary>
    private static (string Phrase, double Confidence, double EndSec, double StartSec)? FindWake(
        IReadOnlyList<(string Word, double Conf, double Start, double End)> words, WakeOptions options)
    {
        foreach (var raw in options.Phrases)
        {
            var tokens = Tokens(raw);
            if (tokens.Length == 0 || tokens.Length > words.Count) continue;
            for (var i = 0; i + tokens.Length <= words.Count; i++)
            {
                var ok = true;
                var conf = 1.0;
                for (var j = 0; j < tokens.Length; j++)
                {
                    if (!string.Equals(words[i + j].Word, tokens[j], StringComparison.Ordinal)) { ok = false; break; }
                    conf = Math.Min(conf, words[i + j].Conf);
                }
                if (ok) return (string.Join(" ", tokens), conf, words[i + tokens.Length - 1].End, words[i].Start);
            }
        }
        return null;
    }

    private static List<(string Word, double Conf, double Start, double End)> ParseWords(string json, string source)
    {
        var words = new List<(string Word, double Conf, double Start, double End)>();
        if (string.IsNullOrWhiteSpace(json)) return words;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var arrayName = source == "partial" ? "partial_result" : "result";
            if (root.TryGetProperty(arrayName, out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in array.EnumerateArray())
                {
                    var word = w.TryGetProperty("word", out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() ?? "" : "";
                    var conf = w.TryGetProperty("conf", out var c) && c.ValueKind == JsonValueKind.Number
                        ? c.GetDouble() : 1.0;
                    double N(string name) => w.TryGetProperty(name, out var x)
                        && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : -1;
                    // 語ごとの時刻は認識器へ渡した音の先頭からの秒数。
                    // 合言葉の末尾がこれで分かるので、続きの頭を推測しなくて済む
                    if (word.Length > 0)
                        words.Add((word, Math.Clamp(conf, 0, 1), N("start"), N("end")));
                }
                if (words.Count > 0) return words;
            }
            // 語ごとの出力が無い版でも動くように、テキストを空白で割る。
            // 信頼度が取れないので 1.0 扱い（しきい値は効かなくなる）。
            var textName = source == "partial" ? "partial" : "text";
            if (root.TryGetProperty(textName, out var text) && text.ValueKind == JsonValueKind.String)
                foreach (var t in Tokens(text.GetString() ?? ""))
                    words.Add((t, 1.0, -1, -1));
        }
        catch { /* 壊れた JSON 1回で聞き取りを落とさない */ }
        return words;
    }

    // ── モデルの用意 ──────────────────────────────────────────────────────

    /// <summary>
    /// モデルは %LOCALAPPDATA%\wake-muse の下に置く。exe の隣に
    /// 置くと、ビルドのフォルダごと入れ替えで毎回94MBが消えて取り直しになる。
    /// </summary>
    internal static string DefaultModelDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "wake-muse", ModelName);

    private static bool LooksLikeModel(string dir) =>
        File.Exists(Path.Combine(dir, "am", "final.mdl"))
        && File.Exists(Path.Combine(dir, "graph", "HCLr.fst"));

    private async Task<string?> EnsureModelAsync(WakeOptions options)
    {
        var configured = (options.ModelPath ?? "").Trim().Trim('"');
        if (configured.Length > 0)
        {
            if (LooksLikeModel(configured)) return configured;
            var nested = Path.Combine(configured, ModelName);
            if (LooksLikeModel(nested)) return nested;
            _log($"設定のモデル置き場にモデルが無い: {configured}");
            return null;
        }

        var dir = DefaultModelDirectory();
        if (LooksLikeModel(dir)) return dir;
        if (!options.AutoDownloadModel) return null;

        var parent = Path.GetDirectoryName(dir)!;
        Directory.CreateDirectory(parent);
        var zipPath = Path.Combine(parent, ModelName + ".zip.part");
        var extractDir = Path.Combine(parent, ModelName + ".extract");
        try
        {
            _log($"モデルを取得する（初回だけ、約48MB）: {ModelUrl}");
            var started = Environment.TickCount64;
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            using (var response = await http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var src = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var dst = File.Create(zipPath);
                await src.CopyToAsync(dst).ConfigureAwait(false);
            }

            string sha;
            await using (var fs = File.OpenRead(zipPath))
                sha = Convert.ToHexString(await SHA256.HashDataAsync(fs).ConfigureAwait(false)).ToLowerInvariant();
            if (sha != ModelZipSha256)
            {
                _log($"モデルのハッシュが合わないので捨てる (sha256={sha})");
                return null;
            }

            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
            ZipFile.ExtractToDirectory(zipPath, extractDir);
            var inner = Path.Combine(extractDir, ModelName);
            if (!LooksLikeModel(inner))
            {
                _log("展開したモデルに必要なファイルが無い");
                return null;
            }
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.Move(inner, dir);
            _log($"モデルを用意した ({(Environment.TickCount64 - started) / 1000.0:0.0}秒, {dir})");
            return dir;
        }
        catch (Exception ex)
        {
            _log($"モデルの取得に失敗: {ex.Message}");
            return null;
        }
        finally
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { /* */ }
            try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true); } catch { /* */ }
        }
    }

    // ── 16kHz モノラル 16bit への変換 ─────────────────────────────────────

    /// <summary>
    /// WASAPI 共有モードの形式（多くは 48kHz float ステレオ）から、Vosk が
    /// 受ける 16kHz モノラル 16bit へ落とす。間引きは出力1サンプル分の
    /// 区間を平均する箱型フィルタで、素の間引きより折り返しが少ない。
    /// チャンクの境界で位相が飛ばないよう、余りは次回へ持ち越す。
    /// </summary>
    private sealed class MonoResampler
    {
        private readonly WaveFormat _format;
        private readonly double _step;
        private readonly List<float> _pending = new();
        private double _next;

        public MonoResampler(WaveFormat format, int targetRate)
        {
            _format = format;
            _step = format.SampleRate / (double)targetRate;
        }

        public byte[] Convert(byte[] buffer, int bytes, double gain)
        {
            AppendMono(buffer, bytes);
            var outSamples = new List<short>();
            var g = Math.Clamp(gain, 0.1, 8);
            while (_next + _step <= _pending.Count)
            {
                double value;
                if (_step >= 1)
                {
                    var start = _next;
                    var end = _next + _step;
                    double sum = 0, weight = 0;
                    for (var i = (int)Math.Floor(start); i < (int)Math.Ceiling(end) && i < _pending.Count; i++)
                    {
                        var w = Math.Min(end, i + 1) - Math.Max(start, i);
                        if (w <= 0) continue;
                        sum += _pending[i] * w;
                        weight += w;
                    }
                    value = weight > 0 ? sum / weight : 0;
                }
                else
                {
                    var i = (int)Math.Floor(_next);
                    var frac = _next - i;
                    var a = _pending[Math.Min(i, _pending.Count - 1)];
                    var b = _pending[Math.Min(i + 1, _pending.Count - 1)];
                    value = a + (b - a) * frac;
                }
                outSamples.Add((short)Math.Clamp(Math.Round(value * g * 32767), -32768, 32767));
                _next += _step;
            }

            var drop = Math.Min((int)Math.Floor(_next), _pending.Count);
            if (drop > 0)
            {
                _pending.RemoveRange(0, drop);
                _next -= drop;
            }
            // 形式が想定外で変換できていない場合に、余りが際限なく溜まらないように。
            if (_pending.Count > _format.SampleRate * 2) { _pending.Clear(); _next = 0; }

            var pcm = new byte[outSamples.Count * 2];
            for (var i = 0; i < outSamples.Count; i++)
            {
                pcm[i * 2] = (byte)(outSamples[i] & 0xFF);
                pcm[i * 2 + 1] = (byte)((outSamples[i] >> 8) & 0xFF);
            }
            return pcm;
        }

        private void AppendMono(byte[] buffer, int bytes)
        {
            var channels = Math.Max(1, _format.Channels);
            var bits = _format.BitsPerSample;
            var isFloat = _format.Encoding == WaveFormatEncoding.IeeeFloat;
            var bytesPerSample = bits / 8;
            if (bytesPerSample <= 0) return;
            var frame = bytesPerSample * channels;
            for (var o = 0; o + frame <= bytes; o += frame)
            {
                double sum = 0;
                for (var c = 0; c < channels; c++)
                {
                    var i = o + c * bytesPerSample;
                    sum += isFloat && bits == 32 ? BitConverter.ToSingle(buffer, i)
                        : bits == 16 ? (short)(buffer[i] | (buffer[i + 1] << 8)) / 32768.0
                        : bits == 24 ? ((buffer[i] << 8) | (buffer[i + 1] << 16) | (buffer[i + 2] << 24)) / 2147483648.0
                        : bits == 32 ? BitConverter.ToInt32(buffer, i) / 2147483648.0
                        : 0;
                }
                var mono = sum / channels;
                _pending.Add(double.IsNaN(mono) || double.IsInfinity(mono) ? 0f : (float)Math.Clamp(mono, -1, 1));
            }
        }
    }

    // ── libvosk ──────────────────────────────────────────────────────────

    private static class VoskNative
    {
        private const string Lib = "libvosk";

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_set_log_level")]
        public static extern void SetLogLevel(int level);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_model_new")]
        private static extern IntPtr ModelNewRaw(byte[] path);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_model_free")]
        public static extern void ModelFree(IntPtr model);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_model_find_word")]
        private static extern int FindWordRaw(IntPtr model, byte[] word);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_new")]
        public static extern IntPtr RecognizerNew(IntPtr model, float sampleRate);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_new_grm")]
        private static extern IntPtr RecognizerNewGrammarRaw(IntPtr model, float sampleRate, byte[] grammar);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_free")]
        public static extern void RecognizerFree(IntPtr recognizer);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_set_words")]
        public static extern void SetWords(IntPtr recognizer, int words);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_set_partial_words")]
        public static extern void SetPartialWords(IntPtr recognizer, int words);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_set_max_alternatives")]
        public static extern void SetMaxAlternatives(IntPtr recognizer, int max);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_accept_waveform")]
        public static extern int AcceptWaveform(IntPtr recognizer, byte[] data, int length);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_result")]
        private static extern IntPtr ResultRaw(IntPtr recognizer);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_partial_result")]
        private static extern IntPtr PartialResultRaw(IntPtr recognizer);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_final_result")]
        private static extern IntPtr FinalResultRaw(IntPtr recognizer);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_reset")]
        public static extern void Reset(IntPtr recognizer);

        private static byte[] Utf8(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            var terminated = new byte[bytes.Length + 1];
            bytes.CopyTo(terminated, 0);
            return terminated;
        }

        public static IntPtr ModelNew(string path) => ModelNewRaw(Utf8(path));
        public static int FindWord(IntPtr model, string word) => FindWordRaw(model, Utf8(word));
        public static IntPtr RecognizerNewGrammar(IntPtr model, float rate, string grammar) =>
            RecognizerNewGrammarRaw(model, rate, Utf8(grammar));
        public static string Result(IntPtr r) => Marshal.PtrToStringUTF8(ResultRaw(r)) ?? "";
        public static string PartialResult(IntPtr r) => Marshal.PtrToStringUTF8(PartialResultRaw(r)) ?? "";
        public static string FinalResult(IntPtr r) => Marshal.PtrToStringUTF8(FinalResultRaw(r)) ?? "";
    }
}
