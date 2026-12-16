using Ali.Core.Engines;
using Ali.Core.Settings;
using Ali.Engines.Cohere;
using Ali.Engines.Compare;
using Ali.Engines.Secrets;
using Ali.Engines.Soniox;
using Ali.Engines.Whisper;

namespace Ali.Engines;

/// <summary>앱 시작 시 EngineCatalog에 실제 엔진(Soniox, Whisper, Cohere, 비교 모드)을 등록한다.</summary>
public static class EngineRegistration
{
    public static void RegisterAll(EngineCatalog catalog, Func<AppSettings> settings, ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);

        catalog.Register(
            new EngineOption("soniox", "Soniox (실시간 번역)", IsSupported: true),
            () => CreateSoniox(settings(), secrets));

        catalog.Register(
            new EngineOption("whisper", "Whisper (로컬 원문)", IsSupported: true),
            () => CreateWhisper(settings()));

        catalog.Register(
            new EngineOption("compare", "비교 모드 (Soniox / Whisper)", IsSupported: true),
            () =>
            {
                var current = settings();
                return new CompareSpeechProvider(
                    CreateSoniox(current, secrets),
                    CreateWhisper(current),
                    isTranslationCompareSupported: false);
            });

        catalog.Register(
            new EngineOption(EngineIds.Cohere, "Cohere Transcribe 2 Nano (원격 서버 · 번역)", IsSupported: true),
            () => CreateCohereRemote(settings()));
    }

    private static SonioxSpeechProvider CreateSoniox(AppSettings settings, ISecretStore secrets)
    {
        string model = string.IsNullOrWhiteSpace(settings.SonioxModel) ? "stt-rt-v6" : settings.SonioxModel.Trim();
        string target = TargetOf(settings);
        var hints = BuildLanguageHints(settings.SourceLanguageHint, target);

        return new SonioxSpeechProvider(
            new SonioxOptions
            {
                Model = model,
                LanguageHints = hints,
                TargetLanguage = target
            },
            secrets);
    }

    private static string TargetOf(AppSettings settings) =>
        string.IsNullOrWhiteSpace(settings.TargetLanguage) ? "ko" : settings.TargetLanguage.Trim();

    private static WhisperSpeechProvider CreateWhisper(AppSettings settings)
    {
        string language = string.IsNullOrWhiteSpace(settings.SourceLanguageHint)
            ? "auto"
            : settings.SourceLanguageHint.Trim();

        return new WhisperSpeechProvider(new WhisperOptions
        {
            ModelPath = settings.WhisperModelPath ?? string.Empty,
            Language = language,
            TargetLanguage = TargetOf(settings)
        });
    }

    private static CohereRemoteSpeechProvider CreateCohereRemote(AppSettings settings)
    {
        Uri endpoint;
        if (SettingsInput.TryNormalizeWebSocketUrl(settings.RemoteServerUrl, out var normalized))
        {
            endpoint = new Uri(normalized, UriKind.Absolute);
        }
        else if (Uri.TryCreate((settings.RemoteServerUrl ?? string.Empty).Trim(), UriKind.Absolute, out var parsed))
        {
            endpoint = parsed;
        }
        else
        {
            endpoint = new Uri("invalid://invalid", UriKind.Absolute);
        }

        return new CohereRemoteSpeechProvider(new CohereRemoteOptions
        {
            Endpoint = endpoint,
            SourceLanguageHint = settings.SourceLanguageHint,
            TargetLanguage = TargetOf(settings),
        });
    }

    /// <summary>원문 힌트(비면 en)와 번역 언어. 둘이 같으면 하나만 보낸다.</summary>
    public static IReadOnlyList<string> BuildLanguageHints(string? sourceHint, string target)
    {
        string source = string.IsNullOrWhiteSpace(sourceHint) ? "en" : sourceHint.Trim();
        return string.Equals(source, target, StringComparison.OrdinalIgnoreCase)
            ? [source]
            : [source, target];
    }
}
