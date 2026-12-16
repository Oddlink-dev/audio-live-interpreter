using Ali.App.Audio;
using Ali.Core.Engines;
using Ali.Engines.Cohere;
using Ali.Engines.Compare;
using Ali.Engines.Secrets;
using Ali.Engines.Soniox;
using Ali.Engines.Whisper;

namespace Ali.App.Tests;

public class AppLogicTests
{
    [Fact]
    public void Mapper_KnownProviderMessages_MapToFixedNotices()
    {
        Assert.Equal("Soniox API 키가 없습니다 — [설정]에서 입력하세요",
            EngineNoticeMapper.ForStatus(EngineStatus.Faulted, SonioxSpeechProvider.MsgMissingApiKey));
        Assert.Equal(EngineNoticeMapper.AuthFailed,
            EngineNoticeMapper.ForStatus(EngineStatus.Faulted, SonioxErrorClassifier.MsgAuthFailure));
        Assert.Equal(EngineNoticeMapper.ReconnectFailed,
            EngineNoticeMapper.ForStatus(EngineStatus.Faulted, SonioxSpeechProvider.MsgReconnectExhausted));
    }

    [Fact]
    public void Mapper_Reconnecting_UsesFixedNotice_RegardlessOfMessage() =>
        Assert.Equal(EngineNoticeMapper.Reconnecting,
            EngineNoticeMapper.ForStatus(EngineStatus.Reconnecting, "서버 본문: secret-token-123"));

    [Fact]
    public void Mapper_UnknownFaultMessage_IsNeverEchoed()
    {
        const string leaked = "401 {\"error\":\"bad key abc-SECRET\"}";

        var text = EngineNoticeMapper.ForStatus(EngineStatus.Faulted, leaked);

        Assert.Equal(AudioNotices.EngineFaulted, text);
        Assert.DoesNotContain("SECRET", text);
    }

    [Theory]
    [InlineData(EngineStatus.Stopped)]
    [InlineData(EngineStatus.Connecting)]
    [InlineData(EngineStatus.Running)]
    public void Mapper_NonProblemStatuses_HaveNoNotice(EngineStatus status) =>
        Assert.Null(EngineNoticeMapper.ForStatus(status, null));

    // M5: 비교 모드 부분 장애는 상태가 Running인 채 메시지로만 온다.
    [Fact]
    public void Mapper_RunningWithComparePartialFault_HasDedicatedNotice() =>
        Assert.Equal(EngineNoticeMapper.ComparePartialFault,
            EngineNoticeMapper.ForStatus(EngineStatus.Running, CompareSpeechProvider.MsgPartialFault));

    [Fact]
    public void Mapper_RunningWithWhisperFinalDropped_HasDedicatedNotice() =>
        Assert.Equal(EngineNoticeMapper.WhisperFinalDropped,
            EngineNoticeMapper.ForStatus(EngineStatus.Running, WhisperSpeechProvider.MsgFinalDropped));

    [Fact]
    public void Mapper_RunningWithUnknownMessage_IsNeverEchoed() =>
        Assert.Null(EngineNoticeMapper.ForStatus(EngineStatus.Running, "서버 본문: secret-token-123"));

    [Theory]
    [InlineData(SonioxSpeechProvider.MsgInitialConnectFailed, EngineNoticeMapper.InitialConnectFailed)]
    [InlineData(SonioxErrorClassifier.MsgInvalidRequest, EngineNoticeMapper.InvalidRequest)]
    [InlineData(SonioxErrorClassifier.MsgInsufficientCredits, EngineNoticeMapper.InsufficientCredits)]   // B6
    [InlineData(SonioxErrorClassifier.MsgConnectionReplaced, EngineNoticeMapper.ConnectionReplaced)]     // B6
    [InlineData(WhisperSpeechProvider.MsgMissingModel, EnginePreflight.MissingWhisperModel)]
    [InlineData(WhisperSpeechProvider.MsgInitFailed, EngineNoticeMapper.WhisperInitFailed)]
    [InlineData(WhisperSpeechProvider.MsgInferenceFailed, EngineNoticeMapper.WhisperInferenceFailed)]
    [InlineData(CompareSpeechProvider.MsgBothFaulted, EngineNoticeMapper.CompareBothFaulted)]
    public void Mapper_NewFaultMessages_MapToDedicatedFixedNotices(string providerMessage, string expected)
    {
        var text = EngineNoticeMapper.ForStatus(EngineStatus.Faulted, providerMessage);

        Assert.Equal(expected, text);
        Assert.NotEqual(providerMessage, text);   // 공급자 문구를 그대로 내보내지 않고 앱 고정 문구로 바꾼다
        Assert.NotEqual(AudioNotices.EngineFaulted, text);
    }

