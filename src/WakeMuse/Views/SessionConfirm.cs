using System.Windows;
using System.Windows.Controls;

namespace WakeMuse.Views;

/// <summary>
/// セッションを開く時の確認（2026-12-22 作者）。オンにする時だけ
/// 出す。オフは即効でダイアログは無い。見た目はメインウィンドウと
/// 同じ枠（AuraFrame）で、ボタンは2つだけ。
/// </summary>
public static class SessionConfirm
{
    public static bool Show(Window owner)
    {
        var result = false;
        var w = new Window
        {
            Title = "セッション",
            Width = 360,
            Height = 190,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
        };
        Theme.Dark(w);
        var frame = new AuraFrame(w, "セッション", maximizable: false);
        var panel = new StackPanel { Margin = new Thickness(24, 18, 24, 20) };
        panel.Children.Add(Theme.Label("セッションを開きますか", 14.5, bold: true));
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0),
        };
        var cancel = Theme.Button("キャンセル", radius: 10);
        cancel.Height = 38;
        cancel.Click += (_, _) => w.Close();
        var open = Theme.Button("開く", Theme.Accent, radius: 10);
        open.Height = 38;
        open.Foreground = System.Windows.Media.Brushes.White;
        open.Margin = new Thickness(10, 0, 0, 0);
        open.Click += (_, _) => { result = true; w.Close(); };
        row.Children.Add(cancel);
        row.Children.Add(open);
        panel.Children.Add(row);
        frame.ContentHost.Children.Add(panel);
        w.ShowDialog();
        return result;
    }
}
