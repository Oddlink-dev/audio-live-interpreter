using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Ali.App.Audio;
using Ali.Core.Engines;
using Ali.Core.Minutes;
using Ali.Core.Modes;
using Ali.Core.Settings;
using Ali.Engines.Secrets;

namespace Ali.App.Tests;

/// <summary>
/// 설정 창을 표시하지 않고 만들어 키 처리·장치 목록·[확인] 수집을 점검한다.
/// 저장소와 장치 목록은 메모리 대역이라 Credential Manager·실제 오디오 장치에 의존하지 않는다.
/// </summary>
public class SettingsWindowTests
{
    private sealed class MemorySecretStore : ISecretStore
    {
        public Dictionary<string, string> Items { get; } = new();
        public bool ThrowOnSet { get; set; }
        public bool ThrowOnDelete { get; set; }
        public bool ThrowOnExists { get; set; }
        public bool GetCalled { get; private set; }

        public string? Get(string key)
        {
            GetCalled = true;
            return Items.GetValueOrDefault(key);
        }

        public void Set(string key, string value)
        {
            if (ThrowOnSet) throw new InvalidOperationException("저장 실패 key=" + value);   // 값이 예외 문구에 섞여도 화면에 나오면 안 된다
            Items[key] = value;
        }

        public bool Delete(string key)
        {
            if (ThrowOnDelete) throw new InvalidOperationException("삭제 실패 key=" + key + " SECRET");
            return Items.Remove(key);
        }

        public bool Exists(string key)
        {
            if (ThrowOnExists) throw new InvalidOperationException("조회 실패 key=" + key + " SECRET");
            return Items.ContainsKey(key);
        }
    }

    private sealed class FakeDevices(params AudioDeviceInfo[] capture) : IAudioDeviceLister
    {
        public IReadOnlyList<AudioDeviceInfo> ListCapture() => capture;
        public IReadOnlyList<AudioDeviceInfo> ListRender() => [new AudioDeviceInfo("{render-1}", "스피커 1")];
    }

    private static readonly AudioDeviceInfo Mic = new("{capture-1}", "마이크 1");

