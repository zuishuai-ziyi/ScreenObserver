using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ScreenObserver.App.UI;

/// <summary>
/// Self-closing corner bubble (PLN-001 2.3): session end / manual state feedback.
/// Shown only for planned window end and manual stop  never for rotation, idle pause,
/// config restarts. Auto-dismiss after the configured seconds with a fade-out.
/// </summary>
internal static class EndBubble
{
    // Theme tokens (PLN-001 4.5)
    private static readonly Color PanelColor = FromHex(0xF8, 0xFB, 0xFD);
    private static readonly Color BorderColor = FromHex(0xC7, 0xD7, 0xE4);
    private static readonly Color TextColor = FromHex(0x1C, 0x33, 0x46);
    private static readonly Color AccentColor = FromHex(0x2C, 0x7D, 0xA0);
    private static readonly Color WarnColor = FromHex(0x9C, 0x6D, 0x1E);
    private static readonly Color ErrorColor = FromHex(0xBA, 0x4A, 0x42);

    private static readonly List<Window> OpenBubbles = [];

    /// <summary>Show a bubble bottom-right. Thread-safe: marshals to the UI dispatcher.</summary>
    public static void Show(string message, int seconds, BubbleTone tone = BubbleTone.Neutral)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        if (dispatcher.CheckAccess())
        {
            Create(message, seconds, tone);
        }
        else
        {
            dispatcher.BeginInvoke(() => Create(message, seconds, tone));
        }
    }

    private static void Create(string message, int seconds, BubbleTone tone)
    {
        var accent = tone switch
        {
            BubbleTone.Warning => WarnColor,
            BubbleTone.Error => ErrorColor,
            _ => AccentColor,
        };

        var text = new TextBlock
        {
            Text = message,
            Foreground = new SolidColorBrush(TextColor),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
        };
        var dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = new SolidColorBrush(accent),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 10, 0),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot);
        row.Children.Add(text);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, PanelColor.R, PanelColor.G, PanelColor.B)),
            BorderBrush = new SolidColorBrush(BorderColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 10, 16, 10),
            Child = row,
        };

        var bubble = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = card,
        };

        // stack bubbles upward if several are open
        var work = SystemParameters.WorkArea;
        bubble.Left = work.Right - 300 - 24;
        var top = work.Bottom - 70 - 24;
        lock (OpenBubbles)
        {
            top -= OpenBubbles.Count * 64;
            OpenBubbles.Add(bubble);
        }
        bubble.Top = top;

        bubble.Show();

        var lifetime = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 30));
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = lifetime,
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Dismiss(bubble);
        };
        timer.Start();
    }

    private static void Dismiss(Window bubble)
    {
        lock (OpenBubbles)
        {
            OpenBubbles.Remove(bubble);
        }
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(350))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) => bubble.Close();
        var root = (UIElement?)bubble.Content;
        if (root != null)
        {
            root.BeginAnimation(UIElement.OpacityProperty, fade);
        }
        else
        {
            bubble.Close();
        }
    }

    private static Color FromHex(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
}

internal enum BubbleTone
{
    Neutral,
    Warning,
    Error,
}
