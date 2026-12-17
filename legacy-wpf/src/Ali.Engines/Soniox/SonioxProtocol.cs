using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

namespace Ali.Engines.Soniox;

public sealed record SonioxOptions
{
    public Uri Endpoint { get; init; } = new("wss://stt-rt.soniox.com/transcribe-websocket");
    public string Model { get; init; } = "stt-rt-v6";
    public IReadOnlyList<string> LanguageHints { get; init; } = ["en", "ko"];
    public string TargetLanguage { get; init; } = "ko";
    public bool EnableEndpointDetection { get; init; } = true;
    public int MaxEndpointDelayMs { get; init; } = 1000;
    public int MaxReconnectAttempts { get; init; } = 5;
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(16);
    public int SoftSplitCharLimit { get; init; } = 200;
}

public sealed record SonioxToken(
    string Text,
    bool IsFinal,
    string TranslationStatus,
    string? Language,
    string? SourceLanguage,
    int? StartMs,
    int? EndMs);

public sealed record SonioxServerMessage(
    IReadOnlyList<SonioxToken> Tokens,
    bool Finished,
    long? FinalAudioProcMs,
    long? TotalAudioProcMs,
    int? ErrorCode,
    string? ErrorType,
    string? ErrorMessage,
    string? RequestId);

public enum SonioxErrorKind
{
    AuthFailure,
    InvalidRequest,
    MaxDurationReached,
    Transient,
    Unknown
}

public sealed record SonioxErrorDecision(SonioxErrorKind Kind, bool ShouldReconnect, string UserMessage);

public static class SonioxProtocolCodec
{
    public static string BuildConfigJson(SonioxOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", options.Model);
            writer.WriteString("audio_format", "pcm_s16le");
            writer.WriteNumber("sample_rate", 16000);
            writer.WriteNumber("num_channels", 1);

            if (options.LanguageHints.Count > 0)
            {
                writer.WriteStartArray("language_hints");
                foreach (string hint in options.LanguageHints)
                {
                    if (!string.IsNullOrWhiteSpace(hint))
                    {
                        writer.WriteStringValue(hint.Trim());
                    }
                }

                writer.WriteEndArray();
            }

            writer.WriteBoolean("enable_endpoint_detection", options.EnableEndpointDetection);
            if (options.EnableEndpointDetection)
            {
                int delayMs = Math.Clamp(options.MaxEndpointDelayMs, 500, 3000);
                writer.WriteNumber("max_endpoint_delay_ms", delayMs);
            }

            if (!string.IsNullOrWhiteSpace(options.TargetLanguage))
            {
                writer.WriteStartObject("translation");
                writer.WriteString("type", "one_way");
                writer.WriteString("target_language", options.TargetLanguage.Trim());
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string BuildKeepAliveJson() => "{\"keep_alive\":true}";

    public static SonioxServerMessage ParseServerMessage(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new SonioxServerMessage(Array.Empty<SonioxToken>(), false, null, null, null, null, null, null);
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tokens = new List<SonioxToken>();
        if (root.TryGetProperty("tokens", out var tokensElem) && tokensElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tokensElem.EnumerateArray())
            {
                string text = TryGetString(item, "text") ?? string.Empty;
                bool isFinal = TryGetBool(item, "is_final") ?? false;
                string status = TryGetString(item, "translation_status") ?? "none";
                string? language = TryGetString(item, "language");
                string? sourceLanguage = TryGetString(item, "source_language");
                int? startMs = TryGetInt32(item, "start_ms");
                int? endMs = TryGetInt32(item, "end_ms");

                tokens.Add(new SonioxToken(text, isFinal, status, language, sourceLanguage, startMs, endMs));
            }
        }

        bool finished = TryGetBool(root, "finished") ?? false;
        long? finalAudioProcMs = TryGetInt64(root, "final_audio_proc_ms");
        long? totalAudioProcMs = TryGetInt64(root, "total_audio_proc_ms");
        int? errorCode = TryGetInt32(root, "error_code");
        string? errorType = TryGetString(root, "error_type");
        string? errorMessage = TryGetString(root, "error_message");
        string? requestId = TryGetString(root, "request_id");

        return new SonioxServerMessage(
            tokens,
            finished,
            finalAudioProcMs,
            totalAudioProcMs,
            errorCode,
            errorType,
            errorMessage,
            requestId);
    }

    private static string? TryGetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool? TryGetBool(JsonElement element, string property)
        => element.TryGetProperty(property, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean()
            : null;

    private static int? TryGetInt32(JsonElement element, string property)
        => element.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
            ? v
            : null;

    private static long? TryGetInt64(JsonElement element, string property)
        => element.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long v)
            ? v
            : null;
}

/// <summary>Soniox 오류 분류기. UserMessage는 서버 본문이나 키를 절대 포함하지 않는 고정 문구만 반환한다.</summary>
public static class SonioxErrorClassifier
{
    public const string MsgAuthFailure = "Soniox API 키 인증에 실패했습니다 — [설정]에서 API 키를 확인하세요.";
    public const string MsgInsufficientCredits = "Soniox 계정 크레딧 또는 할당량이 부족합니다 — 계정 상태를 확인하세요.";
    public const string MsgConnectionReplaced = "다른 연결로 인해 Soniox 세션이 종료되었습니다.";
    public const string MsgInvalidRequest = "Soniox 요청 설정에 오류가 있습니다 — 모델과 언어 설정을 확인하세요.";
    public const string MsgMaxDuration = "세션 최대 시간에 도달하여 새 Soniox 연결로 전환 중입니다.";
    public const string MsgTransient = "Soniox 연결이 끊어져 재연결 중입니다.";
    public const string MsgUnknown = "Soniox 연결 오류가 발생하여 재연결을 시도 중입니다.";

