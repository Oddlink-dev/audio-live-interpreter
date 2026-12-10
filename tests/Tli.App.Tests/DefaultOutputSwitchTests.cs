using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Tli.App.Audio;

namespace Tli.App.Tests;

/// <summary>기본 출력 전환·복원 로직. 가짜 시스템을 써서 실제 Windows 설정은 바꾸지 않는다.</summary>
public class DefaultOutputSwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tli-output-switch-" + Guid.NewGuid());
    private string StatePath => Path.Combine(_root, "audio-restore.json");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FakeSystem : IDefaultOutput
    {
        public Dictionary<Role, string?> Defaults { get; } = new()
        {
            [Role.Console] = "speaker",
            [Role.Multimedia] = "speaker",
            [Role.Communications] = "headset",
        };

        public string? MissingDeviceId { get; init; }

        public string? GetDefaultId(Role role) => Defaults[role];

        public void SetDefault(string deviceId, Role role)
        {
            if (deviceId == MissingDeviceId) throw new COMException("장치 없음");
            Defaults[role] = deviceId;
        }
    }

    [Fact]
    public void Switch_SetsAllRoles_AndRestorePutsEachRoleBack()
    {
        var system = new FakeSystem();
        var sut = new DefaultOutputSwitch(system, StatePath);

        Assert.True(sut.NeedsSwitch("cable"));
        var originalMultimedia = sut.Switch("cable");

        Assert.Equal("speaker", originalMultimedia);
        Assert.All(system.Defaults.Values, id => Assert.Equal("cable", id));
        Assert.False(sut.NeedsSwitch("cable"));
        Assert.True(File.Exists(StatePath));

        Assert.True(sut.RestorePending());
        Assert.Equal("speaker", system.Defaults[Role.Console]);
        Assert.Equal("speaker", system.Defaults[Role.Multimedia]);
        Assert.Equal("headset", system.Defaults[Role.Communications]);
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public void RestorePending_WithoutStateFile_DoesNothing()
    {
        var system = new FakeSystem();

        Assert.False(new DefaultOutputSwitch(system, StatePath).RestorePending());
        Assert.Equal("speaker", system.Defaults[Role.Multimedia]);
    }

    [Fact]
    public void RestorePending_AfterCrash_RestoresFromFileWithNewInstance()
    {
        var system = new FakeSystem();
        new DefaultOutputSwitch(system, StatePath).Switch("cable");   // 되돌리지 못하고 끝난 실행

        Assert.True(new DefaultOutputSwitch(system, StatePath).RestorePending());
        Assert.Equal("speaker", system.Defaults[Role.Multimedia]);
        Assert.Equal("headset", system.Defaults[Role.Communications]);
    }

    [Fact]
    public void RestorePending_SkipsMissingDevice_AndStillClearsState()
    {
        var system = new FakeSystem { MissingDeviceId = "headset" };
        var sut = new DefaultOutputSwitch(system, StatePath);
        sut.Switch("cable");

        Assert.True(sut.RestorePending());
        Assert.Equal("speaker", system.Defaults[Role.Multimedia]);
        Assert.Equal("cable", system.Defaults[Role.Communications]);   // 뽑힌 장치는 건너뛴다
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public void FindByName_MatchesPartOfNameIgnoringCase()
    {
        AudioDeviceInfo[] devices = [new("a", "스피커(Senary Audio)"), new("b", "CABLE Input(VB-Audio Virtual Cable)")];

        Assert.Equal("b", DefaultOutputSwitch.FindByName(devices, "cable input")?.Id);
        Assert.Null(DefaultOutputSwitch.FindByName(devices, "CABLE Output"));
    }
}
