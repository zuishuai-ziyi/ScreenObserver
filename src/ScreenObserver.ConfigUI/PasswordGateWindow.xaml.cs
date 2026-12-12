using System.Windows;
using System.Windows.Input;
using ScreenObserver.Core.Config;
using ScreenObserver.Core.Runtime;

namespace ScreenObserver.ConfigUI;

/// <summary>
/// Password gate for the settings window (PLN-001 2.4).
/// Mode 1 (verify): existing password must match the PBKDF2 hash in config.
/// Mode 2 (firstRun): set a new password (entered twice).
/// </summary>
public partial class PasswordGateWindow : Window
{
    private readonly ConfigService _config;
    private readonly bool _firstRun;

    /// <summary>True when the gate passed (verified or a password was just set).</summary>
    public bool Succeeded { get; private set; }

    private PasswordGateWindow(ConfigService config, bool firstRun)
    {
        _config = config;
        _firstRun = firstRun;
        InitializeComponent();

        Title = RuntimeIdentity.Current;
        if (firstRun)
        {
            PromptText.Text = "设置主密码";
            HintText.Text = "首次使用：为主密码设置一个值（至少 6 位）。它用于保护设置窗口。";
            SecretBox.Tag = "once";
        }
        Loaded += (_, _) => SecretBox.Focus();
    }

    private void OnSecretKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnConfirm(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        var secret = SecretBox.Password;

        if (_firstRun)
        {
            if (SecretBox.Tag as string == "once")
            {
                if (secret.Length < 6)
                {
                    ErrorText.Text = "密码至少 6 位。";
                    return;
                }
                SecretBox.Clear();
                SecretBox.Tag = "twice";
                PromptText.Text = "再次输入主密码";
                HintText.Text = "重复一次以确认无误。";
                return;
            }

            if (secret.Length < 6)
            {
                ErrorText.Text = "两次输入不一致或过短，请重新设置。";
                SecretBox.Clear();
                SecretBox.Tag = "once";
                PromptText.Text = "设置主密码";
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            ErrorText.Text = "请输入密码。";
            return;
        }

        try
        {
            if (_firstRun)
            {
                // second entry: store the hash
                _config.Mutate(cfg =>
                {
                    var (hash, salt) = PasswordHasher.Hash(secret);
                    cfg.Security.PasswordHash = hash;
                    cfg.Security.PasswordSalt = salt;
                });
                Succeeded = true;
                Close();
                return;
            }

            if (PasswordHasher.Verify(secret, _config.Current.Security.PasswordHash, _config.Current.Security.PasswordSalt))
            {
                Succeeded = true;
                Close();
            }
            else
            {
                ErrorText.Text = "密码不正确。";
                SecretBox.Clear();
                SecretBox.SelectAll();
            }
        }
        catch (Exception ex)
        {
            ErrorText.Text = "无法访问配置：" + ex.Message;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        Succeeded = false;
        Close();
    }

    /// <summary>Show the gate. Returns true when access is granted.</summary>
    public static bool RequestAccess(Window? owner, ConfigService config)
    {
        var security = config.Current.Security;
        var firstRun = string.IsNullOrEmpty(security.PasswordHash);
        var gate = new PasswordGateWindow(config, firstRun)
        {
            Owner = owner,
        };
        gate.ShowDialog();
        return gate.Succeeded;
    }
}
