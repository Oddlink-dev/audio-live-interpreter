using Tli.Core.Modes;

namespace Tli.Core.Tests;

public class OutputModeRulesTests
{
    private const AudioPaths AllPaths = AudioPaths.Capture | AudioPaths.Playback | AudioPaths.Engine;

    [Theory]
    [InlineData(false, OutputMode.Both, AudioPaths.None)]
    [InlineData(true, OutputMode.SpeakerOnly, AudioPaths.Capture | AudioPaths.Playback)]
    [InlineData(true, OutputMode.CaptionOnly, AudioPaths.Capture | AudioPaths.Engine)]
    [InlineData(true, OutputMode.Both, AllPaths)]
    public void Desired_Matrix(bool running, OutputMode mode, AudioPaths expected)
    {
        Assert.Equal(expected, OutputModeRules.Desired(running, mode));
    }

    [Fact]
    public void Plan_SameState_IsEmpty()
    {
        Assert.Empty(OutputModeRules.Plan(AllPaths, AllPaths));
    }

    [Fact]
    public void Plan_StartBoth_IsCaptureThenPlaybackThenEngine()
    {
        var actions = OutputModeRules.Plan(AudioPaths.None, AllPaths);

        Assert.Equal(
            new[] { PathAction.StartCapture, PathAction.StartPlayback, PathAction.StartEngine },
            actions);
    }

    [Fact]
    public void Plan_StopAll_IsPlaybackThenEngineThenCapture()
    {
        var actions = OutputModeRules.Plan(AllPaths, AudioPaths.None);

        Assert.Equal(
            new[] { PathAction.StopPlayback, PathAction.StopEngine, PathAction.StopCapture },
            actions);
    }

    [Theory]
    [InlineData(OutputMode.SpeakerOnly, OutputMode.CaptionOnly)]
    [InlineData(OutputMode.CaptionOnly, OutputMode.SpeakerOnly)]
    [InlineData(OutputMode.SpeakerOnly, OutputMode.Both)]
    [InlineData(OutputMode.Both, OutputMode.CaptionOnly)]
    [InlineData(OutputMode.CaptionOnly, OutputMode.Both)]
    [InlineData(OutputMode.Both, OutputMode.SpeakerOnly)]
    public void Plan_ModeSwitchWhileRunning_NeverTouchesCapture(OutputMode from, OutputMode to)
    {
        var actions = OutputModeRules.Plan(OutputModeRules.Desired(true, from), OutputModeRules.Desired(true, to));

        Assert.DoesNotContain(PathAction.StartCapture, actions);
        Assert.DoesNotContain(PathAction.StopCapture, actions);
    }

    [Fact]
    public void Plan_CaptionOnlyToSpeakerOnly_StartsPlaybackBeforeStoppingEngine()
    {
        var actions = OutputModeRules.Plan(
            OutputModeRules.Desired(true, OutputMode.CaptionOnly),
            OutputModeRules.Desired(true, OutputMode.SpeakerOnly));

        Assert.Equal(new[] { PathAction.StartPlayback, PathAction.StopEngine }, actions);
    }

    [Fact]
    public void Plan_CaptureMissingWhileRunning_StartsOnlyCapture()
    {
        var current = AudioPaths.Playback | AudioPaths.Engine;

        var actions = OutputModeRules.Plan(current, OutputModeRules.Desired(true, OutputMode.Both));

        Assert.Equal(new[] { PathAction.StartCapture }, actions);
    }

    [Fact]
    public void Plan_NeverStartsAlreadyActivePath()
    {
        for (int c = 0; c < 8; c++)
        for (int d = 0; d < 8; d++)
        {
            var current = (AudioPaths)c;
            var desired = (AudioPaths)d;

            var actions = OutputModeRules.Plan(current, desired);

            if (current.HasFlag(AudioPaths.Capture)) Assert.DoesNotContain(PathAction.StartCapture, actions);
            if (current.HasFlag(AudioPaths.Playback)) Assert.DoesNotContain(PathAction.StartPlayback, actions);
            if (current.HasFlag(AudioPaths.Engine)) Assert.DoesNotContain(PathAction.StartEngine, actions);
        }
    }

    [Fact]
    public void DeviceChange_ActiveCaptureRemoved_DropsCapture()
    {
        var action = DeviceChangeRules.Decide(
            new DeviceChange("cap-1", IsActive: false), running: true,
            AllPaths, AllPaths, activeCaptureId: "cap-1", activeRenderId: "ren-1");

        Assert.Equal(DeviceChangeAction.DropCapture, action);
    }

    [Fact]
    public void DeviceChange_ActiveRenderRemoved_DropsPlayback()
    {
        var action = DeviceChangeRules.Decide(
            new DeviceChange("ren-1", IsActive: false), running: true,
            AudioPaths.Capture | AudioPaths.Playback, AllPaths, activeCaptureId: "cap-1", activeRenderId: "ren-1");

        Assert.Equal(DeviceChangeAction.DropPlayback, action);
    }

    [Fact]
    public void DeviceChange_UnrelatedDeviceRemoved_None()
    {
        var action = DeviceChangeRules.Decide(
            new DeviceChange("other", IsActive: false), running: true,
            AllPaths, AllPaths, activeCaptureId: "cap-1", activeRenderId: "ren-1");

        Assert.Equal(DeviceChangeAction.None, action);
    }

    [Fact]
    public void DeviceChange_DeviceReturnsWhileMissingPath_Reconcile()
    {
        var action = DeviceChangeRules.Decide(
            new DeviceChange("ren-1", IsActive: true), running: true,
            AudioPaths.Capture, AllPaths, activeCaptureId: "cap-1", activeRenderId: null);

        Assert.Equal(DeviceChangeAction.Reconcile, action);
    }

    [Fact]
    public void DeviceChange_DeviceReturnsWhenStopped_None()
    {
        var action = DeviceChangeRules.Decide(
            new DeviceChange("ren-1", IsActive: true), running: false,
            AudioPaths.None, AudioPaths.None, activeCaptureId: null, activeRenderId: null);

        Assert.Equal(DeviceChangeAction.None, action);
    }
}
