using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using Ali.App.Audio;
using Ali.Core.Engines;
using Ali.Core.Minutes;
using Ali.Core.Settings;
using Ali.Engines.Secrets;

namespace Ali.App;

public sealed record DeviceChoice(string? Id, string Name)
{
    /// <summary>접근성: 콤보 상자 항목의 이름(UI Automation)이 레코드 덤프가 아니라 표시 이름이 되게 한다(A5).</summary>
    public override string ToString() => Name;
}

/// <summary>
/// 설정 모달 창(FR-022). 가정:
/// - UI 스레드에서 사용한다.
/// - API 키는 [저장] 또는 [확인] 때 ISecretStore에만 쓰고 입력란을 비운다. 키는 AppSettings·화면·로그·예외 문구에 넣지 않는다(AC-08).
///   PasswordBox.Password·TextBox.Text는 managed string이라 메모리에서 즉시 지울 수 없다 — 저장 직후 Clear()만 한다.
/// - [키 보기]는 지금 입력 중인 값에만 적용한다. 저장된 키를 불러와 보여 주지 않는다(PRD 08).
/// - 키 저장소 오류는 원인 문자열을 표시하지 않고 고정 문구로 안내한다.
/// - 장치·키 외 값(모델·언어·경로·글자 크기)은 [확인]에서 Selected* 속성으로 돌려주고 저장은 호출자가 한다.
/// - 저장된 장치가 지금 연결돼 있지 않아도 [확인]이 그 ID를 지우지 않는다("(연결 안 됨) 저장된 장치" 항목으로 유지).
/// </summary>
public partial class SettingsWindow : Window
{
    private sealed record SecretSlotSpec(
        string SecretKey,
        string StoredStatus,
        string MissingStatus,
        string UnknownStatus,
        string EmptyInputError,
        bool TrimInput,
        Func<string, bool>? Validator = null,
        string? InvalidFormatError = null);

    private sealed class SecretFieldSlot
    {
        private readonly ISecretStore _secrets;
        private readonly SecretSlotSpec _spec;
        private readonly PasswordBox _passwordBox;
        private readonly TextBox _visibleBox;
        private readonly ToggleButton _showToggle;
        private readonly TextBlock _statusText;
        private readonly TextBlock _errorText;

        public SecretFieldSlot(
            ISecretStore secrets,
            SecretSlotSpec spec,
            PasswordBox passwordBox,
            TextBox visibleBox,
            ToggleButton showToggle,
            TextBlock statusText,
            TextBlock errorText)
        {
            _secrets = secrets;
            _spec = spec;
            _passwordBox = passwordBox;
            _visibleBox = visibleBox;
            _showToggle = showToggle;
            _statusText = statusText;
            _errorText = errorText;
        }

        private bool IsVisible => _showToggle.IsChecked == true;

        private string ReadRawInput() => IsVisible ? _visibleBox.Text : _passwordBox.Password;

        public void SyncVisibility()
        {
            if (IsVisible)
            {
                _visibleBox.Text = _passwordBox.Password;
            }
            else
            {
                _passwordBox.Password = _visibleBox.Text;
                _visibleBox.Clear();
            }

            _visibleBox.Visibility = IsVisible ? Visibility.Visible : Visibility.Collapsed;
            _passwordBox.Visibility = IsVisible ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>입력란을 모두 비우고 가린 상태로 되돌린다.</summary>
        public void Clear()
        {
            _visibleBox.Clear();
            _passwordBox.Clear();
            _showToggle.IsChecked = false;   // Unchecked 처리에서 빈 값이 복사된다
            _visibleBox.Visibility = Visibility.Collapsed;
            _passwordBox.Visibility = Visibility.Visible;
        }

        /// <summary>저장 전 형식 검증만 수행한다. 비어 있으면 value=null로 통과한다.</summary>
        public bool TryPreparePending(out string? value, out string? errorMessage)
        {
            var raw = ReadRawInput();
            var candidate = _spec.TrimInput ? raw.Trim() : raw;
            if (candidate.Length == 0)
            {
                value = null;
                errorMessage = null;
                return true;
            }

            if (_spec.Validator is not null && !_spec.Validator(candidate))
            {
                value = null;
                errorMessage = _spec.InvalidFormatError;
                return false;
            }

            value = candidate;
            errorMessage = null;
            return true;
        }

        /// <summary>저장 성공 시 true. 실패하면 고정 문구만 표시하고 입력은 남긴다.</summary>
        public bool Save(string value)
        {
            try
            {
                _secrets.Set(_spec.SecretKey, value);
                Clear();   // 화면에는 시크릿을 다시 채우지 않는다
                return true;
            }
            catch (Exception)
            {
                _errorText.Text = KeyStoreFailed;
                return false;
            }
            finally
            {
                RefreshStatus();
            }
        }

        public void HandleSaveClick()
        {
            _errorText.Text = string.Empty;
            if (!TryPreparePending(out var value, out var errorMessage))
            {
                _errorText.Text = errorMessage!;
                return;
            }

            if (value is null)
            {
                _errorText.Text = _spec.EmptyInputError;
                return;
            }

            Save(value);
        }

        public void HandleDeleteClick()
        {
            _errorText.Text = string.Empty;
            try
            {
                _secrets.Delete(_spec.SecretKey);
                Clear();
            }
            catch (Exception)
            {
                _errorText.Text = KeyStoreFailed;
            }

            RefreshStatus();
        }

        public void RefreshStatus()
        {
            try
            {
                _statusText.Text = _secrets.Exists(_spec.SecretKey) ? _spec.StoredStatus : _spec.MissingStatus;
            }
            catch (Exception)
            {
                _statusText.Text = _spec.UnknownStatus;
            }
        }
    }

