using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Ali.App.Audio;
using Ali.App.Minutes;
using Ali.Core.Captions;
using Ali.Core.Display;
using Ali.Core.Engines;
using Ali.Core.Minutes;
using Ali.Core.Modes;
using Ali.Core.Settings;
using Ali.Engines;
using Ali.Engines.Secrets;

namespace Ali.App;

/// <summary>헤더 언어 콤보 항목. Code ""는 자동 감지(원문 전용).</summary>
public sealed record LanguageChoice(string Code, string Name)
{
    public static IReadOnlyList<LanguageChoice> Known { get; } =
    [
        new("", "자동"), new("en", "영어 (en)"), new("ja", "일본어 (ja)"), new("zh", "중국어 (zh)"), new("ko", "한국어 (ko)"),
        new("de", "독일어 (de)"), new("fr", "프랑스어 (fr)"), new("es", "스페인어 (es)"),
    ];

    public override string ToString() => Name;
}

/// <summary>
/// 메인 창. 가정: 모든 핸들러는 UI 스레드에서 실행된다.
/// R1·R3: 세션은 시작 버튼(OnStartStopClick)에서만 시작한다. 생성자·Loaded·타이머에서는 시작하지 않는다.
/// </summary>
public partial class MainWindow : Window
{
    private const double MinFontSize = SettingsInput.MinFontSize;   // 설정 창의 글자 크기와 같은 범위
    private const double MaxFontSize = SettingsInput.MaxFontSize;
    private const double FontStep = SettingsInput.FontStep;
    private const float SignalThreshold = 0.01f;   // A6
    private const string VirtualCableDownloadUrl = "https://vb-audio.com/Cable/";
    internal const string CohereExternalDisclosure = "Cohere 원격 서버(공용 도메인) 모드는 회의 음성을 외부 서버(wss://)로 암호화 전송합니다. 회사 보안 승인 후에만 사용하세요.";
    /// <summary>A1: 종료 정리 제한 시간. 펌프 3초 + 공급자 정지 8초 + 해제 3초의 최악 합(14초)보다 짧게 잡아 사용자가 오래 기다리지 않게 한다.</summary>
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(12);

    private readonly SettingsStore _settingsStore;
    private readonly EngineCatalog _engines;
    private readonly DeviceCatalog _devices;
    private readonly AudioSession _session;
    private readonly CaptionStore _store = new();
    private readonly AutoFollowTracker _tracker = new();
    private readonly CompareCaptionRouter _router = new();          // 비교 모드 좌/우 자막(FR-012)
    private readonly AutoFollowTracker _leftTracker = new();
    private readonly AutoFollowTracker _rightTracker = new();
    private readonly MinutesUiCoordinator _minutes;
    private readonly ISecretStore _secrets = new WindowsCredentialStore();   // API 키는 여기에만 저장한다(AppSettings 금지)
    /// <summary>동의를 받아 Windows 기본 출력을 가상 오디오 장치로 바꾸고 종료 때 되돌린다.</summary>
    private readonly DefaultOutputSwitch _outputSwitch = new(new WindowsDefaultOutput(),
        Path.Combine(Path.GetDirectoryName(SettingsStore.DefaultPath)!, "audio-restore.json"));
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _metricsTimer;                // 비교 모드 지표 1초 주기(FR-013)
    private readonly ProcessCpuMeter _cpuMeter;
    private readonly Process _self = Process.GetCurrentProcess();   // CPU 측정용 핸들. 종료 시 Dispose한다.

    private AppSettings _settings;
    private ScrollViewer? _scrollViewer;
    private ScrollViewer? _leftViewer;
    private ScrollViewer? _rightViewer;
    private bool _loading = true;
    private bool _deferEmptySettingsSave;
    private bool _startPending;
    private bool _stopPending;
    private bool _closeApproved;
    private bool _shuttingDown;
    private string? _lastNotice;
    private long _lastDropped;
    private long _lastOverflows;
    private WindowStyle _previousStyle;
    private WindowState _previousState;
    private bool _isFullScreen;
    private bool _barMode;
    private Rect _barPreviousBounds;
    private WindowState _barPreviousState;
    private ScrollViewer? _barViewer;
    // 기본 출력을 바꾼 동안만 쓴다: 설정이 "(시스템 기본)"이면 캡처는 가상 장치, 재생은 원래 스피커로 보낸다(소리가 맴돌지 않게).
    private string? _captureOverrideId;
    private string? _renderOverrideId;

