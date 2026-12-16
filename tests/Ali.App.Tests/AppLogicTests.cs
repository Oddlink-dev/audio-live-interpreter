using Ali.App.Audio;
using Ali.Core.Engines;
using Ali.Engines.Compare;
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
