using TokenMonitor.App.Settings;
using TokenMonitor.Tests.TestSupport;

namespace TokenMonitor.Tests.App;

public class SettingsStoreTests
{
    [Fact]
    public void Load_ReturnsDefaults_WhenFileMissing()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(Path.Combine(temp.Path, "settings.json"));

        var settings = store.Load();

        Assert.Equal(new OverlaySettings(), settings);
    }

    [Fact]
    public void SaveThenLoad_RoundTrips()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(Path.Combine(temp.Path, "settings.json"));
        var original = new OverlaySettings
        {
            Left = 12.5,
            Top = 34.5,
            ClickThrough = true,
            AlwaysOnTop = false,
            Opacity = 0.5,
            Scale = 0.8,
            ShowClaude = false,
            ShowCodex = true,
            ShowAntigravity = false,
        };

        store.Save(original);
        var loaded = store.Load();

        Assert.Equal(original, loaded);
    }

    [Fact]
    public void Load_ReturnsDefaults_WhenFileExceedsSizeLimit()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, "{\"left\": 12.5, \"pad\": \"" + new string('x', 70 * 1024) + "\"}");
        var store = new SettingsStore(path);

        var settings = store.Load();

        Assert.Equal(new OverlaySettings(), settings);
    }

    [Fact]
    public void Load_ReturnsDefaults_WhenJsonIsCorrupted()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, "{ not valid json");
        var store = new SettingsStore(path);

        var settings = store.Load();

        Assert.Equal(new OverlaySettings(), settings);
    }

    [Theory]
    [InlineData(0.0, 0.2)]
    [InlineData(1.5, 1.0)]
    public void Load_ClampsOpacity(double storedOpacity, double expectedOpacity)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, $"{{\"opacity\":{storedOpacity}}}");
        var store = new SettingsStore(path);

        var settings = store.Load();

        Assert.Equal(expectedOpacity, settings.Opacity);
    }

    [Theory]
    [InlineData("0.1", 0.5)]
    [InlineData("3", 1.5)]
    public void Load_ClampsScale(string storedScale, double expectedScale)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, $"{{\"scale\":{storedScale}}}");
        var store = new SettingsStore(path);

        var settings = store.Load();

        Assert.Equal(expectedScale, settings.Scale);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(1000)]
    public void Load_FallsBackPollingInterval_WhenInvalid(int storedSeconds)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, $"{{\"pollingIntervalSeconds\":{storedSeconds}}}");
        var store = new SettingsStore(path);

        var settings = store.Load();

        Assert.Equal(180, settings.PollingIntervalSeconds);
    }

    [Fact]
    public void Load_KeepsValidPollingInterval()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, "{\"pollingIntervalSeconds\":900}");
        var store = new SettingsStore(path);

        var settings = store.Load();

        Assert.Equal(900, settings.PollingIntervalSeconds);
    }

    [Fact]
    public void Load_KeepsValidPollingInterval_AtThreeSeconds()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, "{\"pollingIntervalSeconds\":3}");
        var store = new SettingsStore(path);

        var settings = store.Load();

        Assert.Equal(3, settings.PollingIntervalSeconds);
    }

    [Theory]
    [InlineData(64 * 1024, true)]
    [InlineData(64 * 1024 + 1, false)]
    public void Load_UsesDefaults_WhenFileExceedsSizeLimit(int totalBytes, bool shouldParse)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        const string prefix = "{\"pollingIntervalSeconds\":900,\"pad\":\"";
        const string suffix = "\"}";
        File.WriteAllText(path, prefix + new string('a', totalBytes - prefix.Length - suffix.Length) + suffix);
        var store = new SettingsStore(path);

        var settings = store.Load();

        Assert.Equal(shouldParse ? 900 : 180, settings.PollingIntervalSeconds);
    }

    [Fact]
    public void Save_DoesNotLeaveTemporaryFile()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        var store = new SettingsStore(path);

        store.Save(new OverlaySettings());

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
    }
}
