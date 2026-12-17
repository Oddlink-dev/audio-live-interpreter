using System.IO;
using System.Runtime.InteropServices;
using Ali.App.Audio;
using Ali.Core.Settings;
using NAudio.CoreAudioApi;

namespace Ali.App.Tests;

/// <summary>기본 출력 전환·복원 로직. 가짜 시스템을 써서 실제 Windows 설정은 바꾸지 않는다.</summary>
public class DefaultOutputSwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ali-output-switch-" + Guid.NewGuid());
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

        public string? MissingDeviceId { get; set; }

        public Exception Failure { get; init; } = new COMException("장치 없음");

        public string? GetDefaultId(Role role) => Defaults[role];

        public void SetDefault(string deviceId, Role role)
        {
            if (deviceId == MissingDeviceId) throw Failure;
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
    public void RestorePending_DeviceAwayAtClose_KeepsItInState_AndRestoresWhenItReturns()
    {
        var system = new FakeSystem { MissingDeviceId = "speaker" };   // 종료 시점에 스피커(예: 블루투스)가 꺼져 있다
        var sut = new DefaultOutputSwitch(system, StatePath);
        sut.Switch("cable");

        Assert.True(sut.RestorePending());
        Assert.Equal("cable", system.Defaults[Role.Multimedia]);
        Assert.Equal("headset", system.Defaults[Role.Communications]);   // 되돌릴 수 있는 역할은 되돌린다
        Assert.True(File.Exists(StatePath));                             // 원래 스피커 기록을 잃지 않는다

        system.MissingDeviceId = null;   // 다음 실행: 스피커가 다시 켜졌다
        Assert.True(new DefaultOutputSwitch(system, StatePath).RestorePending());
        Assert.Equal("speaker", system.Defaults[Role.Console]);
        Assert.Equal("speaker", system.Defaults[Role.Multimedia]);
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public void Switch_AfterIncompleteRestore_KeepsSavedOriginal_AndNeverRecordsTheCable()
    {
        var system = new FakeSystem { MissingDeviceId = "headset" };   // 지난 실행이 헤드셋을 되돌리지 못했다
        new DefaultOutputSwitch(system, StatePath).Switch("cable");
        var sut = new DefaultOutputSwitch(system, StatePath);
        sut.RestorePending();
        Assert.Equal("cable", system.Defaults[Role.Communications]);

        Assert.True(sut.NeedsSwitch("cable"));
        Assert.Equal("speaker", sut.Switch("cable"));                  // 다시 [예]
        Assert.DoesNotContain("\"cable\"", File.ReadAllText(StatePath));

        system.MissingDeviceId = null;   // 헤드셋이 돌아온 뒤 종료
        sut.RestorePending();
        Assert.Equal("speaker", system.Defaults[Role.Multimedia]);
        Assert.Equal("headset", system.Defaults[Role.Communications]);
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public void Switch_WhenARoleAlreadyPointsAtTheCable_DoesNotRecordTheCableAsOriginal()
    {
        var system = new FakeSystem();
        system.Defaults[Role.Communications] = "cable";
        var sut = new DefaultOutputSwitch(system, StatePath);

        sut.Switch("cable");
        Assert.DoesNotContain("\"cable\"", File.ReadAllText(StatePath));

        sut.RestorePending();
        Assert.Equal("speaker", system.Defaults[Role.Multimedia]);
        Assert.Equal("cable", system.Defaults[Role.Communications]);   // 앱이 바꾼 것이 아니므로 그대로 둔다
    }

    [Fact]
    public void RestorePending_UnexpectedFailureOnOneRole_StillRestoresTheOthers()
    {
        var system = new FakeSystem { MissingDeviceId = "speaker", Failure = new ArgumentException("E_INVALIDARG") };
        var sut = new DefaultOutputSwitch(system, StatePath);
        sut.Switch("cable");

        Assert.True(sut.RestorePending());                              // 예외를 밖으로 던지지 않는다
        Assert.Equal("headset", system.Defaults[Role.Communications]);
        Assert.True(File.Exists(StatePath));
    }

    [Fact]
    public void FindCables_PairsEachCableWithItsOwnCaptureSide_AndPrefersPlainVbCable()
    {
        AudioDeviceInfo[] render =
        [
            new("spk", "스피커(Senary Audio)"),
            new("hifi-in", "Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)"),
            new("16ch", "CABLE In 16ch(VB-Audio Virtual Cable)"),
            new("vb-in", "CABLE Input(VB-Audio Virtual Cable)"),
        ];
        AudioDeviceInfo[] capture =
        [
            new("mic", "마이크(Senary Audio)"),
            new("vb-out", "CABLE Output(VB-Audio Virtual Cable)"),
            new("hifi-out", "Hi-Fi Cable Output (VB-Audio Hi-Fi Cable)"),
        ];

        var cables = DefaultOutputSwitch.FindCables(render, capture);

        Assert.Equal([("vb-in", "vb-out"), ("hifi-in", "hifi-out")], cables.Select(c => (c.Render.Id, c.Capture!.Id)));
    }

    [Fact]
    public void FindCables_HandlesLetteredAndNumberedCables_AndMissingCaptureSide()
    {
        var lettered = DefaultOutputSwitch.FindCables(
            [new("a-in", "CABLE-A Input (VB-Audio Cable A)")], [new("a-out", "CABLE-A Output (VB-Audio Cable A)")]);
        Assert.Equal("a-out", Assert.Single(lettered).Capture?.Id);

        var numbered = DefaultOutputSwitch.FindCables(
            [new("in", "2 - CABLE Input (VB-Audio Virtual Cable)")], [new("out", "3 - CABLE Output (VB-Audio Virtual Cable)")]);
        Assert.Equal("out", Assert.Single(numbered).Capture?.Id);

        var renderOnly = DefaultOutputSwitch.FindCables([new("in", "CABLE Input(VB-Audio Virtual Cable)")], []);
        Assert.Null(Assert.Single(renderOnly).Capture);

        Assert.Empty(DefaultOutputSwitch.FindCables([new("spk", "스피커(Senary Audio)")], []));
    }

    [Fact]
    public void InstanceLock_SecondAcquireFails_UntilTheFirstIsReleased()
    {
        var name = @"Local\ali-test-" + Guid.NewGuid();

        using (var first = InstanceLock.TryAcquire(name))
        {
            Assert.NotNull(first);
            Assert.Null(InstanceLock.TryAcquire(name));   // 두 번째 실행은 잠금을 얻지 못한다
        }

        using var again = InstanceLock.TryAcquire(name);
        Assert.NotNull(again);
    }

    [Fact]
    public void Switch_AndPartialRestore_WriteStateAtomicallyWithoutTempFiles()
    {
        var system = new FakeSystem { MissingDeviceId = "speaker" };
        var sut = new DefaultOutputSwitch(system, StatePath);

        sut.Switch("cable");
        Assert.True(File.Exists(StatePath));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));

        Assert.True(sut.RestorePending());
        Assert.True(File.Exists(StatePath));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void RestorePending_WhenStateFileCorrupt_BacksUpToCorruptFileInsteadOfDeleting()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(StatePath, "{ \"Console\": ");
        var system = new FakeSystem();
        var sut = new DefaultOutputSwitch(system, StatePath);

        Assert.True(sut.RestorePending());
        Assert.False(File.Exists(StatePath));
        Assert.True(File.Exists(StatePath + ".corrupt"));
        Assert.Equal("{ \"Console\": ", File.ReadAllText(StatePath + ".corrupt"));
        Assert.Equal("speaker", system.Defaults[Role.Multimedia]);
    }

    [Fact]
    public void InstanceLock_DualMutex_BlocksWhenEitherPrimaryOrLegacyHeld_AndReleasesOnPartialFailure()
    {
        Assert.Equal(@"Local\AutoLanguageInterpreter.SingleInstance", App.PrimaryMutexName);
        Assert.Equal(@"Local\AudioLiveInterpreter.SingleInstance", App.LegacyMutexName);

        var suffix = Guid.NewGuid().ToString("N");
        var primary = $@"Local\ali-primary-test-{suffix}";
        var legacy = $@"Local\ali-legacy-test-{suffix}";

        using (var heldLegacy = InstanceLock.TryAcquire(legacy))
        {
            Assert.NotNull(heldLegacy);
            Assert.Null(InstanceLock.TryAcquireAll(primary, legacy));
            using var primaryCheck = InstanceLock.TryAcquire(primary);
            Assert.NotNull(primaryCheck);   // 실패 시 먼저 잡은 primary 뮤텍스가 즉시 해제돼야 한다
        }

        using (var heldPrimary = InstanceLock.TryAcquire(primary))
        {
            Assert.NotNull(heldPrimary);
            Assert.Null(InstanceLock.TryAcquireAll(primary, legacy));
            using var legacyCheck = InstanceLock.TryAcquire(legacy);
            Assert.NotNull(legacyCheck);
        }

        using (var dual = InstanceLock.TryAcquireAll(primary, legacy))
        {
            Assert.NotNull(dual);
            Assert.Null(InstanceLock.TryAcquire(primary));
            Assert.Null(InstanceLock.TryAcquire(legacy));
        }

        using var reacquired = InstanceLock.TryAcquireAll(primary, legacy);
        Assert.NotNull(reacquired);
    }

    [Fact]
    public void TrySaveSettings_DefersEmptySaveAfterMigrationFailure_UntilExplicitUserChange()
    {
        var settingsPath = Path.Combine(_root, "settings.json");
        var store = new SettingsStore(settingsPath);
        var defer = true;

        Assert.False(MainWindow.TrySaveSettings(store, new AppSettings(), ref defer, explicitUserChange: false));
        Assert.True(defer);
        Assert.False(File.Exists(settingsPath));

        var userSettings = new AppSettings { EngineId = "soniox", CaptionFontSize = 24 };
        Assert.True(MainWindow.TrySaveSettings(store, userSettings, ref defer, explicitUserChange: true));
        Assert.False(defer);
        Assert.True(File.Exists(settingsPath));
        Assert.Equal(userSettings, store.Load());
    }
}
