using Ali.Core.Display;
using Ali.Core.Engines;
using Ali.Engines.Cohere;
using Ali.Engines.Compare;
using Ali.Engines.Soniox;
using Ali.Engines.Whisper;

namespace Ali.App.Audio;

/// <summary>
/// 공급자의 EngineStatus와 고정 메시지를 사용자용 고정 문구로 바꾼다(FR-023, AC-08).
/// 가정: 공급자 Message는 R9에 따라 고정 문구다. 그래도 화면에는 그대로 내보내지 않고, 아는 상수와 일치할 때만 전용 문구로 바꾼다.
/// 모르는 메시지는 상태만 보고 일반 문구(N7)로 대체한다 — 예외 원문·서버 본문이 섞일 경로를 만들지 않는다.
/// </summary>
public static class EngineNoticeMapper
{
    public const string Reconnecting = "엔진 연결이 끊겨 재연결 중입니다 — 잠시 기다려 주세요.";
    public const string Reconnected = "엔진 연결이 복구되었습니다.";
    public const string AuthFailed = "Soniox API 키 인증에 실패했습니다 — [설정]에서 키를 확인하세요.";
    public const string ReconnectFailed = "재연결에 실패했습니다 — 통역을 중지 후 다시 시작하세요.";
    public const string InitialConnectFailed = "Soniox 서버에 연결하지 못했습니다 — 네트워크 연결을 확인한 뒤 다시 시작하세요.";
    public const string InsufficientCredits = "Soniox 계정의 크레딧 또는 사용 한도가 부족합니다 — Soniox 계정 상태를 확인한 뒤 다시 시작하세요.";
    public const string ConnectionReplaced = "같은 Soniox 키를 쓰는 다른 연결 때문에 이 연결이 종료되었습니다 — 다른 곳의 사용을 멈춘 뒤 다시 시작하세요.";
    public const string InvalidRequest = "Soniox 요청 설정이 올바르지 않습니다 — [설정]에서 모델명과 언어 힌트를 확인하세요.";
    public const string WhisperInitFailed = "Whisper 모델을 불러오지 못했습니다 — [설정]에서 모델 파일을 확인하세요.";
    public const string WhisperInferenceFailed = "Whisper 음성 인식 처리 중 오류가 발생했습니다 — 통역을 중지 후 다시 시작하세요.";
    public const string CompareBothFaulted = "비교 모드: 두 엔진 모두 시작하지 못했습니다 — [설정]에서 키와 모델을 확인하세요.";
    public const string ComparePartialFault = "비교 모드: 한쪽 엔진에 오류가 발생했습니다 — 나머지 엔진은 계속 실행됩니다.";
    public const string WhisperFinalDropped = "Whisper 처리가 밀려 일부 발화를 건너뛰었습니다 — 더 작은 모델을 쓰거나 다른 프로그램의 부하를 줄이세요.";
    public const string CohereInvalidEndpoint = "Cohere 원격 서버 주소가 올바르지 않습니다 — [설정]에서 외부 도메인은 wss://, 사설(Tailscale/로컬)은 ws:// 또는 wss:// 주소를 확인하세요.";
    public const string CohereMissingToken = EnginePreflight.MissingRemoteToken;
    public const string CohereAuthFailed = "Cohere 원격 서버 토큰 인증에 실패했습니다 — [설정]에서 토큰을 확인하세요.";
    public const string CohereRateLimited = "Cohere 원격 서버 요청이 제한되었습니다 — 잠시 후 다시 시도하세요.";
    public const string CohereInitialConnectFailed = "Cohere 원격 서버에 연결하지 못했습니다 — 서버 주소와 네트워크를 확인한 뒤 다시 시작하세요.";
    public const string CohereServerError = "Cohere 원격 서버 처리 중 오류가 발생했습니다 — 서버 상태를 확인한 뒤 다시 시작하세요.";
    public const string CohereConnectionLost = "Cohere 원격 서버 연결이 끊어졌습니다 — 서버 상태를 확인한 뒤 통역을 중지 후 다시 시작하세요.";