    private const string SystemDefaultName = "(시스템 기본)";
    internal const string MissingDeviceName = "(연결 안 됨) 저장된 장치";
    private const string KeyStoreFailed = "키 저장소에 접근하지 못했습니다 — Windows 자격 증명 관리자를 확인하세요.";

    private static readonly SecretSlotSpec SonioxKeySpec = new(
        SecretKeys.SonioxApiKey,
        StoredStatus: "API 키: 저장됨",
        MissingStatus: "API 키: 없음",
        UnknownStatus: "API 키: 확인 불가",
        EmptyInputError: "저장할 API 키를 입력하세요.",
        TrimInput: true);

    private static readonly SecretSlotSpec RemoteTokenSpec = new(
        SecretKeys.RemoteServerToken,
        StoredStatus: "접속 토큰: 저장됨",
        MissingStatus: "접속 토큰: 없음",
        UnknownStatus: "접속 토큰: 확인 불가",
        EmptyInputError: "저장할 접속 토큰을 입력하세요.",
        TrimInput: false,
        Validator: RemoteTokenFormat.IsValid,
        InvalidFormatError: RemoteTokenFormat.InvalidTokenNotice);

    private readonly IAudioDeviceLister _devices;
    private readonly ISecretStore _secrets;
    private readonly SecretFieldSlot _sonioxKeySlot;
    private readonly SecretFieldSlot _remoteTokenSlot;

    public SettingsWindow(DeviceCatalog devices, ISecretStore secrets, AppSettings current)
        : this((IAudioDeviceLister)devices, secrets, current)
    {
    }

    internal SettingsWindow(IAudioDeviceLister devices, ISecretStore secrets, AppSettings current)
    {
        _devices = devices;
        _secrets = secrets;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;   // A4: 작은 화면에서는 창을 화면에 맞추고 본문을 스크롤한다([확인]/[취소]는 항상 보인다)

        _sonioxKeySlot = new SecretFieldSlot(
            _secrets,
            SonioxKeySpec,
            ApiKeyBox,
            ApiKeyTextBox,
            ShowKeyToggle,
            KeyStatusText,
            ErrorText);
        _remoteTokenSlot = new SecretFieldSlot(
            _secrets,
            RemoteTokenSpec,
            RemoteTokenBox,
            RemoteTokenTextBox,
            ShowRemoteTokenToggle,
            RemoteTokenStatusText,
            ErrorText);

        DisclosureText.Text = EngineTransmission.SonioxDisclosure;
        SonioxModelBox.Text = current.SonioxModel;
        WhisperPathBox.Text = current.WhisperModelPath ?? string.Empty;
        RemoteServerUrlBox.Text = current.RemoteServerUrl;
        LanguageCombo.Text = current.SourceLanguageHint;
        MinutesFolderBox.Text = current.MinutesFolderPath ?? string.Empty;
        MinutesFolderHintText.Text = $"기본 폴더: {MinutesPathResolver.DefaultDirectory}";

        FontSizeSlider.Minimum = SettingsInput.MinFontSize;
        FontSizeSlider.Maximum = SettingsInput.MaxFontSize;
        FontSizeSlider.Value = Math.Clamp(current.CaptionFontSize, SettingsInput.MinFontSize, SettingsInput.MaxFontSize);
        SelectedCaptionFontSize = FontSizeSlider.Value;
        UpdateFontSizeText();

        var captureMissing = FillDevices(CaptureCombo, _devices.ListCapture(), current.CaptureDeviceId);
        var renderMissing = FillDevices(RenderCombo, _devices.ListRender(), current.RenderDeviceId);
        DeviceNoticeText.Text = captureMissing || renderMissing ? AudioNotices.SavedDeviceMissing : string.Empty;   // N11

        _sonioxKeySlot.RefreshStatus();
        _remoteTokenSlot.RefreshStatus();
    }

