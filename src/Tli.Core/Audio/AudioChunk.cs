namespace Tli.Core.Audio;

/// <summary>캡처 콜백에서 복사한 오디오 조각. Data는 정확한 길이의 복사본이다.</summary>
public sealed record AudioChunk(long Sequence, TimeSpan CapturedAt, byte[] Data);