    private static SettingsWindow Create(MemorySecretStore? secrets = null, AppSettings? settings = null, AudioDeviceInfo[]? capture = null) =>
        new(new FakeDevices(capture ?? []), secrets ?? new MemorySecretStore(), settings ?? new AppSettings());

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException("STA 스레드 실패: " + failure);
    }

    private static void Click(SettingsWindow window, string name) =>
        ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static T Find<T>(SettingsWindow window, string name) where T : class => (T)window.FindName(name);

    [Fact]
    public void Save_StoresKey_ClearsBox_ShowsStoredWithoutKeyValue_ThenDeleteShowsNone()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            var window = Create(secrets);
            var box = Find<PasswordBox>(window, "ApiKeyBox");
            var status = Find<TextBlock>(window, "KeyStatusText");
            Assert.Equal("API 키: 없음", status.Text);

            box.Password = "sk-test-SECRET-123";
            Click(window, "SaveKeyButton");

            Assert.Equal("sk-test-SECRET-123", secrets.Items[SecretKeys.SonioxApiKey]);
            Assert.Equal(string.Empty, box.Password);
            Assert.Equal("API 키: 저장됨", status.Text);
            Assert.DoesNotContain("SECRET", status.Text);

            Click(window, "DeleteKeyButton");
            Assert.False(secrets.Exists(SecretKeys.SonioxApiKey));
            Assert.Equal("API 키: 없음", status.Text);
        });
    }

    [Fact]
    public void Save_StoreFailure_ShowsFixedMessage_NotExceptionText()
    {
        RunSta(() =>
        {
            var window = Create(new MemorySecretStore { ThrowOnSet = true });
            Find<PasswordBox>(window, "ApiKeyBox").Password = "sk-test-SECRET-123";

            Click(window, "SaveKeyButton");

            var error = Find<TextBlock>(window, "ErrorText").Text;
            Assert.NotEmpty(error);
            Assert.DoesNotContain("SECRET", error);
            Assert.Equal("API 키: 없음", Find<TextBlock>(window, "KeyStatusText").Text);
        });
    }

    // ---- L5: 저장된 장치가 분리돼 있어도 ID를 지우지 않는다 ----
    [Fact]
    public void Constructor_ShowsDisclosure_AndKeepsMissingSavedDeviceAsDisconnectedEntry()
    {
        RunSta(() =>
        {
            var settings = new AppSettings { CaptureDeviceId = "{no-such-capture}", RenderDeviceId = "{no-such-render}", SonioxModel = "stt-rt-v6", WhisperModelPath = @"C:\m\a.bin" };
            var window = Create(settings: settings, capture: [Mic]);

            Assert.Equal("Soniox 모드는 회의 음성을 외부 서비스로 전송합니다. 회사 보안 승인 후에만 사용하세요.",
                Find<TextBlock>(window, "DisclosureText").Text);
            Assert.Equal(AudioNotices.SavedDeviceMissing, Find<TextBlock>(window, "DeviceNoticeText").Text);   // N11
            var capture = Find<ComboBox>(window, "CaptureCombo");
            Assert.Equal("(시스템 기본)", ((DeviceChoice)capture.Items[0]!).Name);
            var selected = (DeviceChoice)capture.SelectedItem;
            Assert.Equal("{no-such-capture}", selected.Id);
            Assert.Equal(SettingsWindow.MissingDeviceName, selected.Name);
            Assert.Equal(@"C:\m\a.bin", Find<TextBox>(window, "WhisperPathBox").Text);
        });
    }

    [Fact]
    public void Ok_WithMissingSavedDevice_DoesNotOverwriteSavedIdWithNull()
    {
        RunSta(() =>
        {
            var settings = new AppSettings { CaptureDeviceId = "{no-such-capture}", RenderDeviceId = "{no-such-render}" };
            var window = Create(settings: settings, capture: [Mic]);
            Find<ComboBox>(window, "LanguageCombo").Text = "ja";   // 장치 외의 값만 바꾼다

            Assert.True(window.TryApplyInput());

            Assert.Equal("{no-such-capture}", window.SelectedCaptureDeviceId);
            Assert.Equal("{no-such-render}", window.SelectedRenderDeviceId);
            Assert.Equal("ja", window.SelectedSourceLanguageHint);
        });
    }

    [Fact]
    public void Ok_AfterUserPicksAnotherDevice_ReturnsThatDevice()
    {
        RunSta(() =>
        {
            var settings = new AppSettings { CaptureDeviceId = "{no-such-capture}" };
            var window = Create(settings: settings, capture: [Mic]);
            var capture = Find<ComboBox>(window, "CaptureCombo");
            capture.SelectedItem = capture.Items.Cast<DeviceChoice>().Single(c => c.Id == Mic.Id);

            Assert.True(window.TryApplyInput());

            Assert.Equal(Mic.Id, window.SelectedCaptureDeviceId);
        });
    }

    // ---- L9: [확인] 경로를 무효/유효로 나눠 단언한다 ----
    [Fact]
    public void Ok_InvalidLanguage_ShowsErrorAndDoesNotApply()
    {
        RunSta(() =>
        {
            var window = Create();
            Find<ComboBox>(window, "LanguageCombo").Text = "english!";

            Assert.False(window.TryApplyInput());
            Click(window, "OkButton");   // 클릭 경로도 같은 검증을 탄다. 무효 입력이면 DialogResult를 건드리지 않으므로 예외가 없다.

            Assert.Equal(SettingsInput.InvalidLanguageHint, Find<TextBlock>(window, "ErrorText").Text);
            Assert.Equal(string.Empty, window.SelectedSourceLanguageHint);
        });
    }

    [Fact]
    public void Ok_ValidInput_ReturnsNormalizedValues()
    {
        RunSta(() =>
        {
            var window = Create(capture: [Mic]);
            Find<ComboBox>(window, "LanguageCombo").Text = " EN ";
            Find<TextBox>(window, "SonioxModelBox").Text = "";
            Find<TextBox>(window, "WhisperPathBox").Text = "  \"C:\\models\\ggml.bin\"  ";

            Assert.True(window.TryApplyInput());

            Assert.Equal("en", window.SelectedSourceLanguageHint);
            Assert.Equal(SettingsInput.DefaultSonioxModel, window.SelectedSonioxModel);
            Assert.Equal(@"C:\models\ggml.bin", window.SelectedWhisperModelPath);
            Assert.Null(window.SelectedCaptureDeviceId);   // 사용자가 고르지 않았으면 "(시스템 기본)"
            Assert.Equal(string.Empty, Find<TextBlock>(window, "ErrorText").Text);
        });
    }

    // ---- M4: 저장하지 않은 키는 [확인]에서 저장한다 ----
    [Fact]
    public void Ok_WithUnsavedKey_SavesItAndClearsInput()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            var window = Create(secrets);
            var box = Find<PasswordBox>(window, "ApiKeyBox");
            box.Password = "  sk-test-SECRET-123  ";

            Assert.True(window.TryApplyInput());

            Assert.Equal("sk-test-SECRET-123", secrets.Items[SecretKeys.SonioxApiKey]);
            Assert.Equal(string.Empty, box.Password);
            Assert.Equal("API 키: 저장됨", Find<TextBlock>(window, "KeyStatusText").Text);
        });
    }

    [Fact]
    public void Ok_WithEmptyKeyBox_LeavesStoredKeyUntouched()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            secrets.Items[SecretKeys.SonioxApiKey] = "stored-key";
            var window = Create(secrets);

            Assert.True(window.TryApplyInput());

            Assert.Equal("stored-key", secrets.Items[SecretKeys.SonioxApiKey]);
        });
    }

    [Fact]
    public void Ok_KeySaveFailure_DoesNotClose_ShowsFixedMessage_AndKeepsInput()
    {
        RunSta(() =>
        {
            var window = Create(new MemorySecretStore { ThrowOnSet = true });
            var box = Find<PasswordBox>(window, "ApiKeyBox");
            box.Password = "sk-test-SECRET-123";

            Assert.False(window.TryApplyInput());

            var error = Find<TextBlock>(window, "ErrorText").Text;
            Assert.NotEmpty(error);
            Assert.DoesNotContain("SECRET", error);
            Assert.Equal("sk-test-SECRET-123", box.Password);   // 사용자가 다시 시도할 수 있게 남긴다
        });
    }

    // ---- L7: [키 보기]는 입력 중인 값에만 ----
    [Fact]
    public void ShowKeyToggle_RevealsTypedValueOnly_AndSaveFromVisibleBoxWorks()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            secrets.Items[SecretKeys.SonioxApiKey] = "stored-SECRET-key";
            var window = Create(secrets);
            var password = Find<PasswordBox>(window, "ApiKeyBox");
            var visible = Find<TextBox>(window, "ApiKeyTextBox");
            var toggle = Find<ToggleButton>(window, "ShowKeyToggle");

            // 저장된 키는 켜도 보이지 않는다.
            toggle.IsChecked = true;
            Assert.Equal(string.Empty, visible.Text);
            Assert.Equal(Visibility.Visible, visible.Visibility);
            Assert.Equal(Visibility.Collapsed, password.Visibility);
            toggle.IsChecked = false;

            // 입력 중인 값은 보이고, 다시 가리면 PasswordBox로 돌아온다.
            password.Password = "typed-1";
            toggle.IsChecked = true;
            Assert.Equal("typed-1", visible.Text);
            visible.Text = "typed-2";
            toggle.IsChecked = false;
            Assert.Equal("typed-2", password.Password);
            Assert.Equal(string.Empty, visible.Text);

            // 보이는 상태에서 저장해도 같은 값이 저장되고 입력란은 모두 비워진다.
            toggle.IsChecked = true;
            visible.Text = "typed-3";
            Click(window, "SaveKeyButton");
            Assert.Equal("typed-3", secrets.Items[SecretKeys.SonioxApiKey]);
            Assert.Equal(string.Empty, visible.Text);
            Assert.Equal(string.Empty, password.Password);
            Assert.False(toggle.IsChecked == true);
        });
    }

    // ---- L8: 글자 크기 ----
    [Fact]
    public void FontSize_StartsFromSettings_AndOkReturnsChosenValue()
    {
        RunSta(() =>
        {
            var window = Create(settings: new AppSettings { CaptionFontSize = 24 });
            var slider = Find<Slider>(window, "FontSizeSlider");
            Assert.Equal(24, slider.Value);
            Assert.Equal("24", Find<TextBlock>(window, "FontSizeValueText").Text);

            slider.Value = 30;
            Assert.True(window.TryApplyInput());

            Assert.Equal(30, window.SelectedCaptionFontSize);
            Assert.Equal("30", Find<TextBlock>(window, "FontSizeValueText").Text);
        });
    }

    [Fact]
    public void FontSize_OutOfRangeSavedValue_IsClampedIntoSliderRange()
    {
        RunSta(() =>
        {
            var window = Create(settings: new AppSettings { CaptionFontSize = 99 });

            Assert.Equal(SettingsInput.MaxFontSize, Find<Slider>(window, "FontSizeSlider").Value);
        });
    }

    // ---- B5: 입력 중인 키를 보여 주는 TextBox는 실행 취소 기록을 남기지 않는다 ----
    [Fact]
    public void ApiKeyTextBox_HasUndoDisabled() =>
        RunSta(() => Assert.False(Find<TextBox>(Create(), "ApiKeyTextBox").IsUndoEnabled));

    // ---- A5: 콤보 상자 항목의 접근성 이름은 표시 이름이다 ----
    [Fact]
    public void DeviceCombo_Items_AreNamedByDisplayName()
    {
        RunSta(() =>
        {
            var window = Create(capture: [Mic]);
            var names = Find<ComboBox>(window, "CaptureCombo").Items.Cast<object>().Select(o => o.ToString()!).ToArray();

            Assert.Equal(["(시스템 기본)", "마이크 1"], names);
        });
    }

    // ---- A4: 작은 화면에서도 설정 창이 잘리지 않는다 ----
    [Fact]
    public void Layout_BodyScrolls_AndWindowNeverExceedsWorkArea()
    {
        RunSta(() =>
        {
            var window = Create();

            Assert.True(window.MaxHeight <= SystemParameters.WorkArea.Height);
            var viewer = Assert.IsType<ScrollViewer>(((Grid)window.Content).Children[0]);
            Assert.Equal(ScrollBarVisibility.Auto, viewer.VerticalScrollBarVisibility);
            Assert.Equal(ScrollBarVisibility.Disabled, viewer.HorizontalScrollBarVisibility);
            Assert.Same(Find<Button>(window, "OkButton").Parent, ((Grid)window.Content).Children[1]);   // [확인]은 스크롤 밖에 고정
        });
    }

    // 힌트 문구는 한 줄에 다 안 들어가도 잘리지 않고 줄바꿈된다.
    [Fact]
    public void FontSizeHint_Wraps()
    {
        RunSta(() =>
        {
            var window = Create();
            var panel = (Panel)Find<Slider>(window, "FontSizeSlider").Parent;
            var hint = ((Panel)panel.Parent).Children.OfType<TextBlock>().Single();

            Assert.Equal(TextWrapping.Wrap, hint.TextWrapping);
        });
    }

    // ---- Phase 3A: 회의록 저장 폴더 ----
    [Fact]
    public void MinutesFolder_ShowsSavedPathAndDefaultHint_AndResetClearsToDefault()
    {
        RunSta(() =>
        {
            var window = Create(settings: new AppSettings { MinutesFolderPath = @"C:\Minutes\ALI" });
            var folderBox = Find<TextBox>(window, "MinutesFolderBox");
            var hint = Find<TextBlock>(window, "MinutesFolderHintText");

            Assert.Equal(@"C:\Minutes\ALI", folderBox.Text);
            Assert.Contains(MinutesPathResolver.DefaultDirectory, hint.Text);
            Assert.Equal(TextWrapping.Wrap, hint.TextWrapping);

            Click(window, "ResetMinutesFolderButton");

            Assert.Equal(string.Empty, folderBox.Text);
            Assert.True(window.TryApplyInput());
            Assert.Null(window.SelectedMinutesFolderPath);
        });
    }

    [Theory]
    [InlineData("  \"C:\\Minutes\\ALI\\\"  ", @"C:\Minutes\ALI")]
    [InlineData("  C:\\Minutes\\ALI  ", @"C:\Minutes\ALI")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData("   ", null)]
    public void Ok_ValidMinutesFolder_NormalizesAndApplies(string input, string? expected)
    {
        RunSta(() =>
        {
            var window = Create();
            Find<TextBox>(window, "MinutesFolderBox").Text = input;

            Assert.True(window.TryApplyInput());
            Assert.Equal(expected, window.SelectedMinutesFolderPath);
            Assert.Equal(string.Empty, Find<TextBlock>(window, "ErrorText").Text);
        });
    }

    [Theory]
    [InlineData("C:minutes")]
    [InlineData(@"\minutes")]
    [InlineData(@"relative\dir")]
    [InlineData(@"C:\CON\minutes")]
    [InlineData(@"C:\con.txt\minutes")]
    [InlineData(@"C:\lpt1")]
    [InlineData(@"C:\a*b")]
    [InlineData(@"C:\minutes.")]
    [InlineData(@"C:\minutes \sub")]
    [InlineData("\"C:\\minutes \"")]
    [InlineData(@"\\.\CON")]
    public void Ok_InvalidMinutesFolder_ShowsErrorAndBlocksApply(string invalidPath)
    {
        RunSta(() =>
        {
            var window = Create();
            Find<TextBox>(window, "MinutesFolderBox").Text = invalidPath;

            Assert.False(window.TryApplyInput());
            Click(window, "OkButton");

            Assert.Equal(SettingsInput.InvalidMinutesFolder, Find<TextBlock>(window, "ErrorText").Text);
            Assert.Null(window.SelectedMinutesFolderPath);
        });
    }

    [Fact]
    public void Ok_ExistingFileAsMinutesFolder_ShowsErrorAndBlocksApply()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            RunSta(() =>
            {
                var window = Create();
                Find<TextBox>(window, "MinutesFolderBox").Text = tempFile;

                Assert.False(window.TryApplyInput());
                Assert.Equal(SettingsInput.InvalidMinutesFolder, Find<TextBlock>(window, "ErrorText").Text);
                Assert.Null(window.SelectedMinutesFolderPath);
            });
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void BrowseMinutesFolderButton_ExistsAndEnabled_And_ApplySettingsSelection_UpdatesMinutesFolderPath()
    {
        RunSta(() =>
        {
            var initial = new AppSettings
            {
                EngineId = EngineIds.Soniox,
                OutputMode = OutputMode.Both,
                TargetLanguage = "ja",
                CaptionFontSize = 20,
                MinutesFolderPath = @"C:\Old\Minutes",
            };
            var window = Create(settings: initial);

            var browseButton = Find<Button>(window, "BrowseMinutesFolderButton");
            Assert.NotNull(browseButton);
            Assert.True(browseButton.IsEnabled);

            Find<TextBox>(window, "MinutesFolderBox").Text = "  \"D:\\Team\\Minutes\\\"  ";
            Find<Slider>(window, "FontSizeSlider").Value = 28;

            Assert.True(window.TryApplyInput());
            Assert.Equal(@"D:\Team\Minutes", window.SelectedMinutesFolderPath);

            var applied = MainWindow.ApplySettingsSelection(initial, window);
            Assert.Equal(@"D:\Team\Minutes", applied.MinutesFolderPath);
            Assert.Equal(28, applied.CaptionFontSize);
            Assert.Equal(EngineIds.Soniox, applied.EngineId);
            Assert.Equal(OutputMode.Both, applied.OutputMode);
            Assert.Equal("ja", applied.TargetLanguage);

            Click(window, "ResetMinutesFolderButton");
            Assert.True(window.TryApplyInput());
            var reset = MainWindow.ApplySettingsSelection(applied, window);
            Assert.Null(reset.MinutesFolderPath);
        });
    }

    [Fact]
    public void RemoteServerUrlBox_ShowsSavedUrl_NormalizesBlank_BlocksInvalid_AndAppliesSelection()
    {
        RunSta(() =>
        {
            var initial = new AppSettings
            {
                EngineId = EngineIds.Cohere,
                RemoteServerUrl = "wss://cohere.internal:9443/ws/transcribe",
            };
            var window = Create(settings: initial);
            var urlBox = Find<TextBox>(window, "RemoteServerUrlBox");

            Assert.Equal("wss://cohere.internal:9443/ws/transcribe", urlBox.Text);

            // 잘못된 URL이면 오류 문구를 표시하고 적용을 차단한다.
            urlBox.Text = "http://100.92.119.24:8790/ws/transcribe";
            Assert.False(window.TryApplyInput());
            Assert.Equal(SettingsInput.InvalidRemoteServerUrl, Find<TextBlock>(window, "ErrorText").Text);
            Assert.Equal(SettingsInput.DefaultRemoteServerUrl, window.SelectedRemoteServerUrl);

            // 공백은 기본 URL로 정규화한다.
            urlBox.Text = "   ";
            Assert.True(window.TryApplyInput());
            Assert.Equal(SettingsInput.DefaultRemoteServerUrl, window.SelectedRemoteServerUrl);
            Assert.Equal(string.Empty, Find<TextBlock>(window, "ErrorText").Text);

            // 유효한 사용자 지정 URL은 ApplySettingsSelection에 반영된다.
            urlBox.Text = "  wss://custom.tailnet:8791/ws/transcribe  ";
            Assert.True(window.TryApplyInput());
            var applied = MainWindow.ApplySettingsSelection(initial, window);
            Assert.Equal("wss://custom.tailnet:8791/ws/transcribe", applied.RemoteServerUrl);
            Assert.Equal(EngineIds.Cohere, applied.EngineId);
        });
    }

    // ---- Phase 1B-3b: 원격 서버 접속 토큰 및 보안 입력란 ----
    [Fact]
    public void RemoteServerUrlHint_GuidesBothPublicWssAndPrivateTailscaleUrls()
    {
        RunSta(() =>
        {
            var window = Create();
            var panel = (StackPanel)Find<TextBox>(window, "RemoteServerUrlBox").Parent;
            var hints = panel.Children.OfType<TextBlock>().Select(t => t.Text).ToArray();

            Assert.Contains(hints, text =>
                text.Contains("wss://ali.oddlink.kr/ws/transcribe", StringComparison.Ordinal)
                && text.Contains("ws://100.92.119.24:8790/ws/transcribe", StringComparison.Ordinal)
                && text.Contains("wss://", StringComparison.Ordinal));
            Assert.Contains("[토큰 보기]는 지금 입력 중인 값만 보여 줍니다. 저장된 토큰은 다시 표시하지 않습니다.", hints);
        });
    }

    [Fact]
    public void RemoteToken_InitialStatus_ChecksExistsOnly_AndHandlesStoreException()
    {
        RunSta(() =>
        {
            var absent = new MemorySecretStore();
            var absentWindow = Create(absent);
            Assert.Equal("접속 토큰: 없음", Find<TextBlock>(absentWindow, "RemoteTokenStatusText").Text);
            Assert.False(absent.GetCalled);

            var present = new MemorySecretStore();
            present.Items[SecretKeys.RemoteServerToken] = "ali_live_SECRET_existing";
            var presentWindow = Create(present);
            Assert.Equal("접속 토큰: 저장됨", Find<TextBlock>(presentWindow, "RemoteTokenStatusText").Text);
            Assert.False(present.GetCalled);

            var broken = new MemorySecretStore { ThrowOnExists = true };
            var brokenWindow = Create(broken);
            Assert.Equal("API 키: 확인 불가", Find<TextBlock>(brokenWindow, "KeyStatusText").Text);
            Assert.Equal("접속 토큰: 확인 불가", Find<TextBlock>(brokenWindow, "RemoteTokenStatusText").Text);
            Assert.False(broken.GetCalled);
        });
    }

    [Fact]
    public void RemoteToken_SaveAndDelete_StoresClearsBoxAndUpdatesStatusWithoutLeaking()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            var window = Create(secrets);
            var box = Find<PasswordBox>(window, "RemoteTokenBox");
            var status = Find<TextBlock>(window, "RemoteTokenStatusText");
            Assert.Equal("접속 토큰: 없음", status.Text);

            box.Password = "ali_live_SECRET_token_123";
            Click(window, "SaveRemoteTokenButton");

            Assert.Equal("ali_live_SECRET_token_123", secrets.Items[SecretKeys.RemoteServerToken]);
            Assert.Equal(string.Empty, box.Password);
            Assert.Equal(string.Empty, Find<TextBox>(window, "RemoteTokenTextBox").Text);
            Assert.Equal("접속 토큰: 저장됨", status.Text);
            Assert.DoesNotContain("SECRET", status.Text);
            Assert.False(secrets.GetCalled);

            Click(window, "DeleteRemoteTokenButton");

            Assert.False(secrets.Exists(SecretKeys.RemoteServerToken));
            Assert.Equal("접속 토큰: 없음", status.Text);
            Assert.False(secrets.GetCalled);
        });
    }

    [Fact]
    public void RemoteToken_SaveWhenEmpty_ShowsPromptWithoutStoring()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            var window = Create(secrets);

            Click(window, "SaveRemoteTokenButton");

            Assert.Equal("저장할 접속 토큰을 입력하세요.", Find<TextBlock>(window, "ErrorText").Text);
            Assert.False(secrets.Exists(SecretKeys.RemoteServerToken));
        });
    }

    [Fact]
    public void ShowRemoteTokenToggle_RevealsTypedValueOnly_AndSaveFromVisibleBoxWorks()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            secrets.Items[SecretKeys.RemoteServerToken] = "ali_live_stored_SECRET";
            var window = Create(secrets);
            var password = Find<PasswordBox>(window, "RemoteTokenBox");
            var visible = Find<TextBox>(window, "RemoteTokenTextBox");
            var toggle = Find<ToggleButton>(window, "ShowRemoteTokenToggle");

            // 저장된 토큰은 토글을 켜도 보이지 않으며 Get()을 부르지 않는다.
            toggle.IsChecked = true;
            Assert.Equal(string.Empty, visible.Text);
            Assert.Equal(Visibility.Visible, visible.Visibility);
            Assert.Equal(Visibility.Collapsed, password.Visibility);
            Assert.False(secrets.GetCalled);
            toggle.IsChecked = false;

            // 입력 중인 값만 토글로 확인·편집된다.
            password.Password = "ali_live_typed_1";
            toggle.IsChecked = true;
            Assert.Equal("ali_live_typed_1", visible.Text);
            visible.Text = "ali_live_typed_2";
            toggle.IsChecked = false;
            Assert.Equal("ali_live_typed_2", password.Password);
            Assert.Equal(string.Empty, visible.Text);

            // 보이는 상태에서 저장해도 저장되고 입력란은 모두 비워지며 숨김 상태로 돌아온다.
            toggle.IsChecked = true;
            visible.Text = "ali_live_typed_3";
            Click(window, "SaveRemoteTokenButton");
            Assert.Equal("ali_live_typed_3", secrets.Items[SecretKeys.RemoteServerToken]);
            Assert.Equal(string.Empty, visible.Text);
            Assert.Equal(string.Empty, password.Password);
            Assert.False(toggle.IsChecked == true);
            Assert.Equal(Visibility.Collapsed, visible.Visibility);
            Assert.Equal(Visibility.Visible, password.Visibility);
        });
    }

    [Fact]
    public void RemoteTokenTextBox_HasUndoDisabled() =>
        RunSta(() => Assert.False(Find<TextBox>(Create(), "RemoteTokenTextBox").IsUndoEnabled));

    [Theory]
    [InlineData("Bearer ali_live_abc")]
    [InlineData("bearer ali_live_abc")]
    [InlineData(" ali_live_abc")]
    [InlineData("ali_live_abc ")]
    [InlineData("ali live abc")]
    [InlineData("   ")]
    [InlineData("ali_live\nabc")]
    [InlineData("ali_live\r\nabc")]
    [InlineData("ali_토큰")]
    public void RemoteToken_InvalidFormat_RejectedOnSaveAndOk(string invalidToken)
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            secrets.Items[SecretKeys.RemoteServerToken] = "ali_live_existing";
            var window = Create(secrets);
            var toggle = Find<ToggleButton>(window, "ShowRemoteTokenToggle");
            var visible = Find<TextBox>(window, "RemoteTokenTextBox");
            toggle.IsChecked = true;
            visible.Text = invalidToken;

            Click(window, "SaveRemoteTokenButton");

            Assert.Equal(RemoteTokenFormat.InvalidTokenNotice, Find<TextBlock>(window, "ErrorText").Text);
            Assert.Equal("ali_live_existing", secrets.Items[SecretKeys.RemoteServerToken]);

            Find<TextBlock>(window, "ErrorText").Text = string.Empty;
            Assert.False(window.TryApplyInput());
            Assert.Equal(RemoteTokenFormat.InvalidTokenNotice, Find<TextBlock>(window, "ErrorText").Text);
            Assert.Equal("ali_live_existing", secrets.Items[SecretKeys.RemoteServerToken]);
        });
    }

    [Fact]
    public void RemoteToken_Exceeding512Chars_RejectedOnSaveAndOk()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            var window = Create(secrets);
            Find<PasswordBox>(window, "RemoteTokenBox").Password = new string('a', RemoteTokenFormat.MaxLength + 1);

            Click(window, "SaveRemoteTokenButton");
            Assert.Equal(RemoteTokenFormat.InvalidTokenNotice, Find<TextBlock>(window, "ErrorText").Text);
            Assert.False(secrets.Exists(SecretKeys.RemoteServerToken));

            Find<TextBlock>(window, "ErrorText").Text = string.Empty;
            Assert.False(window.TryApplyInput());
            Assert.Equal(RemoteTokenFormat.InvalidTokenNotice, Find<TextBlock>(window, "ErrorText").Text);
            Assert.False(secrets.Exists(SecretKeys.RemoteServerToken));
        });
    }

    [Fact]
    public void RemoteToken_StoreFailure_ShowsFixedMessage_NotExceptionText()
    {
        RunSta(() =>
        {
            var saveStore = new MemorySecretStore { ThrowOnSet = true };
            var saveWindow = Create(saveStore);
            var box = Find<PasswordBox>(saveWindow, "RemoteTokenBox");
            box.Password = "ali_live_SECRET_123";

            Click(saveWindow, "SaveRemoteTokenButton");

            var saveError = Find<TextBlock>(saveWindow, "ErrorText").Text;
            Assert.NotEmpty(saveError);
            Assert.DoesNotContain("SECRET", saveError);
            Assert.Equal("접속 토큰: 없음", Find<TextBlock>(saveWindow, "RemoteTokenStatusText").Text);
            Assert.Equal("ali_live_SECRET_123", box.Password);

            Assert.False(saveWindow.TryApplyInput());
            var okError = Find<TextBlock>(saveWindow, "ErrorText").Text;
            Assert.NotEmpty(okError);
            Assert.DoesNotContain("SECRET", okError);

            var deleteStore = new MemorySecretStore { ThrowOnDelete = true };
            deleteStore.Items[SecretKeys.RemoteServerToken] = "ali_live_SECRET_123";
            var deleteWindow = Create(deleteStore);
            Click(deleteWindow, "DeleteRemoteTokenButton");

            var deleteError = Find<TextBlock>(deleteWindow, "ErrorText").Text;
            Assert.NotEmpty(deleteError);
            Assert.DoesNotContain("SECRET", deleteError);
            Assert.Equal("접속 토큰: 저장됨", Find<TextBlock>(deleteWindow, "RemoteTokenStatusText").Text);
        });
    }

    [Fact]
    public void Ok_PublicWssUrl_SavesUnsavedToken_And_PublicWsUrl_IsRejected()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            var window = Create(secrets);
            var urlBox = Find<TextBox>(window, "RemoteServerUrlBox");
            var tokenBox = Find<PasswordBox>(window, "RemoteTokenBox");

            // 공용 호스트 ws://는 거부되고 미저장 토큰도 저장되지 않는다.
            urlBox.Text = "ws://ali.oddlink.kr/ws/transcribe";
            tokenBox.Password = "ali_live_public_123";
            Assert.False(window.TryApplyInput());
            Assert.Equal(SettingsInput.InvalidRemoteServerUrl, Find<TextBlock>(window, "ErrorText").Text);
            Assert.False(secrets.Exists(SecretKeys.RemoteServerToken));

            // 공용 호스트 wss://는 통과하며 미저장 토큰을 저장하고 입력란을 비운다.
            urlBox.Text = "wss://ali.oddlink.kr/ws/transcribe";
            Assert.True(window.TryApplyInput());
            Assert.Equal("wss://ali.oddlink.kr/ws/transcribe", window.SelectedRemoteServerUrl);
            Assert.Equal("ali_live_public_123", secrets.Items[SecretKeys.RemoteServerToken]);
            Assert.Equal(string.Empty, tokenBox.Password);
            Assert.Equal("접속 토큰: 저장됨", Find<TextBlock>(window, "RemoteTokenStatusText").Text);
            Assert.Equal(string.Empty, Find<TextBlock>(window, "ErrorText").Text);
        });
    }

    [Fact]
    public void Ok_WithEmptyRemoteTokenBox_LeavesStoredTokenUntouched()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            secrets.Items[SecretKeys.RemoteServerToken] = "ali_live_stored_token";
            var window = Create(secrets);

            Assert.True(window.TryApplyInput());

            Assert.Equal("ali_live_stored_token", secrets.Items[SecretKeys.RemoteServerToken]);
        });
    }

    [Fact]
    public void Ok_PreventsSplitBrain_WhenOneFieldInvalid_DoesNotSaveValidSecret()
    {
        RunSta(() =>
        {
            // 유효한 Soniox 키 + 잘못된 원격 토큰 -> Soniox 키가 먼저 덮어써지면 안 된다.
            var secrets = new MemorySecretStore();
            secrets.Items[SecretKeys.SonioxApiKey] = "sk-existing";
            var window = Create(secrets);
            Find<PasswordBox>(window, "ApiKeyBox").Password = "sk-new-valid";
            Find<PasswordBox>(window, "RemoteTokenBox").Password = "Bearer ali_live_invalid";

            Assert.False(window.TryApplyInput());
            Assert.Equal(RemoteTokenFormat.InvalidTokenNotice, Find<TextBlock>(window, "ErrorText").Text);
            Assert.Equal("sk-existing", secrets.Items[SecretKeys.SonioxApiKey]);
            Assert.False(secrets.Exists(SecretKeys.RemoteServerToken));

            // 유효한 Soniox 키 + 유효한 원격 토큰 + 잘못된 URL -> 두 시크릿 모두 저장되지 않는다.
            var freshSecrets = new MemorySecretStore();
            var urlFailWindow = Create(freshSecrets);
            Find<PasswordBox>(urlFailWindow, "ApiKeyBox").Password = "sk-new-valid";
            Find<PasswordBox>(urlFailWindow, "RemoteTokenBox").Password = "ali_live_valid";
            Find<TextBox>(urlFailWindow, "RemoteServerUrlBox").Text = "ws://ali.oddlink.kr/ws/transcribe";

            Assert.False(urlFailWindow.TryApplyInput());
            Assert.Equal(SettingsInput.InvalidRemoteServerUrl, Find<TextBlock>(urlFailWindow, "ErrorText").Text);
            Assert.False(freshSecrets.Exists(SecretKeys.SonioxApiKey));
            Assert.False(freshSecrets.Exists(SecretKeys.RemoteServerToken));
        });
    }

    [Fact]
    public void CancelAndWindowClose_ClearBothSecretInputsWithoutSaving()
    {
        RunSta(() =>
        {
            var secrets = new MemorySecretStore();
            var cancelWindow = Create(secrets);
            Find<PasswordBox>(cancelWindow, "ApiKeyBox").Password = "sk-unsaved";
            Find<ToggleButton>(cancelWindow, "ShowKeyToggle").IsChecked = true;
            Find<TextBox>(cancelWindow, "ApiKeyTextBox").Text = "sk-unsaved-visible";
            Find<PasswordBox>(cancelWindow, "RemoteTokenBox").Password = "ali_live_unsaved";
            Find<ToggleButton>(cancelWindow, "ShowRemoteTokenToggle").IsChecked = true;
            Find<TextBox>(cancelWindow, "RemoteTokenTextBox").Text = "ali_live_unsaved_visible";

            Click(cancelWindow, "CancelButton");

            Assert.Equal(string.Empty, Find<PasswordBox>(cancelWindow, "ApiKeyBox").Password);
            Assert.Equal(string.Empty, Find<TextBox>(cancelWindow, "ApiKeyTextBox").Text);
            Assert.False(Find<ToggleButton>(cancelWindow, "ShowKeyToggle").IsChecked == true);
            Assert.Equal(string.Empty, Find<PasswordBox>(cancelWindow, "RemoteTokenBox").Password);
            Assert.Equal(string.Empty, Find<TextBox>(cancelWindow, "RemoteTokenTextBox").Text);
            Assert.False(Find<ToggleButton>(cancelWindow, "ShowRemoteTokenToggle").IsChecked == true);
            Assert.Empty(secrets.Items);

            // 실제 Window Closing / Closed 수명주기에서도 두 입력란이 모두 비워진다.
            var closeWindow = Create(secrets);
            closeWindow.WindowStartupLocation = WindowStartupLocation.Manual;
            closeWindow.Left = -10000;
            closeWindow.Top = -10000;
            closeWindow.ShowActivated = false;

            Find<PasswordBox>(closeWindow, "ApiKeyBox").Password = "sk-close-secret";
            Find<ToggleButton>(closeWindow, "ShowRemoteTokenToggle").IsChecked = true;
            Find<TextBox>(closeWindow, "RemoteTokenTextBox").Text = "ali_live_close_secret";

            var closingSeen = false;
            closeWindow.Closing += (_, _) => closingSeen = true;
            closeWindow.Show();
            closeWindow.Close();

            Assert.True(closingSeen);
            Assert.Equal(string.Empty, Find<PasswordBox>(closeWindow, "ApiKeyBox").Password);
            Assert.Equal(string.Empty, Find<TextBox>(closeWindow, "ApiKeyTextBox").Text);
            Assert.False(Find<ToggleButton>(closeWindow, "ShowKeyToggle").IsChecked == true);
            Assert.Equal(string.Empty, Find<PasswordBox>(closeWindow, "RemoteTokenBox").Password);
            Assert.Equal(string.Empty, Find<TextBox>(closeWindow, "RemoteTokenTextBox").Text);
            Assert.False(Find<ToggleButton>(closeWindow, "ShowRemoteTokenToggle").IsChecked == true);
            Assert.Empty(secrets.Items);
        });
    }
}
