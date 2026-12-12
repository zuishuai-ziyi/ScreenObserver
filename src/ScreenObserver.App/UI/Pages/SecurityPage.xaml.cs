using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ScreenObserver.App.Hosting;
using ScreenObserver.Core.Config;

namespace ScreenObserver.App.UI.Pages;

/// <summary>安全页：修改主密码 + 热键设置。</summary>
public partial class SecurityPage : UserControl, ISettingsPage
{
    private readonly HostContext Host;
    public SecurityPage(HostContext host)
    {
        Host = host;
        InitializeComponent();
        SettingsHotkeyBox.Text = Host.Config.Current.Hotkeys.Settings;
        ToggleHotkeyBox.Text = Host.Config.Current.Hotkeys.Toggle;
    }

    private void OnChangePassword(object sender, RoutedEventArgs e)
    {
        var current = CurrentBox.Password;
        var newSecret = NewBox.Password;
        var repeat = RepeatBox.Password;

        var hasPassword = !string.IsNullOrEmpty(Host.Config.Current.Security.PasswordHash);

        if (hasPassword)
        {
            if (string.IsNullOrEmpty(current))
            {
                ShowChangeResult("请先输入当前密码。", error: true);
                return;
            }
            if (!PasswordHasher.Verify(current, Host.Config.Current.Security.PasswordHash,
                    Host.Config.Current.Security.PasswordSalt))
            {
                ShowChangeResult("当前密码不正确。", error: true);
                return;
            }
        }

        if (newSecret != repeat)
        {
            ShowChangeResult("两次输入的新密码不一致。", error: true);
            return;
        }

        if (!string.IsNullOrEmpty(newSecret) && newSecret.Length < 6)
        {
            ShowChangeResult("新密码至少 6 位。", error: true);
            return;
        }

        try
        {
            Host.Config.Mutate(cfg =>
            {
                if (string.IsNullOrEmpty(newSecret))
                {
                    cfg.Security.PasswordHash = "";
                    cfg.Security.PasswordSalt = "";
                }
                else
                {
                    var (hash, salt) = PasswordHasher.Hash(newSecret);
                    cfg.Security.PasswordHash = hash;
                    cfg.Security.PasswordSalt = salt;
                }
            });
            CurrentBox.Clear();
            NewBox.Clear();
            RepeatBox.Clear();
            ShowChangeResult(string.IsNullOrEmpty(newSecret)
                ? "已清除主密码保护。"
                : "主密码已更新。");
        }
        catch (Exception ex)
        {
            ShowChangeResult("保存失败：" + ex.Message, error: true);
        }
    }

    private void ShowChangeResult(string text, bool error = false)
    {
        ChangeResultText.Text = text;
        ChangeResultText.Foreground = (System.Windows.Media.Brush)Application.Current.FindResource(
            error ? "ErrorBrush" : "AccentBrush");
    }

    private void OnSettingsHotkeyKeyDown(object sender, KeyEventArgs e) =>
        CaptureHotkey(e, "settings", SettingsHotkeyBox);

    private void OnToggleHotkeyKeyDown(object sender, KeyEventArgs e) =>
        CaptureHotkey(e, "toggle", ToggleHotkeyBox);

    private void CaptureHotkey(KeyEventArgs e, string slot, TextBox display)
    {
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None)
            return; // 等待非修饰键

        var parts = new List<string>();
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");

        if (parts.Count == 0)
        {
            display.Text = "需要至少一个修饰键（Ctrl/Alt/Shift/Win）。";
            return;
        }

        // 生成组合描述
        var name = key.ToString();
        parts.Add(name);
        var spec = string.Join("+", parts);

        if (!Hosting.HotkeyListener.TryParse(spec, out _, out _))
        {
            display.Text = "无法注册此组合（可能被占用或格式不支持）。";
            return;
        }

        display.Text = spec;
        SettingsSaver.SaveDebounced(this, Host, cfg =>
        {
            if (slot == "settings") cfg.Hotkeys.Settings = spec;
            else cfg.Hotkeys.Toggle = spec;
        });
    }

    private void OnHotkeyReset(object sender, RoutedEventArgs e)
    {
        var isSettings = ReferenceEquals(sender, SettingsHotkeyReset) ||
                         (sender is TextBox box && ReferenceEquals(box, SettingsHotkeyBox));
        var @default = isSettings ? "Ctrl+Alt+Shift+F9" : "Ctrl+Alt+Shift+F10";
        if (isSettings) SettingsHotkeyBox.Text = @default;
        else ToggleHotkeyBox.Text = @default;
        SettingsSaver.SaveDebounced(this, Host, cfg =>
        {
            if (isSettings) cfg.Hotkeys.Settings = @default;
            else cfg.Hotkeys.Toggle = @default;
        });
    }
}
