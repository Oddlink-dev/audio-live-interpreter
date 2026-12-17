using System.IO;
using System.Security;
using Ali.Core.Captions;
using Ali.Core.Engines;
using Ali.Core.Minutes;
using Ali.Core.Settings;

namespace Ali.App.Minutes;

/// <summary>자동 저장 실행 결과.</summary>
public sealed record MinutesAutoSaveResult(
    bool Succeeded,
    bool Saved,
    bool RequiresBarExit,
    MinutesSaveResult? SaveResult,
    string? SelectedEngineName,
    string? Notice);

/// <summary>수동 저장 시 확정된 행 스냅샷·분류·대상 경로·기존 파일 충돌 목록.</summary>
public sealed record ManualSavePlan(
    bool HasContent,
    IReadOnlyList<MinutesEntry> Entries,
    MinutesLanguageClassification? Classification,
    string? PrimaryPath,
    string? SecondaryPath,
    IReadOnlyList<string> ExistingPaths,
    string? SelectedEngineName,
    string? Notice);

/// <summary>수동 저장 또는 Excel 내보내기 결과.</summary>
public sealed record MinutesOperationResult(
    bool Succeeded,
    string? PrimaryPath,
    string? SecondaryPath,
    string? SelectedEngineName,
    string Notice);

/// <summary>회의록 TXT 열람 결과.</summary>
public sealed record MinutesOpenResult(
    bool Succeeded,
    MinutesLoadResult? LoadResult,
    string Notice);

/// <summary>
/// 메인 창의 회의록 세션 수명주기(자동/수동 저장, 열람 모드, 비교 모드 행 선택, Excel 내보내기)를 조율한다.
/// UI 스레드에서만 호출하는 것을 전제로 한다.
/// </summary>
public sealed class MinutesUiCoordinator
{
    public const string AutoSaveFailedNotice = "회의록 자동 저장에 실패했습니다 — 저장 폴더와 권한을 확인하세요.";
    public const string EmptySaveNotice = "저장할 회의록 내용이 없습니다.";
    public const string SaveFailedNotice = "회의록 저장에 실패했습니다 — 경로와 쓰기 권한을 확인하세요.";
    public const string OpenBlockedWhileRunningNotice = "통역 중에는 회의록을 열 수 없습니다 — 먼저 통역을 중지하세요.";
    public const string EmptyExportNotice = "내보낼 회의록 내용이 없습니다.";
    public const string ExcelFailedNotice = "엑셀 파일 저장에 실패했습니다 — 파일이 열려 있거나 쓰기 권한이 없는지 확인하세요.";

    private readonly CaptionStore _store;
    private readonly CompareCaptionRouter _router;
    private readonly Func<string, MinutesLanguageClassification, IReadOnlyList<CaptionRow>, MinutesSaveResult> _autoSave;
    private readonly Func<string, string?, MinutesLanguageClassification, IReadOnlyList<CaptionRow>, MinutesSaveResult>? _customManualSave;
    private readonly Action<string, MinutesLanguageClassification, IReadOnlyList<CaptionRow>> _exportExcel;

    private int _leftRowStartIndex;
    private int _rightRowStartIndex;

    public MinutesUiCoordinator(
        CaptionStore store,
        CompareCaptionRouter router,
        Func<string, MinutesLanguageClassification, IReadOnlyList<CaptionRow>, MinutesSaveResult>? autoSaveFunc = null,
        Func<string, string?, MinutesLanguageClassification, IReadOnlyList<CaptionRow>, MinutesSaveResult>? manualSaveFunc = null,
        Action<string, MinutesLanguageClassification, IReadOnlyList<CaptionRow>>? excelExportAction = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _autoSave = autoSaveFunc ?? ((dir, classification, rows) => MinutesTextStorage.Save(dir, classification, rows));
        _customManualSave = manualSaveFunc;
        _exportExcel = excelExportAction ?? ((path, classification, rows) =>
            ExcelMinutesExporter.Export(path, classification, rows));
    }

