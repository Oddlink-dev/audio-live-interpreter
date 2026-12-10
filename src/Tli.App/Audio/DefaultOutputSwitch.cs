using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace Tli.App.Audio;

/// <summary>Windows 기본 재생 장치 조회·변경 이음매(테스트가 실제 시스템 설정을 바꾸지 않도록).</summary>
internal interface IDefaultOutput
{
    string? GetDefaultId(Role role);
    void SetDefault(string deviceId, Role role);
}

/// <summary>
/// 사용자가 동의했을 때만 Windows 기본 재생 장치를 가상 오디오 장치로 바꾸고, 앱 종료 때 원래대로 되돌린다.
/// 바꾸기 전에 원래 장치를 상태 파일에 적어 둔다 — 앱이 비정상 종료돼도 다음 실행 때 RestorePending이 되돌린다.
/// 상태 파일: {"Console": 장치 ID 또는 null, "Multimedia": ..., "Communications": ...}
/// </summary>
internal sealed class DefaultOutputSwitch(IDefaultOutput system, string statePath)
{
    private static readonly Role[] Roles = [Role.Console, Role.Multimedia, Role.Communications];

    public static AudioDeviceInfo? FindByName(IReadOnlyList<AudioDeviceInfo> devices, string namePart) =>
        devices.FirstOrDefault(d => d.Name.Contains(namePart, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 기본 출력(Multimedia)이 대상 장치가 아니면 true. 사용자가 이미 직접 바꿔 둔 경우에는 묻지 않는다 —
    /// 그때는 되돌릴 "원래 스피커"를 알 수 없다.
    /// </summary>
    public bool NeedsSwitch(string targetId) => system.GetDefaultId(Role.Multimedia) != targetId;

    /// <summary>원래 기본 장치를 저장한 뒤 대상 장치로 바꾼다. 원래의 Multimedia 기본 장치 ID를 돌려준다(없었으면 null).</summary>
    public string? Switch(string targetId)
    {
        var originals = Roles.ToDictionary(role => role.ToString(), system.GetDefaultId);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(statePath))!);
        File.WriteAllText(statePath, JsonSerializer.Serialize(originals));

        foreach (var role in Roles) system.SetDefault(targetId, role);
        return originals[Role.Multimedia.ToString()];
    }

    /// <summary>상태 파일이 있으면 저장된 장치로 되돌리고 파일을 지운다. 되돌린 것이 있으면 true. 사라진 장치는 건너뛴다.</summary>
    public bool RestorePending()
    {
        if (!File.Exists(statePath)) return false;

        Dictionary<string, string?> originals;
        try
        {
            originals = JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllText(statePath)) ?? [];
        }
        catch (JsonException)
        {
            originals = [];
        }

        foreach (var role in Roles)
        {
            if (!originals.TryGetValue(role.ToString(), out var id) || id is null) continue;
            try
            {
                system.SetDefault(id, role);
            }
            catch (COMException)
            {
                // 원래 장치가 뽑혔으면 Windows가 고른 기본 장치를 그대로 둔다.
            }
        }

        File.Delete(statePath);
        return true;
    }
}

/// <summary>실제 Windows 구현. 기본 장치 변경은 공개 API가 없어 IPolicyConfig(비공개 COM 인터페이스)를 쓴다.</summary>
internal sealed class WindowsDefaultOutput : IDefaultOutput
{
    public string? GetDefaultId(Role role)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, role, out var device)) return null;
            using (device) return device.ID;
        }
        catch (COMException)
        {
            return null;
        }
    }

    public void SetDefault(string deviceId, Role role)
    {
        var config = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            Marshal.ThrowExceptionForHR(config.SetDefaultEndpoint(deviceId, (int)role));   // Role 값은 Windows ERole과 같다
        }
        finally
        {
            Marshal.ReleaseComObject(config);
        }
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient
    {
    }

    /// <summary>SetDefaultEndpoint만 쓴다. 앞의 10개는 vtable 자리를 맞추기 위한 것이며 호출하지 않는다.</summary>
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
    }
}
