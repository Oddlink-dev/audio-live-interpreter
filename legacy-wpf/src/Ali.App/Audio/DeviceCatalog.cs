using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Ali.Core.Modes;

namespace Ali.App.Audio;

public sealed record AudioDeviceInfo(string Id, string Name);

/// <summary>설정 창이 장치 목록만 필요로 한다. 테스트가 실제 오디오 장치에 의존하지 않도록 둔 최소 이음매.</summary>
internal interface IAudioDeviceLister
{
    IReadOnlyList<AudioDeviceInfo> ListCapture();
    IReadOnlyList<AudioDeviceInfo> ListRender();
}

/// <summary>
/// 오디오 endpoint 열거·조회와 장치 상태 변경 알림.
/// 가정: UI 스레드에서 생성·사용한다. 알림은 생성 시점의 SynchronizationContext(UI)로 전달된다.
/// 가정 A6/R31: id가 null이면 "시스템 기본 장치(Multimedia 역할)"를 뜻한다. 시스템 설정은 읽기만 하고 바꾸지 않는다.
/// 시스템 기본 장치 변경(Multimedia 역할)은 DefaultDeviceChanged로 알린다(M2): 기본 장치를 쓰던 경로가 분리된 뒤 Windows가
/// 기본 장치를 바꾸면 세션이 새 기본 장치로 복구한다. 열려 있는 장치를 기본 장치 변경만으로 바꾸지는 않는다. 장치 추가(DeviceAdded)는 처리하지 않는다(R14).
/// </summary>
public sealed class DeviceCatalog : IDisposable, IAudioDeviceLister
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDeviceNotificationClient _notifications;

    public DeviceCatalog()
    {
        _notifications = _enumerator.CreateNotificationClient(useSynchronizationContext: true);
        _notifications.DeviceStateChanged += (_, e) =>
            DeviceChanged?.Invoke(this, new DeviceChange(e.DeviceId, e.NewState == DeviceState.Active));
        _notifications.DeviceRemoved += (_, e) =>
            DeviceChanged?.Invoke(this, new DeviceChange(e.DeviceId, false));
        _notifications.DefaultDeviceChanged += (_, e) =>
        {
            // 기본 장치가 없어지는 알림(DeviceId null)과 다른 역할(통신 등)은 복구 대상이 아니다.
            if (e.Role == Role.Multimedia && e.DeviceId is not null) DefaultDeviceChanged?.Invoke(this, EventArgs.Empty);
        };
    }

    /// <summary>UI 스레드에서 발생한다.</summary>
    public event EventHandler<DeviceChange>? DeviceChanged;

    /// <summary>UI 스레드에서 발생한다. 새 시스템 기본 장치(Multimedia)가 생겼을 때.</summary>
    public event EventHandler? DefaultDeviceChanged;

    public IReadOnlyList<AudioDeviceInfo> ListCapture() => List(DataFlow.Capture);

    public IReadOnlyList<AudioDeviceInfo> ListRender() => List(DataFlow.Render);

    /// <summary>호출자가 반환된 MMDevice를 Dispose한다. 없거나 Active가 아니거나 방향이 다르면 null.</summary>
    public MMDevice? TryGet(string? id, DataFlow flow)
    {
        try
        {
            if (id is null)
                return _enumerator.TryGetDefaultAudioEndpoint(flow, Role.Multimedia, out var defaultDevice) ? defaultDevice : null;

            var device = _enumerator.GetDevice(id);
            if (device.State != DeviceState.Active || device.DataFlow != flow)
            {
                device.Dispose();
                return null;
            }

            return device;
        }
        catch (COMException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _notifications.Dispose();
        _enumerator.Dispose();
    }

    private IReadOnlyList<AudioDeviceInfo> List(DataFlow flow)
    {
        var result = new List<AudioDeviceInfo>();
        try
        {
            using var collection = _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (var device in collection)
            {
                using (device)
                {
                    result.Add(new AudioDeviceInfo(device.ID, device.FriendlyName));
                }
            }
        }
        catch (COMException)
        {
            // 오디오 서비스 장애: 빈 목록으로 두고 호출자가 "장치 없음"으로 표시한다.
        }

        return result;
    }
}