    public MainWindow()
    {
        InitializeComponent();

        var aliDir = Path.GetDirectoryName(SettingsStore.DefaultPath)!;
        var legacyDir = Path.GetDirectoryName(SettingsStore.LegacyDefaultPath)!;
        var aliRestorePath = Path.Combine(aliDir, "audio-restore.json");

        AppDataMigrationResult migration;
        try
        {
            migration = LegacyTliMigration.MigrateAppData(aliDir, legacyDir);
        }
        catch (Exception)
        {
            migration = new AppDataMigrationResult(SettingsMigrationFailed: !File.Exists(SettingsStore.DefaultPath), CopiedAudioRestore: false);
        }
        _deferEmptySettingsSave = migration.SettingsMigrationFailed;

        try
        {
            if (_outputSwitch.RestorePending() && migration.CopiedAudioRestore && !File.Exists(aliRestorePath))
            {
                LegacyTliMigration.TryCleanupLegacyAudioRestore(legacyDir);
            }
        }
        catch (Exception) { /* 지난 실행이 되돌리지 못하고 끝났을 때의 복구. 실패해도 시작은 한다 */ }

        try
        {
            SecretMigration.MigrateLegacySonioxKey(
                _secrets,
                () => LegacyTliMigration.IsSecretMigrationCompleted(aliDir),
                () => LegacyTliMigration.MarkSecretMigrated(aliDir));
        }
        catch (Exception)
        {
            // 자격 증명 이관 실패가 앱 시작을 막지 않게 한다(시크릿·예외 원문 미노출).
        }

        _settingsStore = new SettingsStore(SettingsStore.DefaultPath);
        _settings = _settingsStore.Load();
        _engines = EngineCatalog.CreateDefault();
        EngineRegistration.RegisterAll(_engines, () => _settings, _secrets);   // 앱 시작 시 1회. 공급자는 시작 시점의 설정을 읽는다.
        _devices = new DeviceCatalog();
        _session = new AudioSession(_devices, _engines);
        _minutes = new MinutesUiCoordinator(_store, _router);

        CaptionList.ItemsSource = _store.Rows;
        BarList.ItemsSource = _store.Rows;
        LeftList.ItemsSource = _router.Left.Rows;
        RightList.ItemsSource = _router.Right.Rows;
        TransmitText.Text = EngineTransmission.StatusText(null, _settings.EngineId, false, _settings.RemoteServerUrl);
        ApplyFontSize(_settings.CaptionFontSize);   // 기본 목록과 비교 목록 2개 모두(FR-020)

        EngineCombo.ItemsSource = _engines.All;
        // 저장된 엔진이 미지원이면 목록의 첫 지원 항목으로 대체한다(실행 중에는 바꿀 수 없다).
        var engineOption = _engines.All.FirstOrDefault(e => e.Id == _settings.EngineId && e.IsSupported)
                           ?? _engines.All.First(e => e.IsSupported);
        EngineCombo.SelectedItem = engineOption;
        if (engineOption.Id != _settings.EngineId)
        {
            _settings = _settings with { EngineId = engineOption.Id };
            TransmitText.Text = EngineTransmission.StatusText(null, _settings.EngineId, false, _settings.RemoteServerUrl);
        }
        ModeCombo.SelectedValue = _settings.OutputMode;
        FillLanguageCombos();

        _session.CaptionUpdated += OnSessionCaptionUpdated;
        _session.EngineStopped += (_, _) =>   // R10
        {
            _store.FinalizeOpenRows();
            _router.FinalizeOpenRows();
        };
        _session.Notice += (_, text) => ShowNotice(text);
        _devices.DeviceChanged += OnDeviceChanged;
        _devices.DefaultDeviceChanged += OnDefaultDeviceChanged;   // M2

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += OnTimerTick;
        _timer.Start();

        var wall = Stopwatch.StartNew();
        _cpuMeter = new ProcessCpuMeter(() => { _self.Refresh(); return _self.TotalProcessorTime; }, () => wall.Elapsed, Environment.ProcessorCount);
        _metricsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _metricsTimer.Tick += OnMetricsTick;
        _metricsTimer.Start();

        Closing += OnWindowClosing;
        Loaded += (_, _) =>
        {
            OfferAudioRouting();
            WarnIfSavedDevicesMissing();
        };

        _loading = false;
        ApplyEngineView();
        UpdateControls();

        // 외부 전송 고지(PRD 08): 저장된 엔진이 Soniox(비교 포함) 또는 공용 원격 서버(Cohere)인 채로 켜도 시작 시점에 고지한다.
        if (ResolveExternalDisclosure(_settings.EngineId, _settings.RemoteServerUrl) is { } disclosure) ShowNotice(disclosure);
    }

    // ---- 세션 시작/중지: _session.StartAsync는 이 핸들러에서만 호출한다 ----
    private async void OnStartStopClick(object sender, RoutedEventArgs e)
    {
        if (_stopPending) return;

        try
        {
            if (_session.IsRunning || _startPending)
            {
                _stopPending = true;
                UpdateControls();
                try
                {
                    await _session.StopAsync();   // 진행 중인 엔진 시작도 취소한다(R11)
                    await Dispatcher.Yield(DispatcherPriority.Normal);
                    _store.FinalizeOpenRows();
                    _router.FinalizeOpenRows();
                    TryAutoSaveMinutes();
                }
                finally
                {
                    _stopPending = false;
                }
            }
            else
            {
                ShowNotice(string.Empty);

                // FR-023: 키·모델 파일이 없으면 엔진을 만들기 전에 고정 문구로 안내한다.
                // H2/FR-003: "스피커만"은 엔진을 쓰지 않으므로 점검하지 않는다 — 키·모델이 없어도 원음 재생은 시작된다.
                if (UsesEngine(_settings.OutputMode))
                {
                    var preflight = RunPreflight();
                    if (preflight.Notices.Count > 0) ShowNotice(string.Join(" / ", preflight.Notices));
                    else if (ResolveExternalDisclosure(_settings.EngineId, _settings.RemoteServerUrl) is { } disclosure) ShowNotice(disclosure);
                    if (!preflight.CanStart) return;
                }

                if (_minutes.IsViewingLoadedMinutes)
                {
                    _store.Clear();
                    _router.Clear();
                    _minutes.ExitLoadedView();
                    _tracker.Resume();
                    ApplyEngineView();
                }

                var startRowCount = _settings.EngineId == EngineIds.Compare
                    ? Math.Max(_router.Left.Rows.Count, _router.Right.Rows.Count)
                    : _store.Rows.Count;
                var sessionId = _minutes.BeginLiveSession(startRowCount);
                _startPending = true;
                UpdateControls();
                try
                {
                    await _session.StartAsync(_settings.OutputMode, _settings.EngineId, EffectiveCaptureId, EffectiveRenderId);
                    if (!_session.IsRunning)
                    {
                        _minutes.DiscardSession(sessionId);
                    }
                }
                catch (Exception)
                {
                    _minutes.DiscardSession(sessionId);
                    throw;
                }
                finally
                {
                    _startPending = false;
                }
            }
        }
        catch (Exception)
        {
            // 예외 원문은 표시하지 않는다(R9).
            ShowNotice(AudioNotices.EngineFaulted);
        }

        UpdateControls();
    }

