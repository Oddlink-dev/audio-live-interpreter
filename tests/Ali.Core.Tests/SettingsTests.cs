using Ali.Core.Modes;
using Ali.Core.Settings;

namespace Ali.Core.Tests;

public class SettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ali-settings-tests-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Load_Missing_ReturnsDefaults()
    {
        var store = new SettingsStore(Path.Combine(_root, "missing.json"));

        var settings = store.Load();

        Assert.Null(settings.CaptureDeviceId);
        Assert.Null(settings.RenderDeviceId);
        Assert.Equal(OutputMode.CaptionOnly, settings.OutputMode);
        Assert.Equal("fake", settings.EngineId);
        Assert.Equal(18, settings.CaptionFontSize);
        Assert.Null(settings.WhisperModelPath);
        Assert.Equal("en", settings.SourceLanguageHint);
        Assert.Equal("ko", settings.TargetLanguage);
        Assert.Equal("stt-rt-v6", settings.SonioxModel);
        Assert.Null(settings.MinutesFolderPath);
        Assert.Equal("ws://100.92.119.24:8790/ws/transcribe", settings.RemoteServerUrl);
    }

    [Fact]
    public void Load_Corrupt_ReturnsDefaults()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "corrupt.json");
        File.WriteAllText(path, "{ \"OutputMode\": \"Both\", ");

        var settings = new SettingsStore(path).Load();

        Assert.Equal(new AppSettings(), settings);
    }

    [Fact]
    public void Load_FileLockedByAnotherWriter_ReturnsDefaults()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "locked.json");
        File.WriteAllText(path, "{ \"EngineId\": \"soniox\" }");
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var settings = new SettingsStore(path).Load();

        Assert.Equal(new AppSettings(), settings);
    }

    [Theory]
    [InlineData(0, 12)]
    [InlineData(-5, 12)]
    [InlineData(999, 40)]
    public void Load_OutOfRangeFontSize_IsClamped(int fontSize, int expected)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "font.json");
        File.WriteAllText(path, $"{{ \"CaptionFontSize\": {fontSize} }}");

        var settings = new SettingsStore(path).Load();

        Assert.Equal(expected, settings.CaptionFontSize);
    }

    [Fact]
    public void Save_ConcurrentCalls_AllSucceedAndLeaveNoTempFiles()
    {
        var path = Path.Combine(_root, "concurrent", "settings.json");
        var store = new SettingsStore(path);

        Parallel.For(0, 50, i => store.Save(new AppSettings { EngineId = $"engine-{i}" }));

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        Assert.NotEqual(new AppSettings(), store.Load());
    }

    [Fact]
    public void SaveLoad_RoundTrip()
    {
        var path = Path.Combine(_root, "nested", "settings.json");
        var store = new SettingsStore(path);
        var expected = new AppSettings
        {
            CaptureDeviceId = "capture-1",
            RenderDeviceId = "render-1",
            OutputMode = OutputMode.Both,
            EngineId = "soniox",
            CaptionFontSize = 24,
            WhisperModelPath = @"C:\models\ggml-small.bin",
            SourceLanguageHint = "ko",
            TargetLanguage = "en",
            SonioxModel = "stt-rt-v5",
            MinutesFolderPath = @"C:\Minutes\ALI",
            RemoteServerUrl = "wss://cohere.internal:9443/ws/transcribe",
        };

        store.Save(expected);
        var loaded = new SettingsStore(path).Load();

        Assert.Equal(expected, loaded);
        Assert.Contains("\"Both\"", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(null, "ws://100.92.119.24:8790/ws/transcribe")]
    [InlineData("", "ws://100.92.119.24:8790/ws/transcribe")]
    [InlineData("   ", "ws://100.92.119.24:8790/ws/transcribe")]
    [InlineData("ws://100.92.119.24:8790/ws/transcribe", "ws://100.92.119.24:8790/ws/transcribe")]
    [InlineData("  wss://nano.internal:8443/ws/transcribe  ", "wss://nano.internal:8443/ws/transcribe")]
    [InlineData("WS://LocalHost:8790/ws/transcribe", "ws://localhost:8790/ws/transcribe")]
    public void TryNormalizeWebSocketUrl_ValidOrBlank_Normalizes(string? input, string expected)
    {
        var ok = SettingsInput.TryNormalizeWebSocketUrl(input, out var normalized);

        Assert.True(ok);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("http://100.92.119.24:8790/ws/transcribe")]
    [InlineData("https://nano.internal/ws/transcribe")]
    [InlineData("ftp://nano.internal/ws")]
    [InlineData("ws://")]
    [InlineData("ws:///ws/transcribe")]
    [InlineData("ws://:8790/ws/transcribe")]
    [InlineData("ws://host with space/ws")]
    [InlineData("not-a-url")]
    public void TryNormalizeWebSocketUrl_Invalid_ReturnsFalse(string input)
    {
        var ok = SettingsInput.TryNormalizeWebSocketUrl(input, out var normalized);

        Assert.False(ok);
        Assert.Equal(string.Empty, normalized);
    }
}
