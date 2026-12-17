namespace Ali.Core.Modes;

/// <summary>장치 활성 상태 변화. IsActive=false는 분리 또는 비활성.</summary>
public sealed record DeviceChange(string DeviceId, bool IsActive);

/// <summary>장치 변경에 대해 세션이 취할 조치.</summary>
public enum DeviceChangeAction { None, DropCapture, DropPlayback, Reconcile }

/// <summary>장치 분리·복구 판단. 순수 함수이며 실제 장치를 조작하지 않는다(R2).</summary>
public static class DeviceChangeRules
{
    public static DeviceChangeAction Decide(DeviceChange change, bool running, AudioPaths active, AudioPaths desired,
                                            string? activeCaptureId, string? activeRenderId)
    {
        if (!change.IsActive && change.DeviceId == activeCaptureId && active.HasFlag(AudioPaths.Capture))
            return DeviceChangeAction.DropCapture;

        if (!change.IsActive && change.DeviceId == activeRenderId && active.HasFlag(AudioPaths.Playback))
            return DeviceChangeAction.DropPlayback;

        if (change.IsActive && running && active != desired)
            return DeviceChangeAction.Reconcile;

        return DeviceChangeAction.None;
    }

    /// <summary>
    /// 시스템 기본 장치가 바뀐 뒤의 조치. 기본 장치(ID null)를 쓰던 경로가 분리로 빠져 있으면 새 기본 장치로 다시 연다.
    /// 가정: 이미 열려 있는 경로는 그대로 둔다(active == desired이면 None) — 열린 장치를 바꿔치지 않는다.
    /// </summary>
    public static DeviceChangeAction DecideAfterDefaultChanged(bool running, AudioPaths active, AudioPaths desired) =>
        running && active != desired ? DeviceChangeAction.Reconcile : DeviceChangeAction.None;

    /// <summary>같은 캡처 장애에 대한 재조정 최소 간격. 이보다 짧은 간격의 연속 장애는 다시 열어 보지 않는다(재시도 폭주 방지).</summary>
    public static readonly TimeSpan CaptureLossReconcileMinInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// B8: 캡처가 분리·장애로 닫힌 직후 현재 시스템 기본 장치로 1회 다시 열어 볼지.
    /// 기본 장치 변경 알림이 분리 알림보다 먼저 온 순서에서는 변경 알림 시점에 캡처가 아직 "열려 있어" 복구 대상이 아니었으므로,
    /// 분리 처리 시점에 한 번 더 확인해야 한다. 가정: 장치를 직접 지정한 경우(configuredCaptureId != null)는 그 장치가 돌아올 때까지 기다린다(기존 N3 동작).
    /// sinceLastAttempt가 null이면 이번이 첫 시도다.
    /// </summary>
    public static bool ShouldReconcileAfterCaptureLoss(bool running, string? configuredCaptureId, TimeSpan? sinceLastAttempt) =>
        running && configuredCaptureId is null
        && (sinceLastAttempt is null || sinceLastAttempt >= CaptureLossReconcileMinInterval);
}
