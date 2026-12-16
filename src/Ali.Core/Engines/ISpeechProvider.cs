using Ali.Core.Audio;
using Ali.Core.Captions;

namespace Ali.Core.Engines;

/// <summary>엔진 상태(R8).</summary>
public enum EngineStatus { Stopped, Connecting, Running, Reconnecting, Faulted }

/// <summary>엔진 상태 변경 알림. Message는 공급자가 정한 고정 문구만 쓴다(R9).</summary>
public sealed class EngineStatusChangedEventArgs(EngineStatus status, string? message) : EventArgs
{
    public EngineStatus Status { get; } = status;
    public string? Message { get; } = message;
}

// 계약:
// - 오디오: EngineFormatConverter.TargetFormat(16kHz mono PCM16 LE). chunk.CapturedAt은 세션 시계이고, AudioStart/AudioEnd도 이 시계를 기준으로 채운다(R5).
// - SentenceId: 같은 앱 세션 안에서 공급자 인스턴스가 달라도 겹치지 않게 어댑터가 부여한다.
// - 번역: 번역기가 없으면 TranslationState.NotProvided. 원문 확정 뒤 번역이 늦게 오면 Pending → Final로 같은 ID를 갱신한다(R4, ADR 0001 #2).
// - EngineName: 모든 세그먼트에 Name을 채운다(R5·R7).
// - 상태: 일시 장애는 StatusChanged(Reconnecting)로 알린다. 예외와 Faulted는 영구 실패에만 쓴다(R8).
// - Message: 공급자가 정한 고정 문구만 쓴다. 예외 원문·서버 본문·인식 원문은 넣지 않는다(R9).
// - 취소: StartAsync/SendAudioAsync/StopAsync는 ct가 취소되면 즉시 반환(OperationCanceledException)한다(R11).
// - 이벤트는 임의 스레드에서 발생할 수 있다. 공급자별 API 형식은 어댑터 내부에 둔다(PRD 06).
/// <summary>유일한 엔진 인터페이스(ADR 0001 #2). 공개 계약이므로 시그니처를 바꾸지 않는다.</summary>
public interface ISpeechProvider : IAsyncDisposable
{
    string Name { get; }
    EngineStatus Status { get; }
    event EventHandler<CaptionUpdate>? CaptionUpdated;
    event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;
    Task StartAsync(CancellationToken ct);
    ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
}
