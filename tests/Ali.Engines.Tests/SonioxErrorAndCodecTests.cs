using System.Text.Json;
using Ali.Engines.Soniox;

namespace Ali.Engines.Tests;

public sealed class SonioxErrorAndCodecTests
{
    [Fact]
    public void BuildConfigJson_UsesSttRtV6_Pcm16_OneWayKo_AndOmitsApiKey()
    {
        var options = new SonioxOptions
        {
            Model = "stt-rt-v6",
            LanguageHints = ["en", "ko"],
            TargetLanguage = "ko",
            EnableEndpointDetection = true,
            MaxEndpointDelayMs = 1000
        };

        string json = SonioxProtocolCodec.BuildConfigJson(options);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("stt-rt-v6", root.GetProperty("model").GetString());
        Assert.Equal("pcm_s16le", root.GetProperty("audio_format").GetString());
        Assert.Equal(16000, root.GetProperty("sample_rate").GetInt32());
        Assert.Equal(1, root.GetProperty("num_channels").GetInt32());
        Assert.True(root.GetProperty("enable_endpoint_detection").GetBoolean());
        Assert.Equal(1000, root.GetProperty("max_endpoint_delay_ms").GetInt32());
        Assert.Equal("one_way", root.GetProperty("translation").GetProperty("type").GetString());
        Assert.Equal("ko", root.GetProperty("translation").GetProperty("target_language").GetString());
        Assert.False(root.TryGetProperty("api_key", out _));
    }

    [Fact]
    public void ParseServerMessage_TokensAndAudioProcMs()
    {
        const string json = """
        {
          "tokens": [
            { "text": "Hello", "is_final": true, "translation_status": "original", "language": "en", "start_ms": 100, "end_ms": 350 },
            { "text": "안녕", "is_final": false, "translation_status": "translation", "language": "ko", "source_language": "en" }
          ],
          "final_audio_proc_ms": 350,
          "total_audio_proc_ms": 480
        }
        """;

        var msg = SonioxProtocolCodec.ParseServerMessage(json);

        Assert.False(msg.Finished);
        Assert.Equal(350, msg.FinalAudioProcMs);
        Assert.Equal(480, msg.TotalAudioProcMs);
        Assert.Equal(2, msg.Tokens.Count);
        Assert.Equal("Hello", msg.Tokens[0].Text);
        Assert.Equal(100, msg.Tokens[0].StartMs);
        Assert.Equal(350, msg.Tokens[0].EndMs);
        Assert.Null(msg.Tokens[1].StartMs);
        Assert.Equal("en", msg.Tokens[1].SourceLanguage);
    }

    [Fact]
    public void ParseServerMessage_FinishedTrue()
    {
        var msg = SonioxProtocolCodec.ParseServerMessage("{\"tokens\":[],\"finished\":true}");
        Assert.True(msg.Finished);
        Assert.Empty(msg.Tokens);
    }

    [Fact]
    public void ParseServerMessage_ErrorFields()
    {
        const string json = """
        {
          "error_code": 401,
          "error_type": "authentication_error",
          "error_message": "Invalid API key raw detail",
          "request_id": "req-123"
        }
        """;

        var msg = SonioxProtocolCodec.ParseServerMessage(json);
        Assert.Equal(401, msg.ErrorCode);
        Assert.Equal("authentication_error", msg.ErrorType);
        Assert.Equal("req-123", msg.RequestId);
    }

    [Fact]
    public void Classify_AuthAndInvalidRequest_DoNotReconnect()
    {
        var auth = SonioxErrorClassifier.Classify(401, "authentication_error");
        Assert.Equal(SonioxErrorKind.AuthFailure, auth.Kind);
        Assert.False(auth.ShouldReconnect);
        Assert.Equal(SonioxErrorClassifier.MsgAuthFailure, auth.UserMessage);

        var bad = SonioxErrorClassifier.Classify(400, "model_not_available");
        Assert.Equal(SonioxErrorKind.InvalidRequest, bad.Kind);
        Assert.False(bad.ShouldReconnect);
        Assert.Equal(SonioxErrorClassifier.MsgInvalidRequest, bad.UserMessage);
    }

    [Fact]
    public void Classify_MaxDuration413AndTransient503_ReconnectAppropriate()
    {
        var maxDur = SonioxErrorClassifier.Classify(413, "max_duration_reached");
        Assert.Equal(SonioxErrorKind.MaxDurationReached, maxDur.Kind);
        Assert.True(maxDur.ShouldReconnect);

        var transient = SonioxErrorClassifier.Classify(503, "service_unavailable");
        Assert.Equal(SonioxErrorKind.Transient, transient.Kind);
        Assert.True(transient.ShouldReconnect);
    }

    [Theory]
    [InlineData(402, "insufficient_credits", SonioxErrorClassifier.MsgInsufficientCredits)]
    [InlineData(403, "forbidden", SonioxErrorClassifier.MsgAuthFailure)]
    [InlineData(403, "temporary_api_key_expired", SonioxErrorClassifier.MsgAuthFailure)]
    [InlineData(400, "connection_replaced", SonioxErrorClassifier.MsgConnectionReplaced)]
    public void Classify_PermanentErrors402_403_ConnectionReplaced_DoNotReconnect(int code, string errorType, string expectedMessage)
    {
        var decision = SonioxErrorClassifier.Classify(code, errorType);
        Assert.False(decision.ShouldReconnect);
        Assert.Equal(expectedMessage, decision.UserMessage);
    }

    [Fact]
    public void ClassifyException_HttpPermanentStatusCodes_DoNotReconnect()
    {
        var ex401 = new HttpRequestException("raw", null, System.Net.HttpStatusCode.Unauthorized);
        var ex402 = new HttpRequestException("raw", null, System.Net.HttpStatusCode.PaymentRequired);
        var ex403 = new HttpRequestException("raw", null, System.Net.HttpStatusCode.Forbidden);

        Assert.False(SonioxErrorClassifier.ClassifyException(ex401).ShouldReconnect);
        Assert.False(SonioxErrorClassifier.ClassifyException(ex402).ShouldReconnect);
        Assert.False(SonioxErrorClassifier.ClassifyException(ex403).ShouldReconnect);
    }
}
