using System.Windows.Interop;
using ScreenObserver.Core.Interop;

namespace ScreenObserver.App.Hosting;

/// <summary>
/// Global hotkey listener (PLN-001 3.3): message-only window + RegisterHotKey.
/// Settings = Ctrl+Alt+Shift+F9 (default), Toggle = Ctrl+Alt+Shift+F10 (default)  both configurable.
/// Registration conflicts are reported (never fatal): the hotkey stays dead until re-registered.
/// </summary>
internal sealed class HotkeyListener : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int SettingsId = 0x534F; // "SO"
    private const int ToggleId = 0x5350;

    private HwndSource? _source;

    public event Action? SettingsPressed;
    public event Action? TogglePressed;
    public event Action<string>? RegistrationFailed;

    /// <summary>(Re-)register from current config. Unregisters everything first.</summary>
    public void Apply(string settingsHotkey, string toggleHotkey)
    {
        Teardown();

        if (_source == null)
        {
            var parameters = new HwndSourceParameters("so-hotkey", 0, 0)
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE: message-only, no broadcasts
            };
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);
        }

        RegisterOne(SettingsId, settingsHotkey, "settings");
        RegisterOne(ToggleId, toggleHotkey, "toggle");
    }

    private void RegisterOne(int id, string spec, string name)
    {
        if (!TryParse(spec, out var mods, out var vk))
        {
            RegistrationFailed?.Invoke($"hotkey '{spec}' ({name}) could not be parsed");
            return;
        }
        if (!NativeMethods.RegisterHotKey(_source!.Handle, id, mods, vk))
        {
            RegistrationFailed?.Invoke($"hotkey '{spec}' ({name}) is already taken by another program");
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            var id = wParam.ToInt32();
            switch (id)
            {
                case SettingsId:
                    handled = true;
                    SettingsPressed?.Invoke();
                    break;
                case ToggleId:
                    handled = true;
                    TogglePressed?.Invoke();
                    break;
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>Parse "Ctrl+Alt+Shift+F10" style specs (case-insensitive; Win key allowed).</summary>
    internal static bool TryParse(string spec, out uint mods, out uint vk)
    {
        mods = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(spec)) return false;

        var keyToken = "";
        foreach (var raw in spec.Split('+'))
        {
            var token = raw.Trim();
            if (token.Length == 0) continue;
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                mods |= NativeMethods.MOD_CONTROL;
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                mods |= NativeMethods.MOD_ALT;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                mods |= NativeMethods.MOD_SHIFT;
            }
            else if (token.Equals("Win", StringComparison.OrdinalIgnoreCase) || token.Equals("Meta", StringComparison.OrdinalIgnoreCase))
            {
                mods |= NativeMethods.MOD_WIN;
            }
            else if (keyToken.Length == 0)
            {
                keyToken = token;
            }
            else
            {
                return false; // two non-modifier tokens
            }
        }

        if (keyToken.Length == 0 || mods == 0) return false;
        if (!Enum.TryParse<System.Windows.Input.Key>(keyToken, true, out var key)) return false;
        vk = (uint)System.Windows.Input.KeyInterop.VirtualKeyFromKey(key);
        return vk != 0;
    }

    private void Teardown()
    {
        if (_source == null) return;
        _ = NativeMethods.UnregisterHotKey(_source.Handle, SettingsId);
        _ = NativeMethods.UnregisterHotKey(_source.Handle, ToggleId);
    }

    public void Dispose()
    {
        Teardown();
        _source?.RemoveHook(WndProc);
        _source?.Dispose();
        _source = null;
    }
}
