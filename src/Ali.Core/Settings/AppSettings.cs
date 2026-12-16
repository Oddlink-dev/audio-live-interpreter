using System.Text.Json;
using System.Text.Json.Serialization;
using Ali.Core.Modes;

namespace Ali.Core.Settings;

public sealed record AppSettings     // 시크릿 필드 금지 — API 키는 Ali.Engines의 WindowsCredentialStore 전용(ADR 0001 #8)
{
    public string? CaptureDeviceId { get; init; }      // null = 시스템 기본 장치
    public string? RenderDeviceId { get; init; }
    public OutputMode OutputMode { get; init; } = OutputMode.CaptionOnly;   // R1: 하울링 방지 기본값
    public string EngineId { get; init; } = "fake";
    public double CaptionFontSize { get; init; } = 18;  // 범위 12~40, 단계 2
    public string? WhisperModelPath { get; init; }      // R18 (M2 사용)
    public string SourceLanguageHint { get; init; } = "en";
    public string TargetLanguage { get; init; } = "ko";   // 번역 언어. 메인 창 오른쪽 헤더에서 바꾼다
    public string SonioxModel { get; init; } = "stt-rt-v6";
    public string? MinutesFolderPath { get; init; }     // null = 내 문서\ALI\Minutes 기본 경로
    public string RemoteServerUrl { get; init; } = SettingsInput.DefaultRemoteServerUrl;
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ALI", "settings.json");

    public static string LegacyDefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TLI", "settings.json");

    private readonly string _filePath;
    private readonly object _saveLock = new();

    public SettingsStore(string filePath) => _filePath = filePath;

    /// <summary>파일 없음·JSON 손상이면 기본값을 돌려준다. 예외를 던지지 않는다.</summary>
    public AppSettings Load()
    {
        if (!File.Exists(_filePath)) return new AppSettings();

        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_filePath), Options) ?? new AppSettings();
            return settings with { CaptionFontSize = Math.Clamp(settings.CaptionFontSize, 12, 40) };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    /// <summary>디렉터리를 만들고 저장마다 고유한 임시 파일에 쓴 뒤 원자적으로 교체한다.</summary>
    public void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(_filePath))!;
        Directory.CreateDirectory(directory);

        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        lock (_saveLock)
        {
            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, Options));
                File.Move(tempPath, _filePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }
    }
}
