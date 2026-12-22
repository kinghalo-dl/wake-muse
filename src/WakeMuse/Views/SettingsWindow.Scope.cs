using System.Windows;
using System.Windows.Controls;

namespace WakeMuse.Views;

/// <summary>
/// PC操作ページの「触ってよい範囲」。既定はオフ。変更はその場で
/// 保存して効かせる（絞ったつもりの間も制限なし、を無くすため）。
/// 節の先頭には今どういう制限がかかっているかの要約を1行出す。
/// 空の項目は、どうなるかの結果まで同じ書き方で書く。
/// </summary>
public sealed partial class SettingsWindow
{
    StackPanel ScopeSection()
    {
        var root = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
        var sw = new Theme.Switch { IsOn = S.AccessScopeEnabled };
        var summary = Theme.Label("", 12, muted: true);
        summary.Margin = new Thickness(0, 8, 0, 0);
        var body = new StackPanel
        {
            Visibility = S.AccessScopeEnabled ? Visibility.Visible : Visibility.Collapsed,
        };

        string Summarize()
        {
            if (!S.AccessScopeEnabled) return "今の制限: なし";
            var parts = new List<string>
            {
                S.AccessFolders.Count == 0 ? "フォルダには触れません"
                    : $"フォルダは{S.AccessFolders.Count}件だけ",
                S.AccessApps.Count == 0 ? "アプリとウィンドウには触れません"
                    : $"アプリとウィンドウは{S.AccessApps.Count}件だけ",
                S.AccessShellCommands.Count == 0 ? "シェルは止まります"
                    : $"シェルは{S.AccessShellCommands.Count}件のコマンドだけ",
            };
            var off = new List<string>();
            if (!S.AccessVerbMedia) off.Add("再生");
            if (!S.AccessVerbVolume) off.Add("音量");
            if (!S.AccessVerbWeather) off.Add("天気");
            if (!S.AccessVerbStatus) off.Add("状態と一覧");
            if (!S.AccessVerbVoice) off.Add("音声の設定");
            parts.Add(off.Count == 0 ? "命令は全部" : $"命令は{string.Join("・", off)}を除く");
            return "今の制限: " + string.Join("／", parts);
        }

        void Apply()
        {
            _app.Edit(s => s.AccessScopeEnabled = sw.IsOn);
            body.Visibility = sw.IsOn ? Visibility.Visible : Visibility.Collapsed;
            summary.Text = Summarize();
        }
        sw.Changed += _ => Apply();

        body.Children.Add(ListEditor("フォルダ", S.AccessFolders,
            empty: "なし（フォルダには触れません）", onChanged: Apply, pickers: new (string, Func<string?>)[]
            {
                ("選ぶ", () =>
                {
                    using var dialog = new System.Windows.Forms.FolderBrowserDialog();
                    return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
                        ? dialog.SelectedPath : null;
                }),
            }));
        body.Children.Add(ListEditor("アプリとウィンドウ", S.AccessApps,
            empty: "なし（アプリとウィンドウには触れません）", onChanged: Apply, pickers: new (string, Func<string?>)[]
            {
                ("ファイル", () =>
                {
                    using var dialog = new System.Windows.Forms.OpenFileDialog
                    {
                        Filter = "アプリとスクリプト (*.exe;*.lnk;*.py;*.ps1;*.bat;*.cmd;*.vbs;*.js)"
                                 + "|*.exe;*.lnk;*.py;*.ps1;*.bat;*.cmd;*.vbs;*.js|すべて (*.*)|*.*",
                    };
                    return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
                        ? dialog.FileName : null;
                }),
            }, runningWindows: true));
        body.Children.Add(ListEditor("シェルのコマンド", S.AccessShellCommands,
            empty: "なし（シェルは止まります）", onChanged: Apply,
            suggestions: new[]
            {
                // よく使うコマンドの頭。頭は複数語でもよい（"git status" の形）。
                // 自分で書いて足す形も今までどおり残してある
                "git", "dotnet build", "dotnet test", "python", "node", "npm",
                "Get-ChildItem", "Get-Process",
            }));

        var media = Theme.Check("再生", S.AccessVerbMedia);
        var volume = Theme.Check("音量", S.AccessVerbVolume);
        var weather = Theme.Check("天気", S.AccessVerbWeather);
        var status = Theme.Check("状態と一覧", S.AccessVerbStatus);
        var voice = Theme.Check("音声の設定", S.AccessVerbVoice);
        foreach (var (box, set) in new (CheckBox, Action<bool>)[]
                 {
                     (media, v => _app.Edit(s => s.AccessVerbMedia = v, save: false)),
                     (volume, v => _app.Edit(s => s.AccessVerbVolume = v, save: false)),
                     (weather, v => _app.Edit(s => s.AccessVerbWeather = v, save: false)),
                     (status, v => _app.Edit(s => s.AccessVerbStatus = v, save: false)),
                     (voice, v => _app.Edit(s => s.AccessVerbVoice = v, save: false)),
                 })
        {
            var captured = box;
            var assign = set;
            captured.Click += (_, _) => { assign(captured.IsChecked == true); Apply(); };
        }
        var verbs = new StackPanel();
        verbs.Children.Add(Theme.Label("命令の種類", 11.5, muted: true));
        var pair1 = CheckPair(media, volume);
        var pair2 = CheckPair(weather, status);
        pair1.Margin = new Thickness(0, 6, 0, 0);
        verbs.Children.Add(pair1);
        verbs.Children.Add(pair2);
        verbs.Children.Add(voice);
        body.Children.Add(verbs);

        root.Children.Add(new Border
        {
            Height = 1,
            Background = Theme.Frozen(Theme.WithAlpha(Theme.CLine, 130)),
            Margin = new Thickness(0, 0, 0, 11),
        });
        root.Children.Add(SwitchRow("範囲を絞る", "shield", sw));
        root.Children.Add(summary);
        root.Children.Add(body);
        summary.Text = Summarize();
        return root;
    }

