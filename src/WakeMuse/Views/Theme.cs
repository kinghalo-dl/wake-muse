using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace WakeMuse.Views;

/// <summary>
/// A案「Aura」の色と部品（2026-12-20）。数値はモックの生成コード
/// （mocks/20261220/draw.py の THEMES[0] と各部品）からそのまま取って
/// いて、画像の目測ではない。深い炭色が土台で、色が付くのは声の状態と
/// 入っているトグルだけ。説明も注記も ToolTip も置かない方針は前と同じ。
/// </summary>
internal static class Theme
{
    public static readonly Color CBg = C("#0B0D12"), CBg2 = C("#12141C"),
        CPanel = C("#171A23"), CPanel2 = C("#1D212E"), CLine = C("#2A2F3E"),
        CText = C("#F2F3F7"), CDim = C("#9AA1B2"), CFaint = C("#5D6478"),
        CAccent = C("#7C6CFF"), CTeal = C("#3ED6C5"),
        CRed = C("#FF5C6C"), CAmber = C("#FFB84D");

    public static readonly Brush Bg = Frozen(CBg), Bg2 = Frozen(CBg2),
        Surface = Frozen(CPanel), Surface2 = Frozen(CPanel2),
        Text = Frozen(CText), Dim = Frozen(CDim), Muted = Frozen(CDim),
        Faint = Frozen(CFaint), Accent = Frozen(CAccent), Teal = Frozen(CTeal),
        RedLine = Frozen(CRed), Amber = Frozen(CAmber), Border = Frozen(CLine),
        // 操作デッキの硝子。モックの (16,18,27,205) と白28の輪郭
        Glass = Frozen(Color.FromArgb(205, 16, 18, 27)),
        GlassLine = Frozen(Color.FromArgb(28, 255, 255, 255)),
        PanelFace = Frozen(WithAlpha(CPanel, 235));

