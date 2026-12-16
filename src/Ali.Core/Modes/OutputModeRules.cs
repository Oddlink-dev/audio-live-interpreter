namespace Ali.Core.Modes;

/// <summary>출력 모드. 자막만 / 스피커만 / 둘 다.</summary>
public enum OutputMode { SpeakerOnly, CaptionOnly, Both }

/// <summary>세션이 동시에 가질 수 있는 경로 집합.</summary>
[Flags]
public enum AudioPaths { None = 0, Capture = 1, Playback = 2, Engine = 4 }

/// <summary>경로 시작·중지 동작. 선언 순서 = 실행 순서.</summary>
public enum PathAction { StartCapture, StartPlayback, StopPlayback, StopEngine, StartEngine, StopCapture }

/// <summary>모드 전환 상태기. 순수 함수이며 장치나 스레드를 다루지 않는다.</summary>
public static class OutputModeRules
{
    /// <summary>실행 중이면 Capture는 항상 포함한다. 중지 상태면 None이다.</summary>
    public static AudioPaths Desired(bool sessionRunning, OutputMode mode)
    {
        if (!sessionRunning) return AudioPaths.None;

        var paths = AudioPaths.Capture;
        if (mode is OutputMode.SpeakerOnly or OutputMode.Both) paths |= AudioPaths.Playback;
        if (mode is OutputMode.CaptionOnly or OutputMode.Both) paths |= AudioPaths.Engine;
        return paths;
    }

    /// <summary>현재 집합에서 목표 집합으로 가는 동작 목록. 이미 활성인 경로는 시작하지 않는다.</summary>
    public static IReadOnlyList<PathAction> Plan(AudioPaths current, AudioPaths desired)
    {
        var starts = desired & ~current;
        var stops = current & ~desired;

        var actions = new List<PathAction>();
        if (starts.HasFlag(AudioPaths.Capture)) actions.Add(PathAction.StartCapture);
        if (starts.HasFlag(AudioPaths.Playback)) actions.Add(PathAction.StartPlayback);
        if (stops.HasFlag(AudioPaths.Playback)) actions.Add(PathAction.StopPlayback);
        if (stops.HasFlag(AudioPaths.Engine)) actions.Add(PathAction.StopEngine);
        if (starts.HasFlag(AudioPaths.Engine)) actions.Add(PathAction.StartEngine);
        if (stops.HasFlag(AudioPaths.Capture)) actions.Add(PathAction.StopCapture);
        return actions;
    }
}