    [Theory]
    [InlineData(CohereRemoteSpeechProvider.MsgInvalidEndpoint, EngineNoticeMapper.CohereInvalidEndpoint)]
    [InlineData(CohereRemoteSpeechProvider.MsgMissingToken, EngineNoticeMapper.CohereMissingToken)]
    [InlineData(CohereRemoteSpeechProvider.MsgAuthFailure, EngineNoticeMapper.CohereAuthFailed)]
    [InlineData(CohereRemoteSpeechProvider.MsgRateLimited, EngineNoticeMapper.CohereRateLimited)]
    public void Mapper_CohereFaultMessages_MapToFixedNotices(string providerMessage, string expected)
    {
        var text = EngineNoticeMapper.ForStatus(EngineStatus.Faulted, providerMessage);

        Assert.Equal(expected, text);
        Assert.NotEqual(AudioNotices.EngineFaulted, text);
    }

    [Fact]
    public void Mapper_CohereInvalidEndpoint_GuidesPublicWssAndPrivateSchemes()
    {
        var text = EngineNoticeMapper.ForStatus(EngineStatus.Faulted, CohereRemoteSpeechProvider.MsgInvalidEndpoint);

        Assert.Equal(EngineNoticeMapper.CohereInvalidEndpoint, text);
        Assert.Contains("wss://", text);
        Assert.Contains("ws://", text);
    }

    [Theory]
    [InlineData("Authorization: Bearer ali_live_SECRET_TOKEN_123")]
    [InlineData("401 {\"error\":\"token=ali_live_SECRET_TOKEN_123\"}")]
    [InlineData("wss://ali.oddlink.kr/ws/transcribe?token=ali_live_SECRET_TOKEN_123")]
    [InlineData("System.UnauthorizedAccessException: ali_live_SECRET_TOKEN_123")]
    public void Mapper_UnknownCohereFaultWithSecret_FallsBackWithoutLeaking(string leaked)
    {
        var faulted = EngineNoticeMapper.ForStatus(EngineStatus.Faulted, leaked);
        var reconnecting = EngineNoticeMapper.ForStatus(EngineStatus.Reconnecting, leaked);
        var running = EngineNoticeMapper.ForStatus(EngineStatus.Running, leaked);

        Assert.Equal(AudioNotices.EngineFaulted, faulted);
        Assert.DoesNotContain("ali_live", faulted);
        Assert.DoesNotContain("SECRET", faulted);
        Assert.DoesNotContain("Bearer", faulted);
        Assert.Equal(EngineNoticeMapper.Reconnecting, reconnecting);
        Assert.DoesNotContain("ali_live", reconnecting);
        Assert.DoesNotContain("SECRET", reconnecting);
        Assert.Null(running);
    }

    [Fact]
    public void MainWindow_HasSecret_ChecksExistenceOnly_AndReturnsFalseOnException()
    {
        var present = new StubSecretStore { ExistsResult = true };
        var absent = new StubSecretStore { ExistsResult = false };
        var throwing = new StubSecretStore { ThrowOnExists = true };

        Assert.True(MainWindow.HasSecret(present, SecretKeys.RemoteServerToken));
        Assert.False(present.GetCalled);
        Assert.False(MainWindow.HasSecret(absent, SecretKeys.RemoteServerToken));
        Assert.False(MainWindow.HasSecret(throwing, SecretKeys.RemoteServerToken));
    }

