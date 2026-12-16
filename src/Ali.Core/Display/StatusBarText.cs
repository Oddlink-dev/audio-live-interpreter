using System.Globalization;
using Ali.Core.Engines;

namespace Ali.Core.Display;

/// <summary>상태줄·지표에 쓰는 고정 표기(FR-021). 비용은 알 수 없으므로 표시하지 않는다.</summary>
public static class StatusBarText
{
    public const string CompareTranslationUnsupported = "번역 비교: 미지원 — Whisper 번역 엔진 미확정";

    public static string EngineState(EngineStatus status) => status switch
    {
        EngineStatus.Connecting => "연결 중",
        EngineStatus.Running => "실행 중",
        EngineStatus.Reconnecting => "재연결 중",
        EngineStatus.Faulted => "오류",
        _ => "중지",
    };

    /// <summary>값이 없으면 "미측정". 음수(도착 시각이 오디오 끝 시각보다 이르게 측정된 경우)는 0으로 표시한다 — "-0.0초"를 내지 않는다(A3).</summary>
    public static string Latency(TimeSpan? latency) =>
        latency is { } value ? Math.Max(0.0, value.TotalSeconds).ToString("0.0", CultureInfo.InvariantCulture) + "초" : "미측정";

    /// <summary>누락 수와 현재 큐 길이(PRD 07 장애 표). 큐가 없으면 길이 0.</summary>
    public static string Drops(long engineDropped, long playbackOverflows, int queueLength, int queueCapacity) =>
        $"누락: 엔진 {engineDropped} / 재생 {playbackOverflows} · 큐 {queueLength}/{queueCapacity}";

    public static string Memory(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("0", CultureInfo.InvariantCulture) + " MB";
}

/// <summary>
/// 프로세스 CPU 사용률(전체 논리 코어 대비 %). 첫 호출은 기준점만 잡고 null을 반환한다.
/// 가정: cpuTime은 프로세스 누적 CPU 시간, wallTime은 단조 증가 시계다. 둘 다 호출자가 주입한다(테스트 가능).
/// </summary>
public sealed class ProcessCpuMeter(Func<TimeSpan> cpuTime, Func<TimeSpan> wallTime, int processorCount)
{
    private TimeSpan? _lastCpu;
    private TimeSpan _lastWall;

    public double? Sample()
    {
        var cpu = cpuTime();
        var wall = wallTime();
        var previousCpu = _lastCpu;
        var previousWall = _lastWall;
        _lastCpu = cpu;
        _lastWall = wall;

        if (previousCpu is null) return null;

        var wallDelta = (wall - previousWall).TotalSeconds;
        if (wallDelta <= 0) return null;

        var percent = (cpu - previousCpu.Value).TotalSeconds / (wallDelta * Math.Max(1, processorCount)) * 100.0;
        return Math.Clamp(percent, 0, 100);
    }
}
