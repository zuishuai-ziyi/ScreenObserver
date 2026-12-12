using System.Windows;
using System.Windows.Controls;
using ScreenObserver.App.Hosting;

namespace ScreenObserver.App.UI.Pages;

/// <summary>WebDAV 页：上传模式 + 服务器 + 连接测试 + 传输选项。</summary>
public partial class WebDavPage : UserControl, ISettingsPage
{
    private readonly HostContext Host;
    public WebDavPage(HostContext host)
    {
        Host = host;
        InitializeComponent();
        LoadFromConfig();
        Host.Config.Subscribe(OnConfigReloaded);
    }

    private bool _loading;

    private void OnConfigReloaded(Core.Config.AppConfig config)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_touched) return;
            _loading = true;
            LoadFromConfig();
            _loading = false;
        });
    }

    private volatile bool _touched;

    private void LoadFromConfig()
    {
        var upload = Host.Config.Current.Upload;
        SelectByTag(ModeCombo, upload.Mode);
        ServerBox.Text = upload.Server;
        UserBox.Text = upload.Auth.User;
        SecretBox.Password = upload.Auth.Secret;
        FingerprintBox.Text = upload.CertFingerprint;
        SelectByTag(VerifyCombo, upload.Verify);
        ConcurrencyBox.Text = upload.Concurrency.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void SelectByTag(ComboBox combo, string? tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && (item.Tag as string) == tag)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private static string? SelectedTag(ComboBox combo) =>
        combo.SelectedItem is ComboBoxItem item ? item.Tag as string : null;

    private void OnFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _touched = true;
        var mode = SelectedTag(ModeCombo) ?? "immediate";
        var verify = SelectedTag(VerifyCombo) ?? "size";
        var concurrency = int.TryParse(ConcurrencyBox.Text.Trim(), out var c) && c is >= 1 and <= 4 ? c : 1;
        var server = ServerBox.Text.Trim();
        var user = UserBox.Text.Trim();
        var fingerprint = FingerprintBox.Text.Trim();
        var secret = SecretBox.Password;
        SettingsSaver.SaveDebounced(this, Host, cfg =>
        {
            cfg.Upload.Mode = mode;
            cfg.Upload.Server = server;
            cfg.Upload.Auth.Type = "basic";
            cfg.Upload.Auth.User = user;
            cfg.Upload.Auth.Secret = secret;
            cfg.Upload.CertFingerprint = fingerprint;
            cfg.Upload.Verify = verify;
            cfg.Upload.Concurrency = concurrency;
        });
    }

    private void OnSecretChanged(object sender, RoutedEventArgs e) => OnFieldChanged(sender, e);

    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        OnFieldChanged(sender, e);
    }

    private async void OnTestConnection(object sender, RoutedEventArgs e)
    {
        TestButton.IsEnabled = false;
        TestResultText.Text = "正在测试…";
        TestResultText.Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("SecondaryBrush");
        try
        {
            var server = ServerBox.Text.Trim();
            var user = UserBox.Text.Trim();
            var secret = SecretBox.Password;
            var result = await Core.Upload.DavProbe.TestAsync(server, user, secret);
            TestResultText.Text = result.Message;
            TestResultText.Foreground = result.Reachable
                ? (System.Windows.Media.Brush)Application.Current.FindResource("AccentBrush")
                : (System.Windows.Media.Brush)Application.Current.FindResource("ErrorBrush");
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }
}