    [Theory]
    [InlineData(EngineIds.Soniox, null, EngineTransmission.SonioxDisclosure)]
    [InlineData(EngineIds.Compare, "wss://ali.oddlink.kr/ws/transcribe", EngineTransmission.SonioxDisclosure)]
    [InlineData(EngineIds.Cohere, "wss://ali.oddlink.kr/ws/transcribe", MainWindow.CohereExternalDisclosure)]
    [InlineData(EngineIds.Cohere, "ws://100.92.119.24:8790/ws/transcribe", null)]
    [InlineData(EngineIds.Cohere, null, null)]
    [InlineData(EngineIds.Whisper, "wss://ali.oddlink.kr/ws/transcribe", null)]
    [InlineData(EngineIds.Fake, null, null)]
    public void MainWindow_ResolveAndRemoveExternalDisclosure_HandlesSonioxAndCohere(
        string engineId,
        string? remoteServerUrl,
        string? expected)
    {
        Assert.Equal(expected, MainWindow.ResolveExternalDisclosure(engineId, remoteServerUrl));
    }

    [Fact]
    public void MainWindow_RemoveExternalDisclosure_StripsDisclosureButPreservesOtherNotices()
    {
        var combined = AudioNotices.SavedDeviceMissing + " / " + MainWindow.CohereExternalDisclosure;

        Assert.Equal(AudioNotices.SavedDeviceMissing, MainWindow.RemoveExternalDisclosure(combined));
        Assert.Equal(string.Empty, MainWindow.RemoveExternalDisclosure(MainWindow.CohereExternalDisclosure));
        Assert.Equal(string.Empty, MainWindow.RemoveExternalDisclosure(EngineTransmission.SonioxDisclosure));
        Assert.Null(MainWindow.RemoveExternalDisclosure(AudioNotices.SavedDeviceMissing));
    }

    private sealed class StubSecretStore : ISecretStore
    {
        public bool ExistsResult { get; init; }
        public bool ThrowOnExists { get; init; }
        public bool GetCalled { get; private set; }

        public string? Get(string key)
        {
            GetCalled = true;
            throw new InvalidOperationException("Get should not be called: ali_live_SECRET");
        }

        public void Set(string key, string value) { }
        public bool Delete(string key) => false;

        public bool Exists(string key)
        {
            if (ThrowOnExists) throw new InvalidOperationException("CredRead failed: ali_live_SECRET");
            return ExistsResult;
        }
    }

    [Fact]
    public void MetricsText_ShowsStatusLatenciesDropsErrors_AndUnmeasuredWhenNull()
    {
        var m = new EngineMetricSnapshot("Whisper", EngineStatus.Running, 10, 3, 4, 2,
            FirstPartialLatency: null, LastFinalLatency: TimeSpan.FromSeconds(1.84), ErrorCount: 1, LastMessage: null);

        Assert.Equal("Whisper · 상태 실행 중 · 첫 부분 결과 지연 미측정 · 확정 지연 1.8초 · 누락 3 · 오류 1",
            CompareMetricsText.Engine(m));
    }

    [Fact]
    public void MetricsFooter_HasCpuMemoryAndTranslationUnsupported()
    {
        var empty = new EngineMetricSnapshot("A", EngineStatus.Stopped, 0, 0, 0, 0, null, null, 0, null);
        var snapshot = new CompareMetricsSnapshot(empty, empty, IsTranslationCompareSupported: false, WorkingSetBytes: 256L * 1024 * 1024);

        Assert.Equal("프로세스 CPU 12% · 메모리 256 MB · 번역 비교: 미지원 — Whisper 번역 엔진 미확정",
            CompareMetricsText.Footer(snapshot, 12.3));
        Assert.StartsWith("프로세스 CPU 측정 중", CompareMetricsText.Footer(snapshot, null));
    }
}
