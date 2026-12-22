using System.Windows;
using System.Windows.Threading;
using WakeMuse.Services;

namespace WakeMuse.Views;

/// <summary>画面のスレッドへの口の実体。WPF の Dispatcher をそのまま使う。</summary>
sealed class DispatcherUiThread : IUiThread
{
    readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public bool IsCurrent => _dispatcher.CheckAccess();
    public void Post(Action action) => _dispatcher.BeginInvoke(action);
    public void Send(Action action) => _dispatcher.Invoke(action);
    public Task RunAsync(Action action) => _dispatcher.InvokeAsync(action).Task;
    public Task RunTaskAsync(Func<Task> action) => _dispatcher.InvokeAsync(action).Task.Unwrap();
    public IUiTimer CreateTimer(TimeSpan interval, Action tick) => new UiTimer(interval, tick);
    public void Quit() => _dispatcher.BeginInvoke(() => Application.Current?.Shutdown());

    sealed class UiTimer : IUiTimer
    {
        readonly DispatcherTimer _timer;
        public UiTimer(TimeSpan interval, Action tick)
        {
            _timer = new DispatcherTimer { Interval = interval };
            _timer.Tick += (_, _) => tick();
        }
        public TimeSpan Interval { get => _timer.Interval; set => _timer.Interval = value; }
        public void Start() => _timer.Start();
        public void Stop() => _timer.Stop();
    }
}