    public static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    public static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    public static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (byte)Math.Round(a.A + (b.A - a.A) * t),
        (byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t),
        (byte)Math.Round(a.B + (b.B - a.B) * t));
    public static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    static Brush Frozen(string hex) => Frozen(C(hex));

    /// <summary>声の状態の色。モックの STATE_COL（A案）そのまま。</summary>
    public static Color StateColor(Core.VoiceVisualState s) => s switch
    {
        Core.VoiceVisualState.Listening => CTeal,
        Core.VoiceVisualState.Thinking => CAmber,
        Core.VoiceVisualState.Speaking or Core.VoiceVisualState.InCall => CAccent,
        Core.VoiceVisualState.Muted => CRed,
        _ => CFaint,
    };

    public static TextBlock Label(string text, double size = 13, bool muted = false, bool bold = false) =>
        new() { Text = text, FontSize = size, Foreground = muted ? Dim : Text,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    static object Xaml(string x) => System.Windows.Markup.XamlReader.Parse(x);

    public static Button Button(string text, Brush? bg = null, double radius = 10)
    {
        var b = new Button { Content = text, Background = bg ?? Surface2, Foreground = Text,
            BorderBrush = Border, BorderThickness = new Thickness(1), Padding = new Thickness(14, 8, 14, 8),
            FontSize = 13, Cursor = System.Windows.Input.Cursors.Hand };
        b.Template = ButtonTemplate(radius);
        return b;
    }

    static ControlTemplate ButtonTemplate(double radius)
    {
        // 既定テンプレートはフォーカスが来ると淡い青に白文字になり、
        // 「あとで設定する」が読めなかった（2026-12-18 実機）。面を自分で描く。
        var border = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        border.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(radius));
        foreach (var (prop, name) in new[]
                 { (System.Windows.Controls.Border.BackgroundProperty, "Background"),
                   (System.Windows.Controls.Border.BorderBrushProperty, "BorderBrush"),
                   (System.Windows.Controls.Border.BorderThicknessProperty, "BorderThickness") })
            border.SetBinding(prop, new System.Windows.Data.Binding(name)
                { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        content.SetBinding(ContentPresenter.MarginProperty,
            new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85));
        template.Triggers.Add(hover);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
        template.Triggers.Add(disabled);
        return template;
    }

    // 入力欄。既定のテンプレートでは角が丸くならないので、面だけ差し替える
    const string FieldTemplate = """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         TargetType="{x:Type Control}">
          <Border x:Name="Bd" Background="#1D212E" BorderBrush="#2A2F3E"
                  BorderThickness="1" CornerRadius="10">
            <ScrollViewer x:Name="PART_ContentHost" Margin="10,0,10,0"
                          VerticalAlignment="Center" HorizontalScrollBarVisibility="Hidden"
                          VerticalScrollBarVisibility="Hidden"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsKeyboardFocusWithin" Value="true">
              <Setter TargetName="Bd" Property="BorderBrush" Value="#7C6CFF"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """;

    public static TextBox Box(string text = "") => new()
    {
        Text = text, Background = Surface2, Foreground = Text, BorderBrush = Border,
        CaretBrush = Text, FontSize = 13, Height = 36, MinWidth = 180,
        VerticalContentAlignment = VerticalAlignment.Center,
        Template = (ControlTemplate)Xaml(FieldTemplate.Replace("Control}", "TextBox}")),
    };

    public static PasswordBox Password() => new()
    {
        Background = Surface2, Foreground = Text, BorderBrush = Border,
        CaretBrush = Text, FontSize = 13, Height = 36,
        VerticalContentAlignment = VerticalAlignment.Center,
        Template = (ControlTemplate)Xaml(FieldTemplate.Replace("Control}", "PasswordBox}")),
    };

    public static ComboBox Combo()
    {
        // 既定の ComboBox は Background/Foreground もシステム色の差し替えも効かず、
        // 白い箱に白い文字で選択中のマイクやモニターが読めなかった（2026-12-18 実機）。
        // テンプレートごと自分の面で描く。
        var c = new ComboBox { Background = Surface2, Foreground = Text,
            BorderBrush = Border, FontSize = 13, Height = 36, Padding = new Thickness(8, 5, 8, 5) };
        c.Template = (ControlTemplate)Xaml("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             TargetType="ComboBox">
              <Grid>
                <ToggleButton x:Name="ToggleButton" Focusable="false" ClickMode="Press"
                              IsChecked="{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
                  <ToggleButton.Template>
                    <ControlTemplate TargetType="ToggleButton">
                      <Border Background="#1D212E" BorderBrush="#2A2F3E" BorderThickness="1" CornerRadius="10">
                        <Grid>
                          <Grid.ColumnDefinitions><ColumnDefinition/><ColumnDefinition Width="28"/></Grid.ColumnDefinitions>
                          <Path Grid.Column="1" Data="M0,0 L8,0 L4,5 Z" Fill="#9AA1B2"
                                HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Grid>
                      </Border>
                    </ControlTemplate>
                  </ToggleButton.Template>
                </ToggleButton>
                <ContentPresenter IsHitTestVisible="false" Margin="12,4,32,4" VerticalAlignment="Center"
                                  Content="{TemplateBinding SelectionBoxItem}"
                                  ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"
                                  TextBlock.Foreground="#F2F3F7"/>
                <Popup x:Name="Popup" Placement="Bottom" IsOpen="{TemplateBinding IsDropDownOpen}"
                       AllowsTransparency="true" Focusable="false" PopupAnimation="None">
                  <Border Background="#1D212E" BorderBrush="#2A2F3E" BorderThickness="1" CornerRadius="10"
                          Margin="0,4,0,0" Padding="4"
                          MinWidth="{Binding ActualWidth, RelativeSource={RelativeSource TemplatedParent}}"
                          MaxHeight="320">
                    <ScrollViewer><ItemsPresenter/></ScrollViewer>
                  </Border>
                </Popup>
              </Grid>
            </ControlTemplate>
            """);
        var item = new Style(typeof(ComboBoxItem));
        item.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        item.Setters.Add(new Setter(Control.ForegroundProperty, Text));
        item.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 7, 10, 7)));
        item.Setters.Add(new Setter(Control.TemplateProperty, (ControlTemplate)Xaml("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             TargetType="ComboBoxItem">
              <Border x:Name="Bd" Background="{TemplateBinding Background}" CornerRadius="7"
                      Padding="{TemplateBinding Padding}">
                <ContentPresenter TextBlock.Foreground="#F2F3F7"/>
              </Border>
              <ControlTemplate.Triggers>
                <Trigger Property="IsHighlighted" Value="true">
                  <Setter TargetName="Bd" Property="Background" Value="#2E2A52"/>
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """)));
        c.ItemContainerStyle = item;
        return c;
    }

    /// <summary>モックのチェック。19角丸6、入れば菫色に白い印。</summary>
    public static CheckBox Check(string text, bool value)
    {
        var c = new CheckBox { Content = text, IsChecked = value, Foreground = Text,
            FontSize = 13, Cursor = System.Windows.Input.Cursors.Hand,
            VerticalContentAlignment = VerticalAlignment.Center };
        c.Template = (ControlTemplate)Xaml("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             TargetType="CheckBox">
              <StackPanel Orientation="Horizontal" Background="Transparent">
                <Border x:Name="Box" Width="19" Height="19" CornerRadius="6"
                        BorderBrush="#2A2F3E" BorderThickness="1" Background="#1D212E"
                        VerticalAlignment="Center">
                  <Path x:Name="Mark" Data="M4,10 L8,14 L15,5" Stroke="White"
                        StrokeThickness="2.2" StrokeStartLineCap="Round"
                        StrokeEndLineCap="Round" StrokeLineJoin="Round" Visibility="Hidden"/>
                </Border>
                <ContentPresenter Margin="11,0,0,0" VerticalAlignment="Center"
                                  TextBlock.Foreground="#F2F3F7"/>
              </StackPanel>
              <ControlTemplate.Triggers>
                <Trigger Property="IsChecked" Value="true">
                  <Setter TargetName="Box" Property="Background" Value="#7C6CFF"/>
                  <Setter TargetName="Box" Property="BorderBrush" Value="#7C6CFF"/>
                  <Setter TargetName="Mark" Property="Visibility" Value="Visible"/>
                </Trigger>
                <Trigger Property="IsMouseOver" Value="true">
                  <Setter TargetName="Box" Property="BorderBrush" Value="#5D6478"/>
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """);
        return c;
    }

    /// <summary>モックのスライダー。4の溝に菫色の済み分、白い丸。</summary>
    public static Slider Slider(double min, double max, double value)
    {
        var s = new Slider { Minimum = min, Maximum = max, Value = value,
            Height = 22, VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand };
        s.Template = (ControlTemplate)Xaml("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             TargetType="Slider">
              <Grid>
                <Border Height="4" CornerRadius="2" Background="#222633"
                        VerticalAlignment="Center" Margin="9,0,9,0"/>
                <Track x:Name="PART_Track">
                  <Track.DecreaseRepeatButton>
                    <RepeatButton Command="Slider.DecreaseLarge" Focusable="false">
                      <RepeatButton.Template>
                        <ControlTemplate TargetType="RepeatButton">
                          <Border Height="4" CornerRadius="2,0,0,2" Background="#7C6CFF"
                                  VerticalAlignment="Center" Margin="9,0,0,0"/>
                        </ControlTemplate>
                      </RepeatButton.Template>
                    </RepeatButton>
                  </Track.DecreaseRepeatButton>
                  <Track.IncreaseRepeatButton>
                    <RepeatButton Command="Slider.IncreaseLarge" Focusable="false">
                      <RepeatButton.Template>
                        <ControlTemplate TargetType="RepeatButton">
                          <Border Background="Transparent"/>
                        </ControlTemplate>
                      </RepeatButton.Template>
                    </RepeatButton>
                  </Track.IncreaseRepeatButton>
                  <Track.Thumb>
                    <Thumb Width="18" Height="18" Focusable="false">
                      <Thumb.Template>
                        <ControlTemplate TargetType="Thumb">
                          <Ellipse Fill="White" Stroke="#2A2F3E" StrokeThickness="1"/>
                        </ControlTemplate>
                      </Thumb.Template>
                    </Thumb>
                  </Track.Thumb>
                </Track>
              </Grid>
            </ControlTemplate>
            """);
        return s;
    }

    static readonly Brush OffTrack = Frozen(Mix(CLine, CBg, 0.25)),
        OffKnob = Frozen("#C7CCD8");

    /// <summary>
    /// 設定のスイッチ。トラックとノブだけを持ち、ラベルは行の側が持つ。
    /// 表のトグル4つは 2026-12-20 に畳んだ。日常的に触るミュートと、
    /// 月に何回も触らない合言葉やPC操作を同じ重さで並べると、下部が
    /// 操作盤になってしまうためだ。
    /// </summary>
    public sealed class Switch : System.Windows.Controls.Border
    {
        readonly System.Windows.Shapes.Ellipse _knob;
        bool _on;
        public event Action<bool>? Changed;
        public bool IsOn { get => _on; set { if (_on != value) { _on = value; Paint(); } } }
        public Switch()
        {
            // モック draw_slim.py の switch(): 42×23。輪郭の1px分だけ足す
            Width = 44; Height = 25;
            CornerRadius = new CornerRadius(12.5);
            BorderThickness = new Thickness(1);
            Cursor = System.Windows.Input.Cursors.Hand;
            VerticalAlignment = VerticalAlignment.Center;
            _knob = new System.Windows.Shapes.Ellipse { Width = 17, Height = 17,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
            var inside = new Grid();
            inside.Children.Add(_knob);
            Child = inside;
            MouseLeftButtonUp += (_, _) =>
            {
                if (!IsEnabled) return;
                _on = !_on; Paint(); Changed?.Invoke(_on);
            };
            MouseEnter += (_, _) => { Opacity = 0.9; };
            MouseLeave += (_, _) => Opacity = 1;
            Paint();
        }

        void Paint()
        {
            var knobX = _on ? 22.0 : 3.0;
            _knob.Margin = new Thickness(knobX, 0, 0, 0);
            Background = BorderBrush = _on ? Accent : OffTrack;
            _knob.Fill = _on ? Brushes.White : OffKnob;
        }
    }

    public static void Dark(Window w)
    {
        w.Background = Bg; w.Foreground = Text;
        w.FontFamily = new FontFamily("Yu Gothic UI, Meiryo, Segoe UI");
        // 既定のスクロールバーは明るい灰色で、炭色の上でそこだけ浮く
        w.Resources[typeof(ScrollBar)] = (Style)Xaml("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                   TargetType="ScrollBar">
              <Setter Property="Width" Value="10"/>
              <Setter Property="Background" Value="Transparent"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="ScrollBar">
                    <Grid Background="Transparent">
                      <Track x:Name="PART_Track" IsDirectionReversed="true">
                        <Track.DecreaseRepeatButton>
                          <RepeatButton Command="ScrollBar.PageUpCommand" Focusable="false">
                            <RepeatButton.Template>
                              <ControlTemplate TargetType="RepeatButton">
                                <Border Background="Transparent"/>
                              </ControlTemplate>
                            </RepeatButton.Template>
                          </RepeatButton>
                        </Track.DecreaseRepeatButton>
                        <Track.IncreaseRepeatButton>
                          <RepeatButton Command="ScrollBar.PageDownCommand" Focusable="false">
                            <RepeatButton.Template>
                              <ControlTemplate TargetType="RepeatButton">
                                <Border Background="Transparent"/>
                              </ControlTemplate>
                            </RepeatButton.Template>
                          </RepeatButton>
                        </Track.IncreaseRepeatButton>
                        <Track.Thumb>
                          <Thumb Focusable="false">
                            <Thumb.Template>
                              <ControlTemplate TargetType="Thumb">
                                <Border CornerRadius="4" Background="#2A2F3E" Margin="2,0,2,0"/>
                              </ControlTemplate>
                            </Thumb.Template>
                          </Thumb>
                        </Track.Thumb>
                      </Track>
                    </Grid>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """);
    }
}