    public int LiveSessionId { get; private set; }
    public int LastAutoSavedSessionId { get; private set; }
    public int SessionRowStartIndex { get; private set; }
    public bool IsViewingLoadedMinutes { get; private set; }
    public MinutesLanguageClassification? LoadedClassification { get; private set; }

    /// <summary>실시간 통역 세션을 시작할 때 새 세션 ID와 시작 행 오프셋을 기록한다.</summary>
    public int BeginLiveSession(int currentRowCount)
    {
        LiveSessionId++;
        SessionRowStartIndex = Math.Max(0, currentRowCount);
        _leftRowStartIndex = _router.Left.Rows.Count;
        _rightRowStartIndex = _router.Right.Rows.Count;
        return LiveSessionId;
    }

    /// <summary>시작 자체가 실패한 세션을 자동 저장 대상에서 제외한다.</summary>
    public void DiscardSession(int sessionId)
    {
        if (sessionId > 0 && LiveSessionId == sessionId)
        {
            LastAutoSavedSessionId = LiveSessionId;
        }
    }

    /// <summary>열람 모드를 해제하고 로드된 분류 메타데이터를 비운다.</summary>
    public void ExitLoadedView()
    {
        IsViewingLoadedMinutes = false;
        LoadedClassification = null;
        SessionRowStartIndex = 0;
        _leftRowStartIndex = 0;
        _rightRowStartIndex = 0;
    }

    /// <summary>현재 화면에 저장·내보내기 가능한 실질 자막 행이 있는지 반환한다.</summary>
    public bool HasActiveContent(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var (rows, _) = GetActiveRows(settings.EngineId);
        return HasSubstantiveContent(rows);
    }

    /// <summary>
    /// 현재 화면 모드에 맞는 전체 활성 행을 반환한다.
    /// 열람 모드에서는 Compare 엔진이 선택되어 있어도 항상 _store.Rows를 우선한다.
    /// </summary>
    public (IReadOnlyList<CaptionRow> Rows, string? SelectedEngineName) GetActiveRows(string? engineId)
    {
        if (IsViewingLoadedMinutes || !string.Equals(engineId, EngineIds.Compare, StringComparison.Ordinal))
        {
            return (_store.Rows, null);
        }

        return SelectCompareRows(_router.Left.Rows, _router.LeftName, _router.Right.Rows, _router.RightName);
    }

    /// <summary>열람 모드에서는 로드된 언어 분류를 우선하고, 실시간 화면에서는 설정과 행 분포로 분류한다.</summary>
    public MinutesLanguageClassification ResolveClassification(
        AppSettings settings,
        IReadOnlyList<CaptionRow> rows)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(rows);

        if (IsViewingLoadedMinutes && LoadedClassification is not null)
        {
            return LoadedClassification;
        }

