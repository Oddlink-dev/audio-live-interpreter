using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace Ali.App.Audio;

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

    /// <summary>
    /// 가상 케이블의 재생 쪽("... Cable Input ...")과 그 짝인 녹음 쪽("... Cable Output ...")을 함께 찾는다.
    /// 케이블 제품이 여러 개 깔려 있어도 서로 다른 케이블을 섞지 않도록 이름으로 짝을 맞춘다.
    /// 짝이 있는 것, 그중 기본 VB-CABLE("CABLE Input")을 앞에 둔다. 녹음 쪽을 못 찾으면 Capture는 null이다.
    /// </summary>
    public static IReadOnlyList<(AudioDeviceInfo Render, AudioDeviceInfo? Capture)> FindCables(
        IReadOnlyList<AudioDeviceInfo> render, IReadOnlyList<AudioDeviceInfo> capture)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        return render
            .Select(r => (Render: r, Name: StripIndex(r.Name)))
            .Where(r => r.Name.Contains("Cable", ignoreCase) && r.Name.Contains("Input", ignoreCase))
            .Select(r =>
            {
                var outputName = r.Name.Replace("Input", "Output", ignoreCase);
                return (r.Render, Capture: capture.FirstOrDefault(c => string.Equals(StripIndex(c.Name), outputName, ignoreCase)), r.Name);
            })
            .OrderBy(c => c.Capture is null ? 1 : 0)
            .ThenBy(c => c.Name.StartsWith("CABLE Input", ignoreCase) ? 0 : 1)
            .Select(c => (c.Render, c.Capture))
            .ToList();
    }

    /// <summary>Windows가 같은 이름 장치에 붙이는 "2 - " 같은 번호를 뗀다.</summary>
    private static string StripIndex(string name)
    {
        var dash = name.IndexOf('-');
        return dash > 0 && int.TryParse(name[..dash].Trim(), out _) ? name[(dash + 1)..].TrimStart() : name;
    }

    /// <summary>
    /// 기본 출력(Multimedia)이 대상 장치가 아니면 true. 사용자가 이미 직접 바꿔 둔 경우에는 묻지 않는다 —
    /// 그때는 되돌릴 "원래 스피커"를 알 수 없다.
    /// </summary>
    public bool NeedsSwitch(string targetId) => system.GetDefaultId(Role.Multimedia) != targetId;

    /// <summary>원래 기본 장치를 저장한 뒤 대상 장치로 바꾼다. 원래의 Multimedia 기본 장치 ID를 돌려준다(없었으면 null).</summary>
    /// <remarks>
    /// 아직 되돌리지 못한 장치가 상태 파일에 남아 있으면 그 기록을 원래 장치로 유지한다. 그리고 지금 기본 장치가
    /// 대상 장치 자신이면 원래 장치로 적지 않는다 — 어느 경우에도 가상 장치가 "원래 장치"로 기록되면 진짜 스피커를 잃는다.
    /// </remarks>
    public string? Switch(string targetId)
    {
        var pending = ReadState();
        var originals = Roles.ToDictionary(role => role.ToString(), role =>
        {
            if (pending.TryGetValue(role.ToString(), out var saved) && saved is not null) return saved;
            var current = system.GetDefaultId(role);
            return current == targetId ? null : current;
        });
        WriteState(originals);

        foreach (var role in Roles) system.SetDefault(targetId, role);
        return originals[Role.Multimedia.ToString()];
    }

    /// <summary>
    /// 상태 파일이 있으면 저장된 장치로 되돌린다. 파일이 있었으면 true.
    /// 되돌리지 못한 역할(장치가 꺼져 있음 등)은 파일에 남겨 다음 종료·시작 때 다시 시도하고, 모두 되돌렸을 때만 파일을 지운다.
    /// 한 역할이 실패해도 나머지 역할은 계속 되돌린다.
    /// </summary>
    public bool RestorePending()
    {
        if (!File.Exists(statePath)) return false;

        var failed = new Dictionary<string, string?>();
        foreach (var (role, id) in ReadState())
        {
            if (id is null || !Enum.TryParse<Role>(role, out var parsed)) continue;
            try
            {
                system.SetDefault(id, parsed);
            }
            catch (Exception)
            {
                failed[role] = id;   // 비공개 Windows API라 실패 종류를 가리지 않는다
            }
        }

        if (failed.Count == 0)
        {
            if (File.Exists(statePath)) File.Delete(statePath);
        }
        else WriteState(failed);
        return true;
    }

    private Dictionary<string, string?> ReadState()
    {
        if (!File.Exists(statePath)) return [];
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllText(statePath)) ?? [];
        }
        catch (JsonException)
        {
            BackupCorruptState();
            return [];
        }
    }

    private void BackupCorruptState()
    {
        try
        {
            if (File.Exists(statePath))
            {
                File.Move(statePath, $"{statePath}.corrupt", overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 손상 백업 실패가 복구 흐름을 막지 않게 한다.
        }
    }

    private void WriteState(Dictionary<string, string?> state)
    {
        var fullPath = Path.GetFullPath(statePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(state));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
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
