using ScreenObserver.Core.Config;
using ScreenObserver.Core.Interop;
using ScreenObserver.Core.Runtime;
using Xunit;

namespace Core.Tests;

public class ConfigCryptoTests
{
    [Fact]
    public void SealUnseal_RoundTrips()
    {
        const string json = """{"version":1,"schedule":{"rules":[{"name":"测试 rule"}]}}""";
        var sealedBytes = ConfigCrypto.Seal(json);

        Assert.NotEmpty(sealedBytes);
        Assert.Equal(1, sealedBytes[0]); // version byte

        var roundTripped = ConfigCrypto.Unseal(sealedBytes);
        Assert.Equal(json, roundTripped);
    }

    [Fact]
    public void Unseal_TamperedPayload_Throws()
    {
        var sealedBytes = ConfigCrypto.Seal("some payload");
        sealedBytes[^1] ^= 0xFF;
        Assert.ThrowsAny<Exception>(() => ConfigCrypto.Unseal(sealedBytes));
    }

    [Fact]
    public void Unseal_Garbage_Throws()
    {
        Assert.ThrowsAny<Exception>(() => ConfigCrypto.Unseal([1, 2, 3]));
    }
}

public class PasswordHasherTests
{
    [Fact]
    public void HashVerify_RoundTrip()
    {
        var (hash, salt) = PasswordHasher.Hash("correct horse battery staple");
        Assert.NotEmpty(hash);
        Assert.NotEmpty(salt);
        Assert.True(PasswordHasher.Verify("correct horse battery staple", hash, salt));
        Assert.False(PasswordHasher.Verify("wrong password", hash, salt));
    }

    [Fact]
    public void Hash_UniqueSaltsPerCall()
    {
        var (hash1, salt1) = PasswordHasher.Hash("same password");
        var (hash2, salt2) = PasswordHasher.Hash("same password");
        Assert.NotEqual(hash1, hash2);
        Assert.NotEqual(salt1, salt2);
    }
}

public class ConfigServiceTests : IDisposable
{
    private readonly string _root;

    public ConfigServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "so-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    [Fact]
    public void Mutate_Persists_AndNotifiesSubscribers()
    {
        var paths = AppPaths.ForRoot(_root);
        using var service = new ConfigService(paths);

        Assert.False(service.ExistsOnDisk);
        var originalFps = service.Current.Capture.Fps;

        var notified = 0;
        using var sub = service.Subscribe(_ => notified++);

        service.Mutate(cfg => cfg.Capture.Fps = 15);

        Assert.Equal(1, notified);
        Assert.Equal(15, service.Current.Capture.Fps);
        Assert.True(service.ExistsOnDisk);

        // A fresh service over the same root must load the persisted value.
        using var service2 = new ConfigService(paths);
        Assert.Equal(15, service2.Current.Capture.Fps);
    }

    [Fact]
    public void CorruptFile_IsQuarantined_AndDefaultsLoad()
    {
        var paths = AppPaths.ForRoot(_root);
        paths.EnsureDirectories();
        File.WriteAllBytes(paths.ConfigFile, [0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x99]);

        var errors = 0;
        using var service = new ConfigService(paths);
        service.ConfigError += _ => errors++;

        Assert.NotNull(service.Current);
        Assert.Equal(10, service.Current.Capture.Fps); // defaults

        var quarantine = Directory.GetFiles(paths.ConfigDir, "*.corrupt.*");
        Assert.Single(quarantine);
    }

    [Fact]
    public void HotReload_PicksUpExternalWrites()
    {
        var paths = AppPaths.ForRoot(_root);
        using var service = new ConfigService(paths);
        service.Mutate(cfg => cfg.Capture.Fps = 12);

        // External second instance writes another value.
        using var writer = new ConfigService(paths);
        writer.Mutate(cfg => cfg.Capture.Fps = 20);

        // Watcher debounce is 500ms.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && service.Current.Capture.Fps != 20)
        {
            Thread.Sleep(100);
        }
        Assert.Equal(20, service.Current.Capture.Fps);
    }

    [Fact]
    public void Mutate_SuppressesOwnWatcherEcho()
    {
        var paths = AppPaths.ForRoot(_root);
        using var service = new ConfigService(paths);

        var notifications = 0;
        using var sub = service.Subscribe(_ => notifications++);

        service.Mutate(cfg => cfg.Capture.SegmentMinutes = 30);
        service.Mutate(cfg => cfg.Capture.SegmentMinutes = 45);

        // Two explicit notifications, no watcher echo on top.
        Thread.Sleep(1500);
        Assert.Equal(2, notifications);
    }
}

public class HotkeySpecTests
{
    [Fact]
    public void TryParse_StandardSpecs()
    {
        Assert.True(HotkeySpec.TryParse("Ctrl+Alt+Shift+F9", out var mods, out var vk));
        Assert.Equal((uint)(NativeMethods.MOD_ALT | NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT), mods);
        Assert.Equal(0x78u, vk); // VK_F9

        // Bare key without modifier is rejected (would collide with typing).
        Assert.False(HotkeySpec.TryParse("F10", out _, out _));

        Assert.True(HotkeySpec.TryParse("Ctrl+Shift+D", out _, out vk));
        Assert.Equal(0x44u, vk); // VK 'D'

        // Duplicate modifiers are tolerated (they OR together).
        Assert.True(HotkeySpec.TryParse("Ctrl+Ctrl+F9", out mods, out _));
        Assert.Equal((uint)NativeMethods.MOD_CONTROL, mods);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+F9+Extra")]
    [InlineData("NotAKey")]
    [InlineData("F9")] // modifier required
    public void TryParse_InvalidSpecs(string spec)
    {
        Assert.False(HotkeySpec.TryParse(spec, out _, out _));
    }

    [Fact]
    public void Format_RoundTrips()
    {
        var ok = HotkeySpec.TryParse("Ctrl+Alt+Shift+F10", out var mods, out var vk);
        Assert.True(ok);
        var formatted = HotkeySpec.Format(mods, vk);
        Assert.Equal("Ctrl+Alt+Shift+F10", formatted);
    }
}