        return MinutesLanguageResolver.Classify(
            settings.SourceLanguageHint,
            settings.TargetLanguage,
            rows);
    }

    /// <summary>세션 종료 시 현재 세션에 새로 쌓인 행만 세션당 최대 1회 자동 저장한다.</summary>
    public MinutesAutoSaveResult EndLiveSessionAutoSave(AppSettings settings, bool isBarMode = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (LiveSessionId == 0 || LiveSessionId == LastAutoSavedSessionId)
        {
            return new MinutesAutoSaveResult(
                Succeeded: true,
                Saved: false,
                RequiresBarExit: false,
                SaveResult: null,
                SelectedEngineName: null,
                Notice: null);
        }

        // 중지/종료 경합에서 동일 세션이 이중 저장되지 않도록 I/O 전에 즉시 마킹한다.
        LastAutoSavedSessionId = LiveSessionId;

        var (rows, selectedEngineName) = SelectSessionRowsForAutoSave(settings.EngineId);
        if (!HasSubstantiveContent(rows))
        {
            return new MinutesAutoSaveResult(
                Succeeded: true,
                Saved: false,
                RequiresBarExit: false,
                SaveResult: null,
                SelectedEngineName: selectedEngineName,
                Notice: null);
        }

        try
        {
            var directory = MinutesPathResolver.ResolveDirectory(settings.MinutesFolderPath);
            var classification = MinutesLanguageResolver.Classify(
                settings.SourceLanguageHint,
                settings.TargetLanguage,
                rows);
            var saveResult = _autoSave(directory, classification, rows);
            var notice = BuildSaveNotice("회의록 자동 저장 완료", saveResult, selectedEngineName);
            return new MinutesAutoSaveResult(
                Succeeded: true,
                Saved: true,
                RequiresBarExit: false,
                SaveResult: saveResult,
                SelectedEngineName: selectedEngineName,
                Notice: notice);
        }
        catch (Exception ex) when (IsStorageOrPathException(ex))
        {
            return new MinutesAutoSaveResult(
                Succeeded: false,
                Saved: false,
                RequiresBarExit: isBarMode,
                SaveResult: null,
                SelectedEngineName: selectedEngineName,
                Notice: AutoSaveFailedNotice);
        }
    }

    /// <summary>수동 저장 시 TOCTOU 방지를 위해 확정된 스냅샷·분류·대상 경로·기존 파일 목록을 계산한다.</summary>
    public ManualSavePlan ResolveManualSaveTargets(string selectedFilePath, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (rows, selectedEngineName) = GetActiveRows(settings.EngineId);
        if (!HasSubstantiveContent(rows))
        {
            return EmptyManualSavePlan(selectedEngineName, EmptySaveNotice);
        }

        try
        {
            var entries = MinutesTextStorage.ToEntries(rows);
            var classification = ResolveClassification(settings, rows);
            var (primaryPath, secondaryPath) = MinutesPathResolver.ResolveTargetPaths(selectedFilePath, classification);
            var existingPaths = CollectExistingPaths(primaryPath, secondaryPath);
            return new ManualSavePlan(
                HasContent: true,
                Entries: entries,
                Classification: classification,
                PrimaryPath: primaryPath,
                SecondaryPath: secondaryPath,
                ExistingPaths: existingPaths,
                SelectedEngineName: selectedEngineName,
                Notice: null);
        }
        catch (Exception ex) when (IsStorageOrPathException(ex))
        {
            return EmptyManualSavePlan(selectedEngineName, SaveFailedNotice);
        }
    }

    /// <summary>확정된 수동 저장 계획(스냅샷·분류·경로) 그대로 지정 경로(이중언어 시 2파일)에 원자 저장한다.</summary>
    public MinutesOperationResult SaveManual(ManualSavePlan plan, DateTimeOffset? savedAt = null)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (!plan.HasContent
            || plan.Entries.Count == 0
            || plan.Classification is null
            || string.IsNullOrWhiteSpace(plan.PrimaryPath))
        {
            return new MinutesOperationResult(
                Succeeded: false,
                PrimaryPath: null,
                SecondaryPath: null,
                SelectedEngineName: plan.SelectedEngineName,
                Notice: string.IsNullOrEmpty(plan.Notice) ? EmptySaveNotice : plan.Notice);
        }

        try
        {
            var saveResult = _customManualSave is not null
                ? _customManualSave(plan.PrimaryPath, plan.SecondaryPath, plan.Classification, ToSnapshotRows(plan.Entries))
                : MinutesTextStorage.SaveToPaths(plan.PrimaryPath, plan.SecondaryPath, plan.Classification, plan.Entries, savedAt);
            return new MinutesOperationResult(
                Succeeded: true,
                PrimaryPath: saveResult.PrimaryPath,
                SecondaryPath: saveResult.SecondaryPath,
                SelectedEngineName: plan.SelectedEngineName,
                Notice: BuildSaveNotice("회의록 저장 완료", saveResult, plan.SelectedEngineName));
        }
        catch (Exception ex) when (IsStorageOrPathException(ex))
        {
            return new MinutesOperationResult(
                Succeeded: false,
                PrimaryPath: null,
                SecondaryPath: null,
                SelectedEngineName: plan.SelectedEngineName,
                Notice: SaveFailedNotice);
        }
    }

    /// <summary>화면 전체 활성 행을 지정 경로(이중언어 시 2파일)에 수동 저장한다.</summary>
    public MinutesOperationResult SaveManual(string selectedFilePath, AppSettings settings)
    {
        var plan = ResolveManualSaveTargets(selectedFilePath, settings);
        return SaveManual(plan);
    }

    /// <summary>저장된 회의록 TXT(및 쌍 파일)를 연다. 통역 또는 정지 대기 중이면 차단한다.</summary>
    public MinutesOpenResult OpenMinutes(string filePath, bool isBusy)
    {
        if (isBusy)
        {
            return new MinutesOpenResult(
                Succeeded: false,
                LoadResult: null,
                Notice: OpenBlockedWhileRunningNotice);
        }

        if (!MinutesTextStorage.TryLoad(filePath, out var loadResult, out var errorMessage) || loadResult is null)
        {
            return new MinutesOpenResult(
                Succeeded: false,
                LoadResult: null,
                Notice: errorMessage ?? MinutesTextStorage.UnreadableFormatMessage);
        }

        IsViewingLoadedMinutes = true;
        LoadedClassification = loadResult.Classification;
        SessionRowStartIndex = 0;
        _leftRowStartIndex = 0;
        _rightRowStartIndex = 0;

        var notice = loadResult.SecondaryPath is not null
            ? $"회의록 쌍 열람 ({loadResult.Segments.Count}건): {Path.GetFileName(loadResult.PrimaryPath)} + {Path.GetFileName(loadResult.SecondaryPath)}"
            : $"회의록 단독 열람 ({loadResult.Segments.Count}건): {Path.GetFileName(loadResult.PrimaryPath)}";

        return new MinutesOpenResult(
            Succeeded: true,
            LoadResult: loadResult,
            Notice: notice);
    }

    /// <summary>화면 전체 활성 행을 .xlsx 파일로 내보낸다.</summary>
    public MinutesOperationResult ExportExcel(string filePath, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (rows, selectedEngineName) = GetActiveRows(settings.EngineId);
        if (!HasSubstantiveContent(rows))
        {
            return new MinutesOperationResult(
                Succeeded: false,
                PrimaryPath: null,
                SecondaryPath: null,
                SelectedEngineName: selectedEngineName,
                Notice: EmptyExportNotice);
        }

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var classification = ResolveClassification(settings, rows);
            _exportExcel(fullPath, classification, rows);

            var engineTag = FormatEngineTag(selectedEngineName);
            return new MinutesOperationResult(
                Succeeded: true,
                PrimaryPath: fullPath,
                SecondaryPath: null,
                SelectedEngineName: selectedEngineName,
                Notice: $"엑셀 내보내기 완료{engineTag}: {fullPath}");
        }
        catch (Exception ex) when (IsStorageOrPathException(ex))
        {
            return new MinutesOperationResult(
                Succeeded: false,
                PrimaryPath: null,
                SecondaryPath: null,
                SelectedEngineName: selectedEngineName,
                Notice: ExcelFailedNotice);
        }
    }

    private (IReadOnlyList<CaptionRow> Rows, string? SelectedEngineName) SelectSessionRowsForAutoSave(string? engineId)
    {
        if (IsViewingLoadedMinutes || !string.Equals(engineId, EngineIds.Compare, StringComparison.Ordinal))
        {
            return (SliceRows(_store.Rows, SessionRowStartIndex), null);
        }

        var leftSlice = SliceRows(_router.Left.Rows, _leftRowStartIndex);
        var rightSlice = SliceRows(_router.Right.Rows, _rightRowStartIndex);
        return SelectCompareRows(leftSlice, _router.LeftName, rightSlice, _router.RightName);
    }

    private static (IReadOnlyList<CaptionRow> Rows, string? SelectedEngineName) SelectCompareRows(
        IReadOnlyList<CaptionRow> leftRows,
        string? leftName,
        IReadOnlyList<CaptionRow> rightRows,
        string? rightName)
    {
        var leftCount = CountSubstantiveRows(leftRows);
        var rightCount = CountSubstantiveRows(rightRows);

        if (leftCount == 0 && rightCount == 0)
        {
            return (Array.Empty<CaptionRow>(), null);
        }

        if (rightCount > leftCount)
        {
            return (rightRows, rightName);
        }

        return (leftRows, leftName);
    }

    private static IReadOnlyList<CaptionRow> SliceRows(IReadOnlyList<CaptionRow> rows, int startIndex)
    {
        if (startIndex <= 0)
        {
            return rows;
        }

        if (startIndex >= rows.Count)
        {
            return Array.Empty<CaptionRow>();
        }

        var slice = new List<CaptionRow>(rows.Count - startIndex);
        for (var i = startIndex; i < rows.Count; i++)
        {
            slice.Add(rows[i]);
        }

        return slice;
    }

    private static bool HasSubstantiveContent(IReadOnlyList<CaptionRow> rows) => CountSubstantiveRows(rows) > 0;

    private static int CountSubstantiveRows(IReadOnlyList<CaptionRow> rows)
    {
        var count = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            if (HasSubstantiveRow(rows[i]))
            {
                count++;
            }
        }

        return count;
    }

    private static bool HasSubstantiveRow(CaptionRow row) =>
        !string.IsNullOrWhiteSpace(row.SourceText)
        || (row.TranslationState is TranslationState.Partial or TranslationState.Final
            && !string.IsNullOrWhiteSpace(row.TargetText));

    private static string BuildSaveNotice(string prefix, MinutesSaveResult saveResult, string? selectedEngineName)
    {
        var engineTag = FormatEngineTag(selectedEngineName);
        return saveResult.SecondaryPath is { Length: > 0 } secondary
            ? $"{prefix}{engineTag}: {saveResult.PrimaryPath}, {Path.GetFileName(secondary)}"
            : $"{prefix}{engineTag}: {saveResult.PrimaryPath}";
    }

    private static string FormatEngineTag(string? selectedEngineName) =>
        string.IsNullOrWhiteSpace(selectedEngineName) ? string.Empty : $" (기준: {selectedEngineName})";

    private static ManualSavePlan EmptyManualSavePlan(string? selectedEngineName, string notice) =>
        new(
            HasContent: false,
            Entries: Array.Empty<MinutesEntry>(),
            Classification: null,
            PrimaryPath: null,
            SecondaryPath: null,
            ExistingPaths: Array.Empty<string>(),
            SelectedEngineName: selectedEngineName,
            Notice: notice);

    private static IReadOnlyList<string> CollectExistingPaths(string primaryPath, string? secondaryPath)
    {
        var existing = new List<string>(2);
        if (File.Exists(primaryPath))
        {
            existing.Add(primaryPath);
        }

        if (!string.IsNullOrEmpty(secondaryPath)
            && !string.Equals(secondaryPath, primaryPath, StringComparison.OrdinalIgnoreCase)
            && File.Exists(secondaryPath))
        {
            existing.Add(secondaryPath);
        }

        return existing;
    }

    private static IReadOnlyList<CaptionRow> ToSnapshotRows(IReadOnlyList<MinutesEntry> entries)
    {
        var rows = new List<CaptionRow>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var hasTarget = !string.IsNullOrWhiteSpace(entry.TargetText);
            rows.Add(new CaptionRow(new CaptionSegment
            {
                SentenceId = $"M-{i + 1:D4}",
                SourceText = entry.SourceText,
                SourceState = CaptionState.Final,
                TargetText = hasTarget ? entry.TargetText : null,
                TranslationState = hasTarget ? TranslationState.Final : TranslationState.NotProvided,
                UpdatedAt = entry.Timestamp ?? DateTimeOffset.Now,
            }));
        }

        return rows;
    }

    private static bool IsStorageOrPathException(Exception ex) =>
        ex is IOException
            or UnauthorizedAccessException
            or SecurityException
            or ArgumentException
            or InvalidOperationException
            or NotSupportedException
            or PathTooLongException;
}