    public string? SelectedCaptureDeviceId { get; private set; }   // null = "(시스템 기본)"
    public string? SelectedRenderDeviceId { get; private set; }
    public string? SelectedWhisperModelPath { get; private set; }
    public string SelectedSourceLanguageHint { get; private set; } = string.Empty;
    public string SelectedSonioxModel { get; private set; } = SettingsInput.DefaultSonioxModel;
    public string SelectedRemoteServerUrl { get; private set; } = SettingsInput.DefaultRemoteServerUrl;
    public double SelectedCaptionFontSize { get; private set; } = 18;
    public string? SelectedMinutesFolderPath { get; private set; }

    // ---- 장치 ----
    /// <summary>
    /// 저장된 ID가 목록에 없으면 "(연결 안 됨) 저장된 장치" 항목으로 그 ID를 유지하고 선택한 뒤 true를 반환한다(L5).
    /// 사용자가 다른 항목을 직접 고를 때만 저장된 ID가 바뀐다.
    /// </summary>
    private static bool FillDevices(System.Windows.Controls.ComboBox combo, IReadOnlyList<AudioDeviceInfo> devices, string? selectedId)
    {
        var choices = new List<DeviceChoice> { new(null, SystemDefaultName) };
        choices.AddRange(devices.Select(d => new DeviceChoice(d.Id, d.Name)));

        var selected = selectedId is null ? choices[0] : choices.FirstOrDefault(c => c.Id == selectedId);
        var missing = selectedId is not null && selected is null;
        if (missing)
        {
            selected = new DeviceChoice(selectedId, MissingDeviceName);
            choices.Add(selected);
        }

        combo.ItemsSource = choices;
        combo.SelectedItem = selected;
        return missing;
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        var captureId = (CaptureCombo.SelectedItem as DeviceChoice)?.Id;
        var renderId = (RenderCombo.SelectedItem as DeviceChoice)?.Id;
        var captureMissing = FillDevices(CaptureCombo, _devices.ListCapture(), captureId);
        var renderMissing = FillDevices(RenderCombo, _devices.ListRender(), renderId);
        DeviceNoticeText.Text = captureMissing || renderMissing ? AudioNotices.SavedDeviceMissing : string.Empty;
    }

    // ---- 자막 표시(FR-022) ----
    private void OnFontSizeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateFontSizeText();

    private void UpdateFontSizeText() =>
        FontSizeValueText.Text = FontSizeSlider.Value.ToString("0", CultureInfo.InvariantCulture);

    // ---- 시크릿 슬롯: Soniox API 키 & 원격 서버 접속 토큰 (FR-022, AC-08) ----
    private void OnShowKeyToggled(object sender, RoutedEventArgs e) => _sonioxKeySlot.SyncVisibility();

    private void OnSaveKeyClick(object sender, RoutedEventArgs e) => _sonioxKeySlot.HandleSaveClick();

    private void OnDeleteKeyClick(object sender, RoutedEventArgs e) => _sonioxKeySlot.HandleDeleteClick();

    private void OnShowRemoteTokenToggled(object sender, RoutedEventArgs e) => _remoteTokenSlot.SyncVisibility();

    private void OnSaveRemoteTokenClick(object sender, RoutedEventArgs e) => _remoteTokenSlot.HandleSaveClick();

    private void OnDeleteRemoteTokenClick(object sender, RoutedEventArgs e) => _remoteTokenSlot.HandleDeleteClick();

