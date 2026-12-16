using System.Text;
using System.Text.Json;
using Ali.Core.Settings;

namespace Ali.Engines.Cohere;

/// <summary>Cohere Transcribe 2 Nano 원격 WebSocket 서버 연결 옵션.</summary>
public sealed record CohereRemoteOptions
{
    private readonly string _sourceLanguageHint = "auto";
    private readonly string _targetLanguage = "ko";

    public Uri Endpoint { get; init; } = new(SettingsInput.DefaultRemoteServerUrl);

    public string SourceLanguageHint
    {
        get => _sourceLanguageHint;
        init => _sourceLanguageHint = string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim();
    }

    public string TargetLanguage
    {
        get => _targetLanguage;
        init => _targetLanguage = string.IsNullOrWhiteSpace(value) ? "ko" : value.Trim();
    }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan FlushTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public override string ToString() => nameof(CohereRemoteOptions);
}

/// <summary>Cohere 원격 서버가 내려주는 JSON 메시지.</summary>
public sealed record CohereServerMessage(
    string Type,
    string? SentenceId,
    string? SourceText,
    string? SourceLanguage,
    string? SourceState,
    string? TargetText,
    string? TranslationState,
    string? Message);

/// <summary>Cohere 원격 WebSocket 프로토콜 직렬화/파싱기.</summary>
public static class CohereRemoteProtocol
{
    public static string BuildConfigJson(string? sourceLanguage, string? targetLanguage)
    {
        string normalizedSource = string.IsNullOrWhiteSpace(sourceLanguage) ? "auto" : sourceLanguage.Trim();
        string normalizedTarget = string.IsNullOrWhiteSpace(targetLanguage) ? "ko" : targetLanguage.Trim();

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "config");
            writer.WriteString("source_language", normalizedSource);
            writer.WriteString("target_language", normalizedTarget);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string BuildFlushJson() => "{\"type\":\"flush\"}";

    public static string BuildPingJson() => "{\"type\":\"ping\"}";

    public static CohereServerMessage ParseServerMessage(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new CohereServerMessage(string.Empty, null, null, null, null, null, null, null);
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Cohere 서버 메시지는 JSON 객체여야 합니다.");
        }

        string type = (TryGetString(root, "type") ?? string.Empty).Trim().ToLowerInvariant();
        string? sentenceId = TryGetString(root, "sentence_id");
        string? sourceText = TryGetString(root, "source_text");
        string? sourceLanguage = TryGetString(root, "source_language");
        string? sourceState = TryGetString(root, "source_state");
        string? targetText = TryGetString(root, "target_text");
        string? translationState = TryGetString(root, "translation_state");
        string? message = TryGetString(root, "message");

        return new CohereServerMessage(
            type,
            sentenceId,
            sourceText,
            sourceLanguage,
            sourceState,
            targetText,
            translationState,
            message);
    }

    private static string? TryGetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