    /// <summary>알릴 문구가 없는 상태(Stopped/Connecting, 그리고 특이 사항 없는 Running)는 null.</summary>
    public static string? ForStatus(EngineStatus status, string? providerMessage) => status switch
    {
        EngineStatus.Reconnecting => Reconnecting,
        // 비교 모드 부분 장애는 상태가 Running인 채 메시지로만 온다(CompareSpeechProvider.MsgPartialFault).
        EngineStatus.Running when providerMessage == CompareSpeechProvider.MsgPartialFault => ComparePartialFault,
        // Whisper가 확정 구간을 처리하지 못하고 건너뛴 경우도 Running인 채 메시지로만 온다.
        EngineStatus.Running when providerMessage == WhisperSpeechProvider.MsgFinalDropped => WhisperFinalDropped,
        EngineStatus.Faulted => providerMessage switch
        {
            SonioxSpeechProvider.MsgMissingApiKey => EnginePreflight.MissingSonioxKey,
            SonioxErrorClassifier.MsgAuthFailure => AuthFailed,
            SonioxSpeechProvider.MsgReconnectExhausted => ReconnectFailed,
            SonioxSpeechProvider.MsgInitialConnectFailed => InitialConnectFailed,
            SonioxErrorClassifier.MsgInsufficientCredits => InsufficientCredits,
            SonioxErrorClassifier.MsgConnectionReplaced => ConnectionReplaced,
            SonioxErrorClassifier.MsgInvalidRequest => InvalidRequest,
            WhisperSpeechProvider.MsgMissingModel => EnginePreflight.MissingWhisperModel,
            WhisperSpeechProvider.MsgInitFailed => WhisperInitFailed,
            WhisperSpeechProvider.MsgInferenceFailed => WhisperInferenceFailed,
            CompareSpeechProvider.MsgBothFaulted => CompareBothFaulted,
            CohereRemoteSpeechProvider.MsgInvalidEndpoint => CohereInvalidEndpoint,
            CohereRemoteSpeechProvider.MsgMissingToken => CohereMissingToken,
            CohereRemoteSpeechProvider.MsgAuthFailure => CohereAuthFailed,
            CohereRemoteSpeechProvider.MsgRateLimited => CohereRateLimited,
            CohereRemoteSpeechProvider.MsgInitialConnectFailed => CohereInitialConnectFailed,
            CohereRemoteSpeechProvider.MsgServerError => CohereServerError,
            CohereRemoteSpeechProvider.MsgSendFailed => CohereConnectionLost,
            CohereRemoteSpeechProvider.MsgConnectionLost => CohereConnectionLost,
            _ => AudioNotices.EngineFaulted,
        },
        _ => null,
    };
}

/// <summary>비교 모드 엔진별 지표 줄(FR-013). 값이 없으면 "미측정".</summary>
public static class CompareMetricsText
{
    public static string Engine(EngineMetricSnapshot m) =>
        $"{m.EngineName} · 상태 {StatusBarText.EngineState(m.Status)}"
        + $" · 첫 부분 결과 지연 {StatusBarText.Latency(m.FirstPartialLatency)}"
        + $" · 확정 지연 {StatusBarText.Latency(m.LastFinalLatency)}"
        + $" · 누락 {m.DroppedChunks} · 오류 {m.ErrorCount}";

    /// <summary>메모리는 Engines가 프로세스 작업 집합 하나만 제공하므로 엔진별로 나눌 수 없다.</summary>
    public static string Footer(CompareMetricsSnapshot snapshot, double? cpuPercent) =>
        "프로세스 CPU " + (cpuPercent is { } cpu ? cpu.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%" : "측정 중")
        + " · 메모리 " + StatusBarText.Memory(snapshot.WorkingSetBytes)
        + " · " + (snapshot.IsTranslationCompareSupported ? "번역 비교: 활성" : StatusBarText.CompareTranslationUnsupported);
}