    private void ClearAllSecretInputs()
    {
        _sonioxKeySlot.Clear();
        _remoteTokenSlot.Clear();
    }

    // ---- Whisper 모델 ----
    private void OnBrowseModelClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Whisper 모델 파일 선택",
            Filter = "Whisper 모델 (*.bin;*.gguf)|*.bin;*.gguf|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true) WhisperPathBox.Text = dialog.FileName;
    }

    // ---- 회의록 저장 ----
    private void OnBrowseMinutesFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "회의록 저장 폴더 선택",
        };
        var initialDir = ResolveInitialMinutesDirectory(MinutesFolderBox.Text);
        if (initialDir is not null) dialog.InitialDirectory = initialDir;

        if (dialog.ShowDialog(this) == true) MinutesFolderBox.Text = dialog.FolderName;
    }

    private void OnResetMinutesFolderClick(object sender, RoutedEventArgs e) =>
        MinutesFolderBox.Text = string.Empty;

    private static string? ResolveInitialMinutesDirectory(string? currentInput)
    {
        if (SettingsInput.TryNormalizeDirectoryPath(currentInput, out var normalized)
            && !string.IsNullOrEmpty(normalized)
            && Directory.Exists(normalized))
        {
            return normalized;
        }

        return Directory.Exists(MinutesPathResolver.DefaultDirectory)
            ? MinutesPathResolver.DefaultDirectory
            : null;
    }

    // ---- 확인 · 취소 · 닫기 ----
    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (TryApplyInput()) DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => ClearAllSecretInputs();

    protected override void OnClosing(CancelEventArgs e)
    {
        ClearAllSecretInputs();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        ClearAllSecretInputs();
        base.OnClosed(e);
    }

    /// <summary>
    /// [확인]의 검증과 값 수집. 성공하면 Selected*를 채우고 true — 창을 닫는 것은 호출자(OnOkClick)다. 테스트가 모달 표시 없이 부를 수 있게 분리했다.
    /// 모든 입력 형식 검증(URL·언어·모델·회의록 경로·API 키·원격 토큰)을 먼저 마친 뒤에만 시크릿을 저장해 부분 저장을 막는다.
    /// </summary>
    internal bool TryApplyInput()
    {
        if (!SettingsInput.TryNormalizeLanguageHint(LanguageCombo.Text, out var language))
        {
            ErrorText.Text = SettingsInput.InvalidLanguageHint;
            return false;
        }

        if (!SettingsInput.TryNormalizeModelName(SonioxModelBox.Text, out var model))
        {
            ErrorText.Text = SettingsInput.InvalidModelName;
            return false;
        }

        if (!SettingsInput.TryNormalizeDirectoryPath(MinutesFolderBox.Text, out var minutesFolder))
        {
            ErrorText.Text = SettingsInput.InvalidMinutesFolder;
            return false;
        }

        if (!SettingsInput.TryNormalizeWebSocketUrl(RemoteServerUrlBox.Text, out var remoteServerUrl))
        {
            ErrorText.Text = SettingsInput.InvalidRemoteServerUrl;
            return false;
        }

        if (!_sonioxKeySlot.TryPreparePending(out var pendingKey, out var sonioxError))
        {
            ErrorText.Text = sonioxError!;
            return false;
        }

        if (!_remoteTokenSlot.TryPreparePending(out var pendingRemoteToken, out var remoteTokenError))
        {
            ErrorText.Text = remoteTokenError!;
            return false;
        }

        ErrorText.Text = string.Empty;
        if (pendingKey is not null && !_sonioxKeySlot.Save(pendingKey)) return false;
        if (pendingRemoteToken is not null && !_remoteTokenSlot.Save(pendingRemoteToken)) return false;

        SelectedCaptureDeviceId = (CaptureCombo.SelectedItem as DeviceChoice)?.Id;
        SelectedRenderDeviceId = (RenderCombo.SelectedItem as DeviceChoice)?.Id;
        SelectedWhisperModelPath = SettingsInput.NormalizePath(WhisperPathBox.Text);
        SelectedSourceLanguageHint = language;
        SelectedSonioxModel = model;
        SelectedRemoteServerUrl = remoteServerUrl;
        SelectedCaptionFontSize = FontSizeSlider.Value;
        SelectedMinutesFolderPath = minutesFolder;
        return true;
    }
}