    public static SonioxErrorDecision Classify(int? errorCode, string? errorType)
    {
        string normalized = errorType?.Trim().ToLowerInvariant() ?? string.Empty;

        if (errorCode is 401 or 403
            || normalized is "authentication_error" or "invalid_api_key" or "unauthorized"
                or "forbidden" or "permission_denied" or "temporary_api_key_expired")
        {
            return new SonioxErrorDecision(SonioxErrorKind.AuthFailure, false, MsgAuthFailure);
        }

        if (errorCode == 402
            || normalized is "insufficient_credits" or "payment_required" or "quota_exceeded")
        {
            return new SonioxErrorDecision(SonioxErrorKind.InvalidRequest, false, MsgInsufficientCredits);
        }

        if (normalized == "connection_replaced")
        {
            return new SonioxErrorDecision(SonioxErrorKind.InvalidRequest, false, MsgConnectionReplaced);
        }

        if (errorCode == 400 || normalized is "invalid_request" or "model_not_available" or "bad_request")
        {
            return new SonioxErrorDecision(SonioxErrorKind.InvalidRequest, false, MsgInvalidRequest);
        }

        if (errorCode == 413 || normalized == "max_duration_reached")
        {
            return new SonioxErrorDecision(SonioxErrorKind.MaxDurationReached, true, MsgMaxDuration);
        }

        if (errorCode is 408 or 429 or 500 or 502 or 503 or 504
            || normalized is "service_unavailable" or "internal_error" or "rate_limit_exceeded" or "request_timeout")
        {
            return new SonioxErrorDecision(SonioxErrorKind.Transient, true, MsgTransient);
        }

        return new SonioxErrorDecision(SonioxErrorKind.Unknown, true, MsgUnknown);
    }

    public static SonioxErrorDecision ClassifyException(Exception ex)
    {
        if (ex is UnauthorizedAccessException)
        {
            return new SonioxErrorDecision(SonioxErrorKind.AuthFailure, false, MsgAuthFailure);
        }

        if (ex is HttpRequestException { StatusCode: { } statusCode })
        {
            return Classify((int)statusCode, null);
        }

        if (ex is WebSocketException or IOException or TimeoutException or HttpRequestException)
        {
            return new SonioxErrorDecision(SonioxErrorKind.Transient, true, MsgTransient);
        }

        return new SonioxErrorDecision(SonioxErrorKind.Unknown, true, MsgUnknown);
    }
}