    /// <summary>
    /// 一覧1つ。書いて足す形を基本にして、選ぶ形は横に並べる。
    /// アプリだけは今開いている窓からも拾える。
    /// </summary>
    StackPanel ListEditor(string title, List<string> items, string empty,
        Action onChanged, (string Label, Func<string?> Pick)[]? pickers = null,
        bool runningWindows = false, string[]? suggestions = null)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        stack.Children.Add(Theme.Label(title, 11.5, muted: true));
        var rows = new StackPanel { Margin = new Thickness(0, 6, 0, 8) };
        stack.Children.Add(rows);

        Action? refreshChips = null;

        void Rebuild()
        {
            refreshChips?.Invoke();
            rows.Children.Clear();
            if (items.Count == 0)
            {
                var none = Theme.Label(empty, 12, muted: true);
                none.Margin = new Thickness(0, 4, 0, 4);
                rows.Children.Add(none);
                return;
            }
            foreach (var item in items.ToList())
            {
                var g = new Grid { MinHeight = 32 };
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var text = Theme.Label(item, 12.5);
                text.TextTrimming = TextTrimming.CharacterEllipsis;
                text.TextWrapping = TextWrapping.NoWrap;
                g.Children.Add(text);
                var remove = Theme.Button("×", radius: 8);
                remove.Padding = new Thickness(10, 2, 10, 2);
                remove.FontSize = 13;
                remove.Click += (_, _) => { _app.Edit(_ => items.Remove(item), save: false); Rebuild(); onChanged(); };
                Grid.SetColumn(remove, 1);
                g.Children.Add(remove);
                rows.Children.Add(g);
            }
        }

        void Add(string? value)
        {
            var v = (value ?? "").Trim();
            if (v.Length == 0
                || items.Any(i => i.Equals(v, StringComparison.OrdinalIgnoreCase))) return;
            _app.Edit(_ => items.Add(v), save: false);
            Rebuild();
            onChanged();
        }

        var box = Theme.Box("");
        box.MinWidth = 0;
        var add = Theme.Button("追加", radius: 10);
        add.Height = 36;
        add.Margin = new Thickness(8, 0, 0, 0);
        add.Click += (_, _) => { Add(box.Text); box.Text = ""; };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            Add(box.Text); box.Text = ""; e.Handled = true;
        };

        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var _ in pickers ?? Array.Empty<(string, Func<string?>)>())
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(box);
        var column = 1;
        foreach (var (label, pick) in pickers ?? Array.Empty<(string, Func<string?>)>())
        {
            var button = Theme.Button(label, radius: 10);
            button.Height = 36;
            button.Margin = new Thickness(8, 0, 0, 0);
            var choose = pick;
            button.Click += (_, _) => Add(choose());
            Grid.SetColumn(button, column++);
            line.Children.Add(button);
        }
        Grid.SetColumn(add, column);
        line.Children.Add(add);
        stack.Children.Add(line);

        if (suggestions is { Length: > 0 })
        {
            // 候補から選んで足す行。既に一覧にある物は出さない。
            // 一覧の追加・削除のたびに Rebuild 経由で出し直す
            var chips = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            refreshChips = () =>
            {
                chips.Children.Clear();
                foreach (var candidate in suggestions)
                {
                    if (items.Any(i => i.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var chip = Theme.Button(candidate, radius: 10);
                    chip.Padding = new Thickness(10, 2, 10, 2);
                    chip.FontSize = 12;
                    chip.Margin = new Thickness(0, 0, 6, 6);
                    var value = candidate;
                    chip.Click += (_, _) => Add(value);
                    chips.Children.Add(chip);
                }
                chips.Visibility = chips.Children.Count == 0
                    ? Visibility.Collapsed : Visibility.Visible;
            };
            stack.Children.Add(chips);
            refreshChips();
        }

        if (runningWindows)
        {
            var combo = Theme.Combo();
            combo.Margin = new Thickness(0, 8, 0, 0);
            combo.Items.Add(new ComboBoxItem { Content = "今開いている窓から", Tag = "" });
            var collected = false;
            combo.DropDownOpened += (_, _) =>
            {
                if (collected) return;
                collected = true;
                foreach (var (process, title) in _app.ListOpenWindows())
                    combo.Items.Add(new ComboBoxItem { Content = $"{process} — {title}", Tag = process });
            };
            combo.SelectedIndex = 0;
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is ComboBoxItem { Tag: string tag } && tag.Length > 0)
                {
                    Add(tag);
                    combo.SelectedIndex = 0;
                }
            };
            stack.Children.Add(combo);
        }

        Rebuild();
        return stack;
    }
}