    private async void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ModeCombo.SelectedValue is not OutputMode mode) return;

        _settings = _settings with { OutputMode = mode };
        SaveSettings(explicitUserChange: true);
        if (!_session.IsRunning) return;

        // H2: 실행 중에 엔진을 쓰는 모드로 바꿀 때도 같은 사전 점검 문구를 먼저 보인다. 점검에 실패해도 모드 전환은 적용한다 —
        // 원음 재생(둘 다)은 계속되고, 엔진은 같은 고정 문구로 시작에 실패한다(키·모델이 없으면 외부 연결 전에 실패한다).
        if (UsesEngine(mode))
        {
            var preflight = RunPreflight();
            if (preflight.Notices.Count > 0) ShowNotice(string.Join(" / ", preflight.Notices));
        }

        try
        {
            await _session.SetModeAsync(mode);
        }
        catch (Exception)
        {
            ShowNotice(AudioNotices.EngineFaulted);
        }
    }

    private void OnEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || EngineCombo.SelectedItem is not EngineOption option || !option.IsSupported) return;

        _settings = _settings with { EngineId = option.Id };
        SaveSettings(explicitUserChange: true);
        ApplyEngineView();
        UpdateTransmitStatus();

        // 외부 전송 고지(PRD 08): 외부로 음성을 전송하는 엔진을 고르면 안내하고, 다른 엔진으로 바꾸면 그 안내만 지운다(다른 안내와 합쳐 있어도).
        if (ResolveExternalDisclosure(option.Id, _settings.RemoteServerUrl) is { } disclosure) ShowNotice(disclosure);
        else if (RemoveExternalDisclosure(_lastNotice) is { } trimmed) ShowNotice(trimmed);
    }

    // ---- 언어(원문 힌트 · 번역 언어): 헤더 콤보에서 언제든 바꾼다 ----
    private void FillLanguageCombos()
    {
        var target = string.IsNullOrWhiteSpace(_settings.TargetLanguage) ? "ko" : _settings.TargetLanguage;
        FillLanguageCombo(SourceLangCombo, _settings.SourceLanguageHint, allowAuto: true);
        FillLanguageCombo(TargetLangCombo, target, allowAuto: false);
        FillLanguageCombo(BarSourceLangCombo, _settings.SourceLanguageHint, allowAuto: true);
        FillLanguageCombo(BarTargetLangCombo, target, allowAuto: false);
    }

    /// <summary>일반 창과 자막 바의 언어 선택이 같은 값을 보이도록 맞춘다.</summary>
    private void SyncLanguageCombos(ComboBox first, ComboBox second, string code)
    {
        _loading = true;
        first.SelectedValue = code;
        second.SelectedValue = code;
        _loading = false;
    }

    /// <summary>목록에 없는 코드(설정 창에서 직접 입력한 값)는 항목으로 추가해 유지한다.</summary>
    private static void FillLanguageCombo(ComboBox combo, string selected, bool allowAuto)
    {
        var choices = LanguageChoice.Known.Where(c => allowAuto || c.Code.Length > 0).ToList();
        if (choices.All(c => c.Code != selected)) choices.Add(new LanguageChoice(selected, selected));
        combo.ItemsSource = choices;
        combo.SelectedValue = selected;
    }

    private async void OnSourceLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ((ComboBox)sender).SelectedValue is not string code || code == _settings.SourceLanguageHint) return;

        _settings = _settings with { SourceLanguageHint = code };
        SyncLanguageCombos(SourceLangCombo, BarSourceLangCombo, code);
        await ApplyLanguageChangeAsync();
    }

    private async void OnTargetLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ((ComboBox)sender).SelectedValue is not string code || code == _settings.TargetLanguage) return;

        _settings = _settings with { TargetLanguage = code };
        SyncLanguageCombos(TargetLangCombo, BarTargetLangCombo, code);
        await ApplyLanguageChangeAsync();
    }

    /// <summary>저장하고, 통역 중이면 엔진만 새 언어로 다시 시작한다(캡처·재생은 유지).</summary>
    private async Task ApplyLanguageChangeAsync()
    {
        SaveSettings(explicitUserChange: true);
        if (!_session.IsRunning) return;

        try
        {
            await _session.RestartEngineAsync();
        }
        catch (Exception)
        {
            ShowNotice(AudioNotices.EngineFaulted);
        }
    }

    private static bool UsesEngine(OutputMode mode) => mode != OutputMode.SpeakerOnly;

    private PreflightResult RunPreflight() =>
        EnginePreflight.Evaluate(_settings.EngineId, HasSonioxKey, _settings.WhisperModelPath, File.Exists, _settings.RemoteServerUrl, HasRemoteServerToken);

    /// <summary>엔진이 compare이면 좌우 비교 화면, 아니면 기본 화면(FR-012). 열람 모드에서는 항상 기본 화면을 유지한다.</summary>
    private void ApplyEngineView()
    {
        var viewingLoaded = _minutes.IsViewingLoadedMinutes;
        var compare = !viewingLoaded && _settings.EngineId == EngineIds.Compare;
        NormalView.Visibility = _barMode || compare ? Visibility.Collapsed : Visibility.Visible;
        CompareView.Visibility = !_barMode && compare ? Visibility.Visible : Visibility.Collapsed;
        BarModeButton.IsEnabled = !compare && !viewingLoaded;   // 자막 바는 실시간 원문+번역 목록을 쓴다. 비교·열람 모드는 대상이 아니다
        LeftHeaderText.Text = _router.LeftName is { } left ? $"좌: {left} 원문" : "좌: 첫 엔진 원문";
        RightHeaderText.Text = _router.RightName is { } right ? $"우: {right} 원문" : "우: 둘째 엔진 원문";
        if (compare) RefreshMetrics();
        UpdateLatestButton();
    }

    // ---- 회의록 저장 · 열기 · 엑셀 내보내기 ----
    private void OnSaveMinutesClick(object sender, RoutedEventArgs e)
    {
        if (_stopPending) return;

        if (!_minutes.HasActiveContent(_settings))
        {
            ShowNotice(MinutesUiCoordinator.EmptySaveNotice);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "회의록 저장",
            Filter = "텍스트 파일 (*.txt)|*.txt|모든 파일 (*.*)|*.*",
            DefaultExt = ".txt",
            AddExtension = true,
            OverwritePrompt = false,
            FileName = MinutesPathResolver.BuildDefaultPrefix(DateTimeOffset.Now) + ".txt",
        };
        if (ResolveInitialMinutesDirectory() is { } initialDir)
        {
            dialog.InitialDirectory = initialDir;
        }

        if (dialog.ShowDialog(this) != true) return;

        var plan = _minutes.ResolveManualSaveTargets(dialog.FileName, _settings);
        if (!plan.HasContent)
        {
            if (!string.IsNullOrEmpty(plan.Notice)) ShowNotice(plan.Notice);
            return;
        }

        if (!ShouldOverwriteManualSave(plan, message =>
                MessageBox.Show(this, message, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes))
        {
            return;
        }

        var result = _minutes.SaveManual(plan);
        ShowNotice(result.Notice);
    }

    internal static bool ShouldOverwriteManualSave(ManualSavePlan plan, Func<string, bool> confirmPrompt)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(confirmPrompt);

        if (plan.ExistingPaths.Count == 0)
        {
            return true;
        }

        var existingNames = plan.ExistingPaths
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name));
        var message = "다음 파일이 이미 존재합니다. 덮어쓰시겠습니까?\n\n" + string.Join("\n", existingNames);
        return confirmPrompt(message);
    }

    private void OnOpenMinutesClick(object sender, RoutedEventArgs e)
    {
        if (IsSessionBusy())
        {
            ShowNotice(MinutesUiCoordinator.OpenBlockedWhileRunningNotice);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "회의록 열기",
            Filter = "텍스트 파일 (*.txt)|*.txt|모든 파일 (*.*)|*.*",
        };
        if (ResolveInitialMinutesDirectory() is { } initialDir)
        {
            dialog.InitialDirectory = initialDir;
        }

        if (dialog.ShowDialog(this) != true) return;

        var open = _minutes.OpenMinutes(dialog.FileName, IsSessionBusy());
        if (!open.Succeeded || open.LoadResult is null)
        {
            ShowNotice(open.Notice);
            return;
        }

        _store.ReplaceAll(open.LoadResult.Segments);
        _tracker.Pause();
        ApplyEngineView();
        ShowNotice(open.Notice);
        _ = Dispatcher.BeginInvoke(() =>
        {
            _scrollViewer?.ScrollToHome();
            _tracker.Pause();
            UpdateLatestButton();
        }, DispatcherPriority.Loaded);
    }

    private void OnExportExcelClick(object sender, RoutedEventArgs e)
    {
        if (_stopPending) return;

        if (!_minutes.HasActiveContent(_settings))
        {
            ShowNotice(MinutesUiCoordinator.EmptyExportNotice);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "엑셀로 내보내기",
            Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx",
            DefaultExt = ".xlsx",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = MinutesPathResolver.BuildDefaultPrefix(DateTimeOffset.Now) + ".xlsx",
        };
        if (ResolveInitialMinutesDirectory() is { } initialDir)
        {
            dialog.InitialDirectory = initialDir;
        }

        if (dialog.ShowDialog(this) != true) return;

        var result = _minutes.ExportExcel(dialog.FileName, _settings);
        ShowNotice(result.Notice);
    }

    private void TryAutoSaveMinutes()
    {
        var result = _minutes.EndLiveSessionAutoSave(_settings, isBarMode: _barMode);
        if (ShouldExitBarMode(result, _barMode))
        {
            SetBarMode(false);
        }

        if (!string.IsNullOrEmpty(result.Notice))
        {
            ShowNotice(result.Notice);
        }
    }

    internal static bool ShouldExitBarMode(MinutesAutoSaveResult result, bool isBarMode)
    {
        ArgumentNullException.ThrowIfNull(result);
        return isBarMode && result.RequiresBarExit;
    }

    private string? ResolveInitialMinutesDirectory()
    {
        var configured = MinutesPathResolver.ResolveDirectory(_settings.MinutesFolderPath);
        if (Directory.Exists(configured)) return configured;

        var defaultDir = MinutesPathResolver.DefaultDirectory;
        if (Directory.Exists(defaultDir)) return defaultDir;

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return !string.IsNullOrEmpty(documents) && Directory.Exists(documents) ? documents : null;
    }

    private bool HasSonioxKey() => HasSecret(_secrets, SecretKeys.SonioxApiKey);

    private bool HasRemoteServerToken() => HasSecret(_secrets, SecretKeys.RemoteServerToken);

    internal static bool HasSecret(ISecretStore secrets, string key)
    {
        try
        {
            return secrets.Exists(key);   // 키·토큰 값은 읽지 않는다
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static string? ResolveExternalDisclosure(string? engineId, string? remoteServerUrl)
    {
        if (!EngineTransmission.SendsExternally(engineId, remoteServerUrl)) return null;
        return engineId == EngineIds.Cohere ? CohereExternalDisclosure : EngineTransmission.SonioxDisclosure;
    }

    internal static string? RemoveExternalDisclosure(string? notice)
    {
        if (string.IsNullOrEmpty(notice)) return null;

        var updated = notice;
        var changed = false;
        foreach (var disclosure in new[] { EngineTransmission.SonioxDisclosure, CohereExternalDisclosure })
        {
            if (updated.Contains(disclosure, StringComparison.Ordinal))
            {
                updated = updated.Replace(disclosure, string.Empty, StringComparison.Ordinal);
                changed = true;
            }
        }

        return changed ? updated.Trim(' ', '/') : null;
    }

    private void UpdateTransmitStatus()
    {
        var s = _session.GetStatus();
        TransmitText.Text = EngineTransmission.StatusText(s.EngineId, _settings.EngineId, s.Running, _settings.RemoteServerUrl);
    }

    // ---- 설정 창(FR-022) ----
    private async void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_devices, _secrets, _settings) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var previousUrl = _settings.RemoteServerUrl;
        var devicesChanged = dialog.SelectedCaptureDeviceId != _settings.CaptureDeviceId
                             || dialog.SelectedRenderDeviceId != _settings.RenderDeviceId;
        _settings = ApplySettingsSelection(_settings, dialog);
        ApplyFontSize(_settings.CaptionFontSize);
        _loading = true;   // 설정 창에서 바꾼 원문 힌트를 헤더 콤보에 반영만 한다(엔진 재시작 없음 — 다음 시작부터 적용)
        FillLanguageCombos();
        _loading = false;
        SaveSettings(explicitUserChange: true);
        UpdateTransmitStatus();
        if (!_session.IsRunning)
        {
            var previousDisclosure = ResolveExternalDisclosure(_settings.EngineId, previousUrl);
            var currentDisclosure = ResolveExternalDisclosure(_settings.EngineId, _settings.RemoteServerUrl);
            if (!string.Equals(previousDisclosure, currentDisclosure, StringComparison.Ordinal))
            {
                if (currentDisclosure is not null) ShowNotice(currentDisclosure);
                else if (RemoveExternalDisclosure(_lastNotice) is { } trimmed) ShowNotice(trimmed);
            }
        }
        if (!_session.IsRunning) return;

        // M2: 장치를 바꾸지 않았어도, 실행 중인데 캡처·재생 경로가 빠져 있으면(기본 장치 분리 뒤 같은 "(시스템 기본)"을 다시 확인한 경우 등)
        // 재조정한다. 장치가 같으면 SetDevicesAsync는 열린 경로를 건드리지 않고 빠진 경로만 다시 연다.
        var wanted = OutputModeRules.Desired(true, _settings.OutputMode) & (AudioPaths.Capture | AudioPaths.Playback);
        var pathMissing = (wanted & ~_session.ActivePaths) != AudioPaths.None;
        if (!devicesChanged && !pathMissing) return;

        try
        {
            await _session.SetDevicesAsync(EffectiveCaptureId, EffectiveRenderId);
        }
        catch (Exception)
        {
            ShowNotice(AudioNotices.EngineFaulted);
        }
    }

    internal static AppSettings ApplySettingsSelection(AppSettings current, SettingsWindow dialog)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(dialog);

        return current with
        {
            CaptureDeviceId = dialog.SelectedCaptureDeviceId,
            RenderDeviceId = dialog.SelectedRenderDeviceId,
            WhisperModelPath = dialog.SelectedWhisperModelPath,
            SourceLanguageHint = dialog.SelectedSourceLanguageHint,
            SonioxModel = dialog.SelectedSonioxModel,
            CaptionFontSize = dialog.SelectedCaptionFontSize,   // 상단 [글자 −/+]와 같은 설정값(L8)
            MinutesFolderPath = dialog.SelectedMinutesFolderPath,
            RemoteServerUrl = dialog.SelectedRemoteServerUrl,
        };
    }

    // ---- 자막 ----
    private void OnSessionCaptionUpdated(object? sender, CaptionUpdate update)
    {
        try
        {
            if (_settings.EngineId == EngineIds.Compare)
            {
                if (EnsureRouterConfigured()) _router.Apply(update);
            }
            else
            {
                _store.Apply(update);
            }
        }
        catch (ArgumentException)
        {
            // 공급자가 계약을 어긴 갱신(중복 ID, 번역 상태와 본문 불일치)은 버린다. 목록은 바뀌지 않는다.
        }
    }

    private void OnCaptionScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        FollowScroll(e, _tracker, ref _scrollViewer);
        UpdateLatestButton();
    }

    private void OnLeftScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        FollowScroll(e, _leftTracker, ref _leftViewer);
        UpdateLatestButton();
    }

    private void OnRightScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        FollowScroll(e, _rightTracker, ref _rightViewer);
        UpdateLatestButton();
    }

    private static void FollowScroll(ScrollChangedEventArgs e, AutoFollowTracker tracker, ref ScrollViewer? viewer)
    {
        if (e.OriginalSource is not ScrollViewer sv) return;

        viewer = sv;
        if (tracker.OnScrollChanged(e.VerticalOffset, e.VerticalChange, sv.ScrollableHeight,
                                    e.ExtentHeightChange, e.ViewportHeightChange))
        {
            sv.ScrollToEnd();
        }
    }

    private void UpdateLatestButton()
    {
        var show = ShouldShowLatestButton(
            isCompareView: CompareView.Visibility == Visibility.Visible,
            isFollowing: _tracker.IsFollowing,
            scrollableHeight: _scrollViewer?.ScrollableHeight,
            isLeftFollowing: _leftTracker.IsFollowing,
            leftScrollableHeight: _leftViewer?.ScrollableHeight,
            isRightFollowing: _rightTracker.IsFollowing,
            rightScrollableHeight: _rightViewer?.ScrollableHeight);
        LatestButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static bool ShouldShowLatestButton(
        bool isCompareView,
        bool isFollowing,
        double? scrollableHeight,
        bool isLeftFollowing = true,
        double? leftScrollableHeight = null,
        bool isRightFollowing = true,
        double? rightScrollableHeight = null)
    {
        if (isCompareView)
        {
            var leftNeeds = (leftScrollableHeight ?? 0) > 0 && !isLeftFollowing;
            var rightNeeds = (rightScrollableHeight ?? 0) > 0 && !isRightFollowing;
            return leftNeeds || rightNeeds;
        }

        return (scrollableHeight ?? 0) > 0 && !isFollowing;
    }

    private void OnLatestClick(object sender, RoutedEventArgs e)
    {
        _tracker.Resume();
        _leftTracker.Resume();
        _rightTracker.Resume();
        _scrollViewer?.ScrollToEnd();
        _leftViewer?.ScrollToEnd();
        _rightViewer?.ScrollToEnd();
        LatestButton.Visibility = Visibility.Collapsed;
    }

    // ---- 비교 모드(FR-012, FR-013) ----
    /// <summary>좌/우 엔진 이름은 비교 공급자의 지표에서 얻는다(첫 엔진 = 좌). 공급자가 활성일 때만 성공한다.</summary>
    private bool EnsureRouterConfigured()
    {
        if (_router.IsConfigured) return true;
        if (_session.GetCompareMetrics() is not { } metrics) return false;

        // L4: 두 엔진 이름이 같거나 비어 있으면 SetEngines가 예외를 던져 타이머 틱에서 앱이 종료된다. 예외 없이 고정 문구로 안내한다.
        if (!_router.TrySetEngines(metrics.Primary.EngineName, metrics.Secondary.EngineName))
        {
            ShowNotice(AudioNotices.CompareEngineNamesInvalid);
            return false;
        }

        ApplyEngineView();
        return true;
    }

    private void OnMetricsTick(object? sender, EventArgs e)
    {
        if (CompareView.Visibility == Visibility.Visible) RefreshMetrics();
    }

    private void RefreshMetrics()
    {
        var cpu = _cpuMeter.Sample();
        if (_session.GetCompareMetrics() is { } metrics)
        {
            EnsureRouterConfigured();
            LeftMetricsText.Text = CompareMetricsText.Engine(metrics.Primary);
            RightMetricsText.Text = CompareMetricsText.Engine(metrics.Secondary);
            CompareFooterText.Text = CompareMetricsText.Footer(metrics, cpu);
        }
        else
        {
            LeftMetricsText.Text = RightMetricsText.Text = "대기 중 — 통역을 시작하면 엔진별 지표가 표시됩니다.";
            CompareFooterText.Text = StatusBarText.CompareTranslationUnsupported;
        }
    }

    // ---- 글자 크기 · 전체화면 ----
    private void OnFontSmallerClick(object sender, RoutedEventArgs e) => ChangeFontSize(-FontStep);

    private void OnFontLargerClick(object sender, RoutedEventArgs e) => ChangeFontSize(FontStep);

    private void ChangeFontSize(double delta)
    {
        var size = Math.Clamp(_settings.CaptionFontSize + delta, MinFontSize, MaxFontSize);
        if (size == _settings.CaptionFontSize) return;

        _settings = _settings with { CaptionFontSize = size };
        ApplyFontSize(size);
        SaveSettings(explicitUserChange: true);
    }

    /// <summary>기본 자막 목록과 비교 화면 목록 2개에 같은 글자 크기를 적용한다(FR-020, AC-10).</summary>
    private void ApplyFontSize(double size)
    {
        CaptionList.FontSize = size;
        BarList.FontSize = size;
        LeftList.FontSize = size;
        RightList.FontSize = size;
        FontSizeText.Text = size.ToString("0", CultureInfo.InvariantCulture);
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => ToggleFullScreen(!_isFullScreen);

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isFullScreen)
        {
            ToggleFullScreen(false);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _barMode)
        {
            SetBarMode(false);
            e.Handled = true;
        }
    }

    // ---- 자막 바 모드: 작업 표시줄 바로 위에 3줄 높이로 깔고 원문 위·번역 아래로 보인다 ----
    private void OnBarModeClick(object sender, RoutedEventArgs e) => SetBarMode(!_barMode);

    private void SetBarMode(bool enable)
    {
        if (enable == _barMode) return;

        if (enable)
        {
            ToggleFullScreen(false);
            _barPreviousState = WindowState;
            WindowState = WindowState.Normal;
            _barPreviousBounds = new Rect(Left, Top, Width, Height);

            TopBar.Visibility = Visibility.Collapsed;
            StatusBar.Visibility = Visibility.Collapsed;
            BarView.Visibility = Visibility.Visible;
            BarPinToggle.IsChecked = true;   // 아직 _barMode가 아니라 핸들러는 아무것도 하지 않는다
            _barMode = true;
            ApplyEngineView();
            ApplyBarPin(true);
        }
        else
        {
            _barMode = false;
            Topmost = false;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            Left = _barPreviousBounds.Left;
            Top = _barPreviousBounds.Top;
            Width = _barPreviousBounds.Width;
            Height = _barPreviousBounds.Height;
            WindowState = _barPreviousState;

            BarView.Visibility = Visibility.Collapsed;
            TopBar.Visibility = Visibility.Visible;
            StatusBar.Visibility = Visibility.Visible;
            ApplyEngineView();
        }
    }

    private void OnBarPinChanged(object sender, RoutedEventArgs e)
    {
        if (_barMode) ApplyBarPin(BarPinToggle.IsChecked == true);
    }

    /// <summary>고정: 항상 위 + 테두리 없는 바를 작업 표시줄 위에 붙인다. 해제: 제목 표시줄이 있는 일반 창으로 돌려 옮기고 크기를 바꿀 수 있게 한다.</summary>
    private void ApplyBarPin(bool pinned)
    {
        Topmost = pinned;
        WindowStyle = pinned ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = pinned ? ResizeMode.NoResize : ResizeMode.CanResize;
        BarPinToggle.Content = pinned ? "" : "";   // Segoe MDL2: 고정됨 / 고정

        var area = SystemParameters.WorkArea;
        var frame = pinned ? 0 : SystemParameters.WindowCaptionHeight + 2 * SystemParameters.ResizeFrameHorizontalBorderHeight;
        Width = area.Width;
        Height = Math.Round(_settings.CaptionFontSize * 1.35 * 3 + 14 + frame);   // 자막 3줄
        Left = area.Left;
        Top = area.Bottom - Height;
        _barViewer?.ScrollToEnd();
    }

    private void OnBarScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer viewer) return;

        _barViewer = viewer;
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) viewer.ScrollToEnd();   // 항상 최신 문장을 따라간다
    }

    private void OnBarMouseDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void ToggleFullScreen(bool enable)
    {
        if (enable == _isFullScreen) return;

        if (enable)
        {
            _previousStyle = WindowStyle;
            _previousState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;   // 이미 최대화였어도 상태 변경이 일어나야 작업 표시줄까지 덮는다
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = _previousStyle;
            WindowState = _previousState;
        }

        _isFullScreen = enable;
    }

    // ---- 장치 ----
    private async void OnDeviceChanged(object? sender, DeviceChange change)
    {
        try
        {
            await _session.HandleDeviceChangeAsync(change);
        }
        catch (Exception)
        {
            // 장치 알림 처리 실패는 표시할 안전한 문구가 없다(R9). 다음 알림에서 다시 판단한다.
        }
    }

    /// <summary>M2: 시스템 기본 장치가 바뀌면 기본 장치를 쓰던 빠진 경로를 복구한다(판단은 DeviceChangeRules).</summary>
    private async void OnDefaultDeviceChanged(object? sender, EventArgs e)
    {
        try
        {
            await _session.HandleDefaultDeviceChangedAsync();
        }
        catch (Exception)
        {
            // 장치 알림 처리 실패는 표시할 안전한 문구가 없다(R9). 다음 알림에서 다시 판단한다.
        }
    }

    // ---- Windows 기본 출력 자동 전환 ----
    private string? EffectiveCaptureId => _settings.CaptureDeviceId ?? _captureOverrideId;

    private string? EffectiveRenderId => _settings.RenderDeviceId ?? _renderOverrideId;

    /// <summary>
    /// 가상 오디오 장치(CABLE Input)가 있고 기본 출력이 아직 그것이 아니면 바꿀지 묻는다. 동의하면 바꾸고 종료 때 되돌린다.
    /// 장치가 없거나 이미 기본 출력이면 묻지 않는다(되돌릴 것도 없다).
    /// </summary>
    private void OfferAudioRouting()
    {
        var cables = DefaultOutputSwitch.FindCables(_devices.ListRender(), _devices.ListCapture());
        if (cables.Count == 0)
        {
            OfferVirtualCableInstall();
            return;
        }

        if (cables.Any(c => !_outputSwitch.NeedsSwitch(c.Render.Id))) return;   // 이미 어느 가상 케이블이 기본 출력이다
        var cable = cables[0];

        var answer = MessageBox.Show(this,
            "오디오 설정을 바꾸시겠습니까?\n\nWindows 기본 출력을 'CABLE Input'으로 바꿔 PC 소리를 통역에 연결합니다.\n앱을 끄면 원래대로 되돌립니다.",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            _renderOverrideId = _outputSwitch.Switch(cable.Render.Id);
            _captureOverrideId = cable.Capture?.Id;
            ShowNotice("Windows 기본 출력을 CABLE Input으로 바꿨습니다 — 앱을 끄면 원래대로 되돌립니다.");
        }
        catch (Exception)
        {
            try { _outputSwitch.RestorePending(); } catch (Exception) { /* 아래 안내로 충분하다 */ }
            ShowNotice("Windows 오디오 설정을 바꾸지 못했습니다 — 소리 설정에서 직접 바꾸세요.");
        }
    }

    /// <summary>가상 오디오 장치가 없으면 설치할지 묻고, 동의하면 내려받기 페이지를 기본 브라우저로 연다. 앱이 직접 내려받거나 설치하지는 않는다.</summary>
    private void OfferVirtualCableInstall()
    {
        var answer = MessageBox.Show(this,
            "가상 오디오 장치(VB-CABLE)가 설치되어 있지 않습니다. 설치하시겠습니까?\n\n[예]를 누르면 내려받기 페이지가 열립니다. 설치한 뒤 앱을 다시 실행하세요.",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            Process.Start(new ProcessStartInfo(VirtualCableDownloadUrl) { UseShellExecute = true });
        }
        catch (Exception)
        {
            ShowNotice("브라우저를 열지 못했습니다 — " + VirtualCableDownloadUrl + " 에서 VB-CABLE을 내려받으세요.");
        }
    }

    private void WarnIfSavedDevicesMissing()
    {
        var captureMissing = _settings.CaptureDeviceId is { } captureId && _devices.ListCapture().All(d => d.Id != captureId);
        var renderMissing = _settings.RenderDeviceId is { } renderId && _devices.ListRender().All(d => d.Id != renderId);
        if (!captureMissing && !renderMissing) return;

        // 시작 시 외부 전송 고지가 이미 떠 있으면 가리지 않고 함께 보인다(PRD 08).
        ShowNotice(string.IsNullOrEmpty(_lastNotice) ? AudioNotices.SavedDeviceMissing : AudioNotices.SavedDeviceMissing + " / " + _lastNotice);   // N11
    }

    // ---- 상태줄 (100ms) ----
    private void OnTimerTick(object? sender, EventArgs e)
    {
        var s = _session.GetStatus();

        AudioText.Text = !s.Running ? "오디오: 중지"
            : !s.ActivePaths.HasFlag(AudioPaths.Capture) ? "오디오: 장치 없음"
            : s.InputPeak >= SignalThreshold ? "오디오: 신호 있음"
            : "오디오: 무음";
        PeakBar.Value = s.Running ? Math.Clamp(s.InputPeak, 0f, 1f) : 0;

        PlaybackText.Text = s.ActivePaths.HasFlag(AudioPaths.Playback) ? $"재생: 켜짐({s.RenderName})" : "재생: 꺼짐";

        var engineState = StatusBarText.EngineState(s.EngineStatus);
        EngineText.Text = s.EngineName is null
            ? $"엔진: {engineState}"
            : $"엔진: {engineState} ({s.EngineName}) · 수신 {s.EngineSentBytes / 1024} KB";

        LatencyText.Text = "지연: " + StatusBarText.Latency(s.LastFinalLatency);
        TransmitText.Text = EngineTransmission.StatusText(s.EngineId, _settings.EngineId, s.Running, _settings.RemoteServerUrl);   // 선택과 실제 전송을 구분(M7)
        DropText.Text = StatusBarText.Drops(s.EngineDroppedChunks, s.PlaybackOverflows, s.EngineQueueLength, AudioSession.EngineQueueCapacity);   // PRD 07 장애 표

        // 포화 감지(R15, FR-023): 직전 틱보다 늘었을 때만 알린다.
        if (s.EngineDroppedChunks > _lastDropped) ShowNotice(AudioNotices.EngineQueueSaturated);
        if (s.PlaybackOverflows > _lastOverflows) ShowNotice(AudioNotices.PlaybackBufferSaturated);
        _lastDropped = s.EngineDroppedChunks;
        _lastOverflows = s.PlaybackOverflows;

        UpdateControls();
    }

    private bool IsSessionBusy() =>
        _session.IsRunning || _startPending || _stopPending || _session.IsEngineBusy;

    internal readonly record struct MainControlStates(
        string StartStopText,
        bool StartStopEnabled,
        bool BarStartStopEnabled,
        bool SaveMinutesEnabled,
        bool ExportExcelEnabled,
        bool OpenMinutesEnabled,
        bool EngineComboEnabled,
        bool BarModeEnabled);

    internal static MainControlStates ComputeControlStates(
        bool isRunning,
        bool startPending,
        bool stopPending,
        bool isEngineBusy,
        bool isViewingLoadedMinutes,
        bool isCompareEngine)
    {
        var running = isRunning || startPending;
        var busy = isRunning || startPending || stopPending || isEngineBusy;
        return new MainControlStates(
            StartStopText: running ? "통역 중지" : "통역 시작",
            StartStopEnabled: !stopPending,
            BarStartStopEnabled: !stopPending,
            SaveMinutesEnabled: !stopPending,
            ExportExcelEnabled: !stopPending,
            OpenMinutesEnabled: !busy,
            EngineComboEnabled: !busy,
            BarModeEnabled: !isViewingLoadedMinutes && !isCompareEngine);
    }

    private void UpdateControls()
    {
        var states = ComputeControlStates(
            _session.IsRunning,
            _startPending,
            _stopPending,
            _session.IsEngineBusy,
            _minutes.IsViewingLoadedMinutes,
            _settings.EngineId == EngineIds.Compare);
        StartStopButton.Content = states.StartStopText;
        BarStartStopButton.Content = states.StartStopText;
        StartStopButton.IsEnabled = states.StartStopEnabled;
        BarStartStopButton.IsEnabled = states.BarStartStopEnabled;
        SaveMinutesButton.IsEnabled = states.SaveMinutesEnabled;
        ExportExcelButton.IsEnabled = states.ExportExcelEnabled;
        OpenMinutesButton.IsEnabled = states.OpenMinutesEnabled;
        // B2: 중지 뒤 정지 드레인(최대 약 11초) 동안에도 공급자가 살아 있으므로 엔진 선택을 잠근 채 둔다.
        EngineCombo.IsEnabled = states.EngineComboEnabled;
        BarModeButton.IsEnabled = states.BarModeEnabled;
    }

    private void ShowNotice(string text)
    {
        if (text == _lastNotice) return;
        _lastNotice = text;
        NoticeText.Text = text;
    }

    private void SaveSettings(bool explicitUserChange = false) =>
        TrySaveSettings(_settingsStore, _settings, ref _deferEmptySettingsSave, explicitUserChange);

    internal static bool TrySaveSettings(
        SettingsStore store, AppSettings settings, ref bool deferEmptySettingsSave, bool explicitUserChange)
    {
        if (explicitUserChange) deferEmptySettingsSave = false;
        if (deferEmptySettingsSave) return false;

        try
        {
            store.Save(settings);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 설정 저장 실패는 동작을 막지 않는다. 다음 변경 때 다시 저장한다.
            return false;
        }
    }

    // ---- 종료(R29): 확인 대화상자 없이 정리 후 닫는다 ----
    /// <summary>
    /// A1: 첫 닫기는 항상 취소하고 정리를 시작한다. 정리가 끝나면 Closing 핸들러 밖에서 다시 Close()한다.
    /// 정리가 동기로 끝나는 경우(세션 없음·중지됨)에 Closing 핸들러 안에서 Close()를 부르면 WPF가 무시하고 e.Cancel만 남아
    /// 첫 닫기가 사라졌다 — 그래서 반드시 Dispatcher로 넘긴다.
    /// </summary>
    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closeApproved) return;

        e.Cancel = true;
        if (_shuttingDown) return;
        _shuttingDown = true;
        _ = ShutdownAsync();
    }

    private async Task ShutdownAsync()
    {
        _timer.Stop();
        _metricsTimer.Stop();
        try { _outputSwitch.RestorePending(); } catch (Exception) { /* 되돌리기 실패가 종료를 막지 않게 한다. 상태 파일이 남으면 다음 실행 때 다시 시도한다 */ }
        var cleanedUp = false;
        try
        {
            // 제한 시간 안에 못 끝나도 종료는 진행한다(남은 정리는 프로세스 종료가 대신한다).
            await _session.DisposeAsync().AsTask().WaitAsync(ShutdownTimeout);
            cleanedUp = true;
        }
        catch (Exception)
        {
            // 정리 실패·시간 초과가 종료를 막지 않게 한다.
        }

        if (cleanedUp)
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Normal);
                _store.FinalizeOpenRows();
                _router.FinalizeOpenRows();
                TryAutoSaveMinutes();
            }
            catch (Exception)
            {
                // 자동 저장 실패가 창 닫기를 막지 않게 한다.
            }
        }

        try { _devices.Dispose(); } catch (Exception) { /* 위와 같다 */ }
        try { _self.Dispose(); } catch (Exception) { /* L6: 타이머가 멈춘 뒤라 CPU 측정이 더는 쓰지 않는다 */ }
        try { SaveSettings(); } catch (Exception) { /* 저장 실패가 창 닫기를 막지 않게 한다 */ }
        _closeApproved = true;
        // Closing 핸들러가 반환된 뒤에 실행된다. 정리가 끝나지 않았으면 캡처 장치(마이크)가 열린 채
        // 프로세스가 남지 않도록 창을 닫은 뒤 프로세스를 끝낸다.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            Close();
            if (!cleanedUp) Environment.Exit(0);
        }));
    }
}
