namespace WakeMuse.Services;

/// <summary>
/// 画面のスレッドへの口。機能とサービスはこの形だけを知っていて、
/// 実体（WPF の Dispatcher）は見た目側の DispatcherUiThread が持つ。
/// 窓やアプリの終了処理へ直接触る口は、ここ以外に作らない。
/// </summary>
public interface IUiThread
{
    /// <summary>今いる場所が画面のスレッドか。</summary>
    bool IsCurrent { get; }

    /// <summary>後ろへ積む。待たない。</summary>
    void Post(Action action);

    /// <summary>終わるまで待つ。鍵を持ったまま呼ばないこと。</summary>
    void Send(Action action);

    /// <summary>画面のスレッドで行い、終わりを待てる形で返す。</summary>
    Task RunAsync(Action action);
    Task RunTaskAsync(Func<Task> action);

    /// <summary>画面のスレッドで刻むタイマー。作っただけでは動かない。</summary>
    IUiTimer CreateTimer(TimeSpan interval, Action tick);

    /// <summary>アプリの終了を積む。</summary>
    void Quit();
}

public interface IUiTimer
{
    TimeSpan Interval { get; set; }
    void Start();
    void Stop();
}
