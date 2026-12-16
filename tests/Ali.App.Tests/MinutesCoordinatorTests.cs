using System.IO;
using System.IO.Compression;
using System.Security;
using System.Xml.Linq;
using Ali.App.Minutes;
using Ali.Core.Captions;
using Ali.Core.Engines;
using Ali.Core.Minutes;
using Ali.Core.Settings;

namespace Ali.App.Tests;

public sealed class MinutesCoordinatorTests : IDisposable
{
    private readonly string _tempDir;

    public MinutesCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ali-minutes-coord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // best-effort temp cleanup
        }
    }

    [Fact]
    public void AutoFollowTracker_Pause_DisablesFollowingAndPreventsAutoScrollOnGrowth()
    {
        var tracker = new AutoFollowTracker();
        Assert.True(tracker.IsFollowing);

        tracker.Pause();
        Assert.False(tracker.IsFollowing);

        // 열람 모드에서 항목이 늘어나도 Pause 상태면 맨 아래로 따라가지 않는다.
        var shouldScrollToEnd = tracker.OnScrollChanged(
            verticalOffset: 0,
            verticalChange: 0,
            scrollableHeight: 400,
            extentHeightChange: 400,
            viewportHeightChange: 0);
        Assert.False(shouldScrollToEnd);
        Assert.False(tracker.IsFollowing);

        tracker.Resume();
        Assert.True(tracker.IsFollowing);
    }

    [Fact]
    public void EndLiveSessionAutoSave_SkipsEmptyAndWhitespaceOnlySessions()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "empty-session");
        var settings = new AppSettings { EngineId = EngineIds.Fake, SourceLanguageHint = "ko", MinutesFolderPath = folder };

        coordinator.BeginLiveSession(0);
        var emptyResult = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(emptyResult.Succeeded);
        Assert.False(emptyResult.Saved);
        Assert.False(Directory.Exists(folder));

        coordinator.BeginLiveSession(0);
        store.Apply(CaptionUpdate.Upsert(MakeSegment("S-1", "   \t  ", sourceLanguage: "ko")));
        var whitespaceResult = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(whitespaceResult.Succeeded);
        Assert.False(whitespaceResult.Saved);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void EndLiveSessionAutoSave_BlocksDuplicateSaveForSameSession()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "dedup");
        var settings = new AppSettings { EngineId = EngineIds.Fake, SourceLanguageHint = "ko", MinutesFolderPath = folder };

        coordinator.BeginLiveSession(0);
        store.Apply(CaptionUpdate.Upsert(MakeSegment("S-1", "안녕하세요", sourceLanguage: "ko")));

        var first = coordinator.EndLiveSessionAutoSave(settings);
        var second = coordinator.EndLiveSessionAutoSave(settings);

        Assert.True(first.Succeeded);
        Assert.True(first.Saved);
        Assert.NotNull(first.SaveResult);
        Assert.True(File.Exists(first.SaveResult!.PrimaryPath));

        Assert.True(second.Succeeded);
        Assert.False(second.Saved);
        Assert.Null(second.SaveResult);
        Assert.Single(Directory.GetFiles(folder, "*.txt"));
    }

    [Fact]
    public void EndLiveSessionAutoSave_AccumulatesAcrossEngineRestartsAndSlicesSubsequentSessions()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "multi-session");
        var settings = new AppSettings { EngineId = EngineIds.Fake, SourceLanguageHint = "en", TargetLanguage = "ko", MinutesFolderPath = folder };

        // 세션 1: 언어/장치 재시작(RestartEngineAsync는 세션을 종료하지 않음) 전후 발화가 1회로 저장된다.
        coordinator.BeginLiveSession(store.Rows.Count);
        store.Apply(CaptionUpdate.Upsert(MakeSegment("S-1", "First line", targetText: "첫 문장", sourceLanguage: "en")));
        store.FinalizeOpenRows(); // EngineStopped 시뮬레이션
        store.Apply(CaptionUpdate.Upsert(MakeSegment("S-2", "After restart", targetText: "재시작 후", sourceLanguage: "en")));

        var firstSave = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(firstSave.Saved);
        var firstContent = File.ReadAllText(firstSave.SaveResult!.PrimaryPath);
        Assert.Contains("First line", firstContent);
        Assert.Contains("After restart", firstContent);

        // 세션 2: 새 발화가 없으면 직전 세션 행을 재저장하지 않는다.
        coordinator.BeginLiveSession(store.Rows.Count);
        var secondSave = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(secondSave.Succeeded);
        Assert.False(secondSave.Saved);

        // 세션 3: 새 발화 1건이 추가되면 직전 세션 행을 제외하고 새 행만 저장한다.
        coordinator.BeginLiveSession(store.Rows.Count);
        store.Apply(CaptionUpdate.Upsert(MakeSegment("S-3", "Third session only", targetText: "세번째 세션만", sourceLanguage: "en")));
        var thirdSave = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(thirdSave.Saved);
        var thirdContent = File.ReadAllText(thirdSave.SaveResult!.PrimaryPath);
        Assert.DoesNotContain("First line", thirdContent);
        Assert.DoesNotContain("After restart", thirdContent);
        Assert.Contains("Third session only", thirdContent);
    }

    [Fact]
    public void DiscardSession_PreventsAutoSaveAfterFailedStart()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "failed-start");
        var settings = new AppSettings { EngineId = EngineIds.Fake, SourceLanguageHint = "ko", MinutesFolderPath = folder };

        store.Apply(CaptionUpdate.Upsert(MakeSegment("S-1", "기존 행", sourceLanguage: "ko")));
        var sessionId = coordinator.BeginLiveSession(0);
        coordinator.DiscardSession(sessionId);

        var shutdownSave = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(shutdownSave.Succeeded);
        Assert.False(shutdownSave.Saved);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void LoadedView_PreservesContentOnPreflightFailure_AndSeparatesWhenLiveSessionStarts()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "loaded-separation");
        Directory.CreateDirectory(folder);

        var saved = MinutesTextStorage.Save(
            folder,
            new MinutesLanguageClassification(IsForeign: true, "en", "ko"),
            [new MinutesEntry(1, new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.FromHours(9)), "Loaded hello", "불러온 안녕")]);

        var open = coordinator.OpenMinutes(saved.PrimaryPath, isBusy: false);
        Assert.True(open.Succeeded);
        store.ReplaceAll(open.LoadResult!.Segments);

        // 프리플라이트 실패 시 열람 상태와 화면 행이 그대로 보존된다.
        var preflight = EnginePreflight.Evaluate(EngineIds.Soniox, () => false, null, _ => false);
        Assert.False(preflight.CanStart);
        Assert.True(coordinator.IsViewingLoadedMinutes);
        Assert.Single(store.Rows);
        Assert.Equal("Loaded hello", store.Rows[0].SourceText);

        // 실제 시작 시 열람 화면을 비우고 SessionRowStartIndex=0으로 새 세션을 시작한다.
        store.Clear();
        router.Clear();
        coordinator.ExitLoadedView();
        coordinator.BeginLiveSession(store.Rows.Count);

        Assert.False(coordinator.IsViewingLoadedMinutes);
        Assert.Null(coordinator.LoadedClassification);
        Assert.Equal(0, coordinator.SessionRowStartIndex);

        store.Apply(CaptionUpdate.Upsert(MakeSegment("L-1", "New live", targetText: "새 실시간", sourceLanguage: "en")));
        var autoResult = coordinator.EndLiveSessionAutoSave(
            new AppSettings { EngineId = EngineIds.Fake, SourceLanguageHint = "en", TargetLanguage = "ko", MinutesFolderPath = folder });
        Assert.True(autoResult.Saved);
        var savedText = File.ReadAllText(autoResult.SaveResult!.PrimaryPath);
        Assert.DoesNotContain("Loaded hello", savedText);
        Assert.Contains("New live", savedText);
    }

    [Fact]
    public void LoadedView_PreservesLoadedClassification_EvenWhenCurrentSourceHintIsKorean()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var sourceDir = Path.Combine(_tempDir, "loaded-src");
        var exportDir = Path.Combine(_tempDir, "loaded-out");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(exportDir);

        var initialSave = MinutesTextStorage.Save(
            sourceDir,
            new MinutesLanguageClassification(IsForeign: true, "en", "ko"),
            [
                new MinutesEntry(1, new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.FromHours(9)), "Hello team", "안녕하세요 팀"),
            ],
            prefix: "sample");

        var open = coordinator.OpenMinutes(initialSave.PrimaryPath, isBusy: false);
        Assert.True(open.Succeeded);
        store.ReplaceAll(open.LoadResult!.Segments);

        // 현재 설정 원문 힌트가 "ko"이고 비교 엔진이 선택되어 있어도 열람 분류(en->ko)와 _store를 유지해야 한다.
        var settings = new AppSettings
        {
            EngineId = EngineIds.Compare,
            SourceLanguageHint = "ko",
            TargetLanguage = "ko",
        };
        router.SetEngines("Whisper", "Soniox");
        router.Apply(CaptionUpdate.Upsert(MakeSegment("R-1", "Ignored router row", engineName: "Whisper")));

        var manualPath = Path.Combine(exportDir, "re_saved.txt");
        var manualSave = coordinator.SaveManual(manualPath, settings);
        Assert.True(manualSave.Succeeded);
        Assert.NotNull(manualSave.SecondaryPath);
        Assert.EndsWith("_en.txt", manualSave.PrimaryPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("_ko.txt", manualSave.SecondaryPath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("안녕하세요 팀", File.ReadAllText(manualSave.SecondaryPath!));

        var xlsxPath = Path.Combine(exportDir, "re_exported.xlsx");
        var excelResult = coordinator.ExportExcel(xlsxPath, settings);
        Assert.True(excelResult.Succeeded);

        using var zip = ZipFile.OpenRead(xlsxPath);
        using var sheetStream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var doc = XDocument.Load(sheetStream);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var cellValues = doc.Descendants(ns + "t").Select(t => t.Value).ToList();
        Assert.Contains("원문 (en)", cellValues);
        Assert.Contains("번역 (ko)", cellValues);
        Assert.Contains("Hello team", cellValues);
        Assert.Contains("안녕하세요 팀", cellValues);
        Assert.DoesNotContain("Ignored router row", cellValues);
    }

    [Fact]
    public void CompareMode_SelectsNonEmptyMajoritySide_TieGoesToLeft()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        router.SetEngines("Whisper", "Soniox");
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "compare");
        var settings = new AppSettings { EngineId = EngineIds.Compare, SourceLanguageHint = "en", TargetLanguage = "ko", MinutesFolderPath = folder };

        // 0) 양쪽 모두 비어 있으면 빈 목록/미저장 처리
        Assert.False(coordinator.HasActiveContent(settings));
        coordinator.BeginLiveSession(0);
        var bothEmptyAuto = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(bothEmptyAuto.Succeeded);
        Assert.False(bothEmptyAuto.Saved);
        var bothEmptyManual = coordinator.SaveManual(Path.Combine(folder, "empty_compare.txt"), settings);
        Assert.False(bothEmptyManual.Succeeded);
        Assert.Equal(MinutesUiCoordinator.EmptySaveNotice, bothEmptyManual.Notice);

        // 1) Right가 더 많으면 Right 선택 + 엔진명 안내
        coordinator.BeginLiveSession(0);
        router.Apply(CaptionUpdate.Upsert(
            MakeSegment("W-1", "Left one", engineName: "Whisper"),
            MakeSegment("S-1", "Right one", targetText: "오른쪽 1", engineName: "Soniox"),
            MakeSegment("S-2", "Right two", targetText: "오른쪽 2", engineName: "Soniox")));

        var rightWin = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(rightWin.Saved);
        Assert.Equal("Soniox", rightWin.SelectedEngineName);
        Assert.Contains("Soniox", rightWin.Notice);
        Assert.Contains("Right two", File.ReadAllText(rightWin.SaveResult!.PrimaryPath));

        // 2) 다음 세션에서 동률(각 1건 신규)이면 Left 우선 선택
        coordinator.BeginLiveSession(2);
        router.Apply(CaptionUpdate.Upsert(
            MakeSegment("W-2", "Left new tie", engineName: "Whisper"),
            MakeSegment("S-3", "Right new tie", targetText: "오른쪽 동률", engineName: "Soniox")));

        var tieResult = coordinator.EndLiveSessionAutoSave(settings);
        Assert.True(tieResult.Saved);
        Assert.Equal("Whisper", tieResult.SelectedEngineName);
        Assert.Contains("Whisper", tieResult.Notice);
        var tieContent = File.ReadAllText(tieResult.SaveResult!.PrimaryPath);
        Assert.Contains("Left new tie", tieContent);
        Assert.DoesNotContain("Left one", tieContent);
    }

    [Fact]
    public void OpenMinutes_BlocksWhileBusy_AndDistinguishesPairedVsStandalone()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "open-modes");
        Directory.CreateDirectory(folder);

        var paired = MinutesTextStorage.Save(
            folder,
            new MinutesLanguageClassification(IsForeign: true, "en", "ko"),
            [new MinutesEntry(1, new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.FromHours(9)), "Hi", "안녕")],
            prefix: "pair_case");

        var koreanOnly = MinutesTextStorage.Save(
            folder,
            new MinutesLanguageClassification(IsForeign: false, "ko", "ko"),
            [new MinutesEntry(1, new DateTimeOffset(2026, 12, 16, 9, 5, 0, TimeSpan.FromHours(9)), "단독 문장", null)],
            prefix: "ko_case");

        // 통역/정지 중에는 열기 차단
        var blocked = coordinator.OpenMinutes(paired.PrimaryPath, isBusy: true);
        Assert.False(blocked.Succeeded);
        Assert.Equal(MinutesUiCoordinator.OpenBlockedWhileRunningNotice, blocked.Notice);
        Assert.False(coordinator.IsViewingLoadedMinutes);

        // 쌍 열람 안내
        var openPaired = coordinator.OpenMinutes(paired.PrimaryPath, isBusy: false);
        Assert.True(openPaired.Succeeded);
        Assert.Contains("쌍 열람", openPaired.Notice);
        Assert.True(coordinator.IsViewingLoadedMinutes);

        // 단독 열람 안내
        var openStandalone = coordinator.OpenMinutes(koreanOnly.PrimaryPath, isBusy: false);
        Assert.True(openStandalone.Succeeded);
        Assert.Contains("단독 열람", openStandalone.Notice);

        // 깨진 파일 시 기존 열람 상태를 망가뜨리지 않음
        var badPath = Path.Combine(folder, "bad.txt");
        File.WriteAllText(badPath, "not a minutes format");
        var openBad = coordinator.OpenMinutes(badPath, isBusy: false);
        Assert.False(openBad.Succeeded);
        Assert.Equal(MinutesTextStorage.UnreadableFormatMessage, openBad.Notice);
        Assert.True(coordinator.IsViewingLoadedMinutes);
    }

    [Fact]
    public void ResolveManualSaveTargets_ComputesOneOrTwoNormalizedPathsForOverwriteChecks()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "manual-targets");
        Directory.CreateDirectory(folder);

        // 빈 화면 안내
        var emptyTargets = coordinator.ResolveManualSaveTargets(Path.Combine(folder, "a.txt"), new AppSettings());
        Assert.False(emptyTargets.HasContent);
        Assert.Empty(emptyTargets.Entries);
        Assert.Empty(emptyTargets.ExistingPaths);
        Assert.Equal(MinutesUiCoordinator.EmptySaveNotice, emptyTargets.Notice);

        // 이중언어(2파일) + 기존 _ko.txt 충돌 감지 확인
        store.Apply(CaptionUpdate.Upsert(MakeSegment("M-1", "Check target", targetText: "대상 확인", sourceLanguage: "en")));
        var existingKo = Path.Combine(folder, "meeting_ko.txt");
        File.WriteAllText(existingKo, "existing");

        var bilingualTargets = coordinator.ResolveManualSaveTargets(
            Path.Combine(folder, "meeting.txt"),
            new AppSettings { SourceLanguageHint = "en", TargetLanguage = "ko" });

        Assert.True(bilingualTargets.HasContent);
        Assert.Single(bilingualTargets.Entries);
        Assert.Equal(Path.Combine(folder, "meeting_en.txt"), bilingualTargets.PrimaryPath);
        Assert.Equal(existingKo, bilingualTargets.SecondaryPath);
        Assert.Equal([existingKo], bilingualTargets.ExistingPaths);

        // 한국어 단독(1파일)
        store.Clear();
        store.Apply(CaptionUpdate.Upsert(MakeSegment("M-2", "한국어 회의록", sourceLanguage: "ko")));
        var koreanTargets = coordinator.ResolveManualSaveTargets(
            Path.Combine(folder, "kor.txt"),
            new AppSettings { SourceLanguageHint = "ko", TargetLanguage = "ko" });

        Assert.True(koreanTargets.HasContent);
        Assert.Single(koreanTargets.Entries);
        Assert.Equal(Path.Combine(folder, "kor_ko.txt"), koreanTargets.PrimaryPath);
        Assert.Null(koreanTargets.SecondaryPath);
        Assert.Empty(koreanTargets.ExistingPaths);
    }

    [Fact]
    public void SaveManual_UsesPlanSnapshotAndPaths_PreventsToctouOverwriteOnLiveUpdates()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "manual-toctou");
        Directory.CreateDirectory(folder);

        // 기존에 전혀 다른 회의의 _en.txt 파일이 있고, 저장 계획 시점에는 한국어 단독(1파일) 상태이다.
        var untouchedEnPath = Path.Combine(folder, "meeting_en.txt");
        File.WriteAllText(untouchedEnPath, "UNCONFIRMED_SECOND_FILE_MUST_NOT_CHANGE");

        store.Apply(CaptionUpdate.Upsert(MakeSegment("K-1", "한국어 회의 발화", sourceLanguage: "ko")));
        var settings = new AppSettings { SourceLanguageHint = "", TargetLanguage = "ko" };

        var plan = coordinator.ResolveManualSaveTargets(Path.Combine(folder, "meeting.txt"), settings);
        Assert.True(plan.HasContent);
        Assert.NotNull(plan.Classification);
        Assert.False(plan.Classification!.IsForeign);
        Assert.Equal(Path.Combine(folder, "meeting_ko.txt"), plan.PrimaryPath);
        Assert.Null(plan.SecondaryPath);
        Assert.Empty(plan.ExistingPaths);

        // 확인 대화상자가 열려 있는 동안 실시간 외국어 번역 행이 도착·기존 행이 변경되어도 plan은 변하지 않는다.
        store.Apply(CaptionUpdate.Upsert(MakeSegment("K-1", "Mutated live source", targetText: "바뀐 번역", sourceLanguage: "en")));
        store.Apply(CaptionUpdate.Upsert(MakeSegment("E-2", "Foreign arrival during modal", targetText: "모달 중 도착한 번역", sourceLanguage: "en")));

        var savedAt = new DateTimeOffset(2026, 12, 16, 14, 30, 0, TimeSpan.FromHours(9));
        var result = coordinator.SaveManual(plan, savedAt);

        Assert.True(result.Succeeded);
        Assert.Equal(Path.Combine(folder, "meeting_ko.txt"), result.PrimaryPath);
        Assert.Null(result.SecondaryPath);
        Assert.Equal("UNCONFIRMED_SECOND_FILE_MUST_NOT_CHANGE", File.ReadAllText(untouchedEnPath));

        var savedKoText = File.ReadAllText(result.PrimaryPath!);
        Assert.Contains("2026-12-16 14:30:00", savedKoText);
        Assert.Contains("한국어 회의 발화", savedKoText);
        Assert.DoesNotContain("Mutated live source", savedKoText);
        Assert.DoesNotContain("Foreign arrival during modal", savedKoText);
        Assert.DoesNotContain("모달 중 도착한 번역", savedKoText);
    }

    [Fact]
    public void ShouldOverwriteManualSave_SkipsPromptWhenNoExistingFiles_AndPromptsWithAllFilenamesWhenExisting()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var coordinator = new MinutesUiCoordinator(store, router);
        var folder = Path.Combine(_tempDir, "overwrite-prompt");
        Directory.CreateDirectory(folder);

        store.Apply(CaptionUpdate.Upsert(MakeSegment("O-1", "Hello", targetText: "안녕", sourceLanguage: "en")));
        var settings = new AppSettings { SourceLanguageHint = "en", TargetLanguage = "ko" };

        // 기존 파일 0건: 프롬프트 미호출 및 true 반환
        var noCollisionPlan = coordinator.ResolveManualSaveTargets(Path.Combine(folder, "fresh.txt"), settings);
        var promptCalled = false;
        var proceedFresh = MainWindow.ShouldOverwriteManualSave(noCollisionPlan, _ =>
        {
            promptCalled = true;
            return false;
        });
        Assert.True(proceedFresh);
        Assert.False(promptCalled);

        // 기존 파일 2건: 두 파일명이 모두 프롬프트에 포함되어 거절 시 false, 승인 시 true
        File.WriteAllText(Path.Combine(folder, "pair_en.txt"), "old en");
        File.WriteAllText(Path.Combine(folder, "pair_ko.txt"), "old ko");
        var collisionPlan = coordinator.ResolveManualSaveTargets(Path.Combine(folder, "pair.txt"), settings);
        Assert.Equal(2, collisionPlan.ExistingPaths.Count);

        string? capturedDeclineMessage = null;
        var declined = MainWindow.ShouldOverwriteManualSave(collisionPlan, msg =>
        {
            capturedDeclineMessage = msg;
            return false;
        });
        Assert.False(declined);
        Assert.NotNull(capturedDeclineMessage);
        Assert.Contains("pair_en.txt", capturedDeclineMessage);
        Assert.Contains("pair_ko.txt", capturedDeclineMessage);

        string? capturedAcceptMessage = null;
        var accepted = MainWindow.ShouldOverwriteManualSave(collisionPlan, msg =>
        {
            capturedAcceptMessage = msg;
            return true;
        });
        Assert.True(accepted);
        Assert.NotNull(capturedAcceptMessage);
        Assert.Contains("pair_en.txt", capturedAcceptMessage);
        Assert.Contains("pair_ko.txt", capturedAcceptMessage);
    }

    [Fact]
    public void ComputeControlStates_LocksControlsDuringStopPending_AndEnforcesRunningAndLoadedRules()
    {
        var stopPending = MainWindow.ComputeControlStates(
            isRunning: true,
            startPending: false,
            stopPending: true,
            isEngineBusy: true,
            isViewingLoadedMinutes: false,
            isCompareEngine: false);
        Assert.False(stopPending.OpenMinutesEnabled);
        Assert.False(stopPending.SaveMinutesEnabled);
        Assert.False(stopPending.ExportExcelEnabled);
        Assert.False(stopPending.StartStopEnabled);
        Assert.False(stopPending.BarStartStopEnabled);
        Assert.False(stopPending.EngineComboEnabled);

        var running = MainWindow.ComputeControlStates(
            isRunning: true,
            startPending: false,
            stopPending: false,
            isEngineBusy: false,
            isViewingLoadedMinutes: false,
            isCompareEngine: false);
        Assert.False(running.OpenMinutesEnabled);
        Assert.False(running.EngineComboEnabled);
        Assert.True(running.StartStopEnabled);
        Assert.True(running.SaveMinutesEnabled);
        Assert.True(running.ExportExcelEnabled);
        Assert.True(running.BarModeEnabled);
        Assert.Equal("통역 중지", running.StartStopText);

        var viewingLoaded = MainWindow.ComputeControlStates(
            isRunning: false,
            startPending: false,
            stopPending: false,
            isEngineBusy: false,
            isViewingLoadedMinutes: true,
            isCompareEngine: false);
        Assert.False(viewingLoaded.BarModeEnabled);
        Assert.True(viewingLoaded.OpenMinutesEnabled);
        Assert.True(viewingLoaded.SaveMinutesEnabled);
        Assert.True(viewingLoaded.ExportExcelEnabled);
        Assert.True(viewingLoaded.StartStopEnabled);
        Assert.True(viewingLoaded.EngineComboEnabled);
        Assert.Equal("통역 시작", viewingLoaded.StartStopText);

        var compareIdle = MainWindow.ComputeControlStates(
            isRunning: false,
            startPending: false,
            stopPending: false,
            isEngineBusy: false,
            isViewingLoadedMinutes: false,
            isCompareEngine: true);
        Assert.False(compareIdle.BarModeEnabled);
    }

    [Fact]
    public void ShouldShowLatestButton_And_ShouldExitBarMode_EnforceScrollableAndFailureGuards()
    {
        // 짧은 열람 파일(_scrollViewer == null 또는 ScrollableHeight <= 0)에서는 LatestButton을 노출하지 않는다.
        Assert.False(MainWindow.ShouldShowLatestButton(isCompareView: false, isFollowing: false, scrollableHeight: null));
        Assert.False(MainWindow.ShouldShowLatestButton(isCompareView: false, isFollowing: false, scrollableHeight: 0));
        Assert.False(MainWindow.ShouldShowLatestButton(isCompareView: false, isFollowing: true, scrollableHeight: 150));
        Assert.True(MainWindow.ShouldShowLatestButton(isCompareView: false, isFollowing: false, scrollableHeight: 150));

        Assert.False(MainWindow.ShouldShowLatestButton(
            isCompareView: true,
            isFollowing: false,
            scrollableHeight: 0,
            isLeftFollowing: false,
            leftScrollableHeight: 0,
            isRightFollowing: false,
            rightScrollableHeight: null));
        Assert.True(MainWindow.ShouldShowLatestButton(
            isCompareView: true,
            isFollowing: true,
            scrollableHeight: 0,
            isLeftFollowing: true,
            leftScrollableHeight: 100,
            isRightFollowing: false,
            rightScrollableHeight: 50));

        var barFailure = new MinutesAutoSaveResult(false, false, RequiresBarExit: true, null, null, MinutesUiCoordinator.AutoSaveFailedNotice);
        var normalFailure = new MinutesAutoSaveResult(false, false, RequiresBarExit: false, null, null, MinutesUiCoordinator.AutoSaveFailedNotice);
        Assert.True(MainWindow.ShouldExitBarMode(barFailure, isBarMode: true));
        Assert.False(MainWindow.ShouldExitBarMode(barFailure, isBarMode: false));
        Assert.False(MainWindow.ShouldExitBarMode(normalFailure, isBarMode: true));
    }

    [Fact]
    public void EngineRestartWhileSessionActive_DoesNotAutoSave_AndActualStopSavesOnce()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        var autoSaveCalls = 0;
        var coordinator = new MinutesUiCoordinator(
            store,
            router,
            autoSaveFunc: (dir, classification, rows) =>
            {
                autoSaveCalls++;
                return MinutesTextStorage.Save(dir, classification, rows);
            });
        var folder = Path.Combine(_tempDir, "restart-single-save");
        var settings = new AppSettings { EngineId = EngineIds.Fake, SourceLanguageHint = "en", TargetLanguage = "ko", MinutesFolderPath = folder };

        coordinator.BeginLiveSession(store.Rows.Count);
        store.Apply(CaptionUpdate.Upsert(MakeSegment("R-1", "Before engine restart", targetText: "재시작 전", sourceLanguage: "en")));

        // RestartEngineAsync와 동일하게 엔진 중지 후 재시작(세션 유지 중)에는 자동 저장을 호출하지 않는다.
        store.FinalizeOpenRows();
        store.Apply(CaptionUpdate.Upsert(MakeSegment("R-2", "After engine restart", targetText: "재시작 후", sourceLanguage: "en")));
        Assert.Equal(0, autoSaveCalls);

        // 실제 세션 중지 시에만 1회 저장된다.
        store.FinalizeOpenRows();
        var stopSave = coordinator.EndLiveSessionAutoSave(settings);
        var redundantSave = coordinator.EndLiveSessionAutoSave(settings);

        Assert.Equal(1, autoSaveCalls);
        Assert.True(stopSave.Saved);
        Assert.False(redundantSave.Saved);
        var savedPrimary = File.ReadAllText(stopSave.SaveResult!.PrimaryPath);
        Assert.Contains("Before engine restart", savedPrimary);
        Assert.Contains("After engine restart", savedPrimary);
    }

    [Fact]
    public void SecurityException_IsIsolatedWithFixedNotices_AndBarModeRequestsExit()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        store.Apply(CaptionUpdate.Upsert(MakeSegment("SEC-1", "Security boundary", targetText: "보안 경계", sourceLanguage: "en")));

        var coordinator = new MinutesUiCoordinator(
            store,
            router,
            autoSaveFunc: (_, _, _) => throw new SecurityException("SECRET_AUTO_POLICY_LEAK"),
            manualSaveFunc: (_, _, _, _) => throw new SecurityException("SECRET_MANUAL_POLICY_LEAK"),
            excelExportAction: (_, _, _) => throw new SecurityException("SECRET_EXCEL_POLICY_LEAK"));

        coordinator.BeginLiveSession(0);
        var autoErr = coordinator.EndLiveSessionAutoSave(new AppSettings(), isBarMode: true);
        Assert.False(autoErr.Succeeded);
        Assert.False(autoErr.Saved);
        Assert.True(autoErr.RequiresBarExit);
        Assert.Equal(MinutesUiCoordinator.AutoSaveFailedNotice, autoErr.Notice);
        Assert.DoesNotContain("SECRET", autoErr.Notice);

        var plan = coordinator.ResolveManualSaveTargets(Path.Combine(_tempDir, "sec.txt"), new AppSettings());
        var manualErr = coordinator.SaveManual(plan);
        Assert.False(manualErr.Succeeded);
        Assert.Equal(MinutesUiCoordinator.SaveFailedNotice, manualErr.Notice);
        Assert.DoesNotContain("SECRET", manualErr.Notice);

        var excelErr = coordinator.ExportExcel(Path.Combine(_tempDir, "sec.xlsx"), new AppSettings());
        Assert.False(excelErr.Succeeded);
        Assert.Equal(MinutesUiCoordinator.ExcelFailedNotice, excelErr.Notice);
        Assert.DoesNotContain("SECRET", excelErr.Notice);
    }

    [Fact]
    public void FindPairAndLoad_EnforcesOversizedPartnerSkip_KoreanOnlySiblingRejection_AndStandaloneMarkerNormalization()
    {
        var folder = Path.Combine(_tempDir, "doc-boundaries");
        Directory.CreateDirectory(folder);

        // 1) 짝: 헤더가 KoreanOnly로 덮어쓰인 파일을 가리키면 페어링하지 않는다.
        var sourceFile = Path.Combine(folder, "session_en.txt");
        var overwrittenKoFile = Path.Combine(folder, "session_ko.txt");
        File.WriteAllText(
            sourceFile,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 09:00:00 | 구분: 원문 (en) | 짝: session_ko.txt\n[0001] [2026-12-16 09:00:00] Source line\n");
        File.WriteAllText(
            overwrittenKoFile,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 11:00:00 | 구분: 한국어 단독 (ko)\n[0001] [2026-12-16 11:00:00] 다른 회의 한국어\n");

        var pairAfterOverwrite = MinutesFileNaming.FindPair(sourceFile);
        Assert.Null(pairAfterOverwrite.RightPath);
        Assert.Equal(MinutesLoadKind.StandaloneText, pairAfterOverwrite.LoadKind);

        var coordinator = new MinutesUiCoordinator(new CaptionStore(), new CompareCaptionRouter());
        var openSourceOnly = coordinator.OpenMinutes(sourceFile, isBusy: false);
        Assert.True(openSourceOnly.Succeeded);
        Assert.Null(openSourceOnly.LoadResult!.SecondaryPath);
        Assert.Single(openSourceOnly.LoadResult.Segments);
        Assert.Equal("Source line", openSourceOnly.LoadResult.Segments[0].SourceText);
        Assert.Null(openSourceOnly.LoadResult.Segments[0].TargetText);

        // 2) 디렉터리 일반 후보 스캔에서는 50MB 초과 후보 파일을 건너뛰고,
        //    명시적 짝: 헤더가 50MB 초과 유효 파일을 가리키면 4KB 제한 헤더 파싱 후 Load에서 InvalidDataException으로 차단한다.
        var bigFolder = Path.Combine(_tempDir, "oversized-partner");
        Directory.CreateDirectory(bigFolder);
        var candEn = Path.Combine(bigFolder, "cand_en.txt");
        var oversizedCandJa = Path.Combine(bigFolder, "cand_ja.txt");
        File.WriteAllText(
            candEn,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 09:00:00 | 구분: 원문 (en)\n[0001] [2026-12-16 09:00:00] Hello\n");
        using (var fs = new FileStream(oversizedCandJa, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var headerBytes = System.Text.Encoding.UTF8.GetBytes(
                "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 09:00:00 | 구분: 번역 (ja)\n[0001] [2026-12-16 09:00:00] こんにちは\n");
            fs.Write(headerBytes, 0, headerBytes.Length);
            fs.SetLength(MinutesTextStorage.MaxFileSizeBytes + 1);
        }

        var candPair = MinutesFileNaming.FindPair(candEn);
        Assert.Null(candPair.RightPath);
        Assert.Equal(MinutesLoadKind.StandaloneText, candPair.LoadKind);

        var explicitEn = Path.Combine(bigFolder, "explicit_en.txt");
        var oversizedExplicitKo = Path.Combine(bigFolder, "explicit_ko.txt");
        File.WriteAllText(
            explicitEn,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 09:00:00 | 구분: 원문 (en) | 짝: explicit_ko.txt\n[0001] [2026-12-16 09:00:00] Hello\n");
        using (var fs = new FileStream(oversizedExplicitKo, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var headerBytes = System.Text.Encoding.UTF8.GetBytes(
                "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 09:00:00 | 구분: 번역 (ko) | 짝: explicit_en.txt\n[0001] [2026-12-16 09:00:00] 안녕하세요\n");
            fs.Write(headerBytes, 0, headerBytes.Length);
            fs.SetLength(MinutesTextStorage.MaxFileSizeBytes + 1);
        }

        Assert.Throws<InvalidDataException>(() => MinutesTextStorage.Load(explicitEn));

        // 개행 없는 50MB+ 파일도 최대 4KB 버퍼만 읽어 OOM 없이 헤더 없음으로 처리한다.
        var noNewlineEn = Path.Combine(bigFolder, "nonewline_en.txt");
        var oversizedNoNewlineKo = Path.Combine(bigFolder, "nonewline_ko.txt");
        File.WriteAllText(
            noNewlineEn,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 09:00:00 | 구분: 원문 (en) | 짝: nonewline_ko.txt\n[0001] [2026-12-16 09:00:00] Hello\n");
        using (var fs = new FileStream(oversizedNoNewlineKo, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var filler = new byte[8192];
            Array.Fill(filler, (byte)'A');
            fs.Write(filler, 0, filler.Length);
            fs.SetLength(MinutesTextStorage.MaxFileSizeBytes + 1);
        }

        var noNewlinePair = MinutesFileNaming.FindPair(noNewlineEn);
        Assert.Null(noNewlinePair.RightPath);
        Assert.Equal(MinutesLoadKind.StandaloneText, noNewlinePair.LoadKind);

        // 3) StandaloneText 경로에서도 (번역 없음) 마커를 빈 문자열로 정규화한다.
        var standalonePath = Path.Combine(folder, "orphan_ja.txt");
        File.WriteAllText(
            standalonePath,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 12:00:00 | 구분: 번역 (ja)\n[0001] [2026-12-16 12:00:00] " + MinutesTextStorage.MissingTranslationMarker + "\n[0002] [2026-12-16 12:00:01] 翻訳文\n");

        var standaloneLoaded = MinutesTextStorage.Load(standalonePath);
        Assert.Equal(2, standaloneLoaded.Segments.Count);
        Assert.Equal(string.Empty, standaloneLoaded.Segments[0].SourceText);
        Assert.Equal("翻訳文", standaloneLoaded.Segments[1].SourceText);
    }

    [Fact]
    public void StorageAndExcelFailures_AreIsolatedWithFixedNotices_AndBarModeRequestsExit()
    {
        var store = new CaptionStore();
        var router = new CompareCaptionRouter();
        store.Apply(CaptionUpdate.Upsert(MakeSegment("E-1", "Locked test", targetText: "잠금 테스트", sourceLanguage: "en")));

        // 1) BarMode에서 자동 저장 실패 시 RequiresBarExit == true 및 고정 문구 반환
        var fileAsFolder = Path.Combine(_tempDir, "not-a-directory");
        File.WriteAllText(fileAsFolder, "block");
        var realCoordinator = new MinutesUiCoordinator(store, router);
        realCoordinator.BeginLiveSession(0);

        var barAutoFailure = realCoordinator.EndLiveSessionAutoSave(
            new AppSettings { SourceLanguageHint = "en", TargetLanguage = "ko", MinutesFolderPath = fileAsFolder },
            isBarMode: true);

        Assert.False(barAutoFailure.Succeeded);
        Assert.False(barAutoFailure.Saved);
        Assert.True(barAutoFailure.RequiresBarExit);
        Assert.Equal(MinutesUiCoordinator.AutoSaveFailedNotice, barAutoFailure.Notice);

        // 2) 실제 Excel 파일 잠금(FileShare.None) 시 고정 오류 문구 반환
        var lockedXlsx = Path.Combine(_tempDir, "locked.xlsx");
        using (new FileStream(lockedXlsx, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var excelFailure = realCoordinator.ExportExcel(
                lockedXlsx,
                new AppSettings { SourceLanguageHint = "en", TargetLanguage = "ko" });

            Assert.False(excelFailure.Succeeded);
            Assert.Equal(MinutesUiCoordinator.ExcelFailedNotice, excelFailure.Notice);
        }

        // 3) UnauthorizedAccessException 예외 원문(민감 경로 등)이 안내 문구에 노출되지 않는지 확인
        var throwingCoordinator = new MinutesUiCoordinator(
            store,
            router,
            autoSaveFunc: (_, _, _) => throw new UnauthorizedAccessException("SECRET_TOKEN_PATH_LEAK"),
            manualSaveFunc: (_, _, _, _) => throw new IOException("SECRET_DISK_DETAIL"),
            excelExportAction: (_, _, _) => throw new UnauthorizedAccessException("SECRET_EXCEL_DETAIL"));

        throwingCoordinator.BeginLiveSession(0);
        var autoErr = throwingCoordinator.EndLiveSessionAutoSave(new AppSettings(), isBarMode: false);
        Assert.False(autoErr.Succeeded);
        Assert.False(autoErr.RequiresBarExit);
        Assert.Equal(MinutesUiCoordinator.AutoSaveFailedNotice, autoErr.Notice);
        Assert.DoesNotContain("SECRET", autoErr.Notice);

        var manualErr = throwingCoordinator.SaveManual(Path.Combine(_tempDir, "fail.txt"), new AppSettings());
        Assert.False(manualErr.Succeeded);
        Assert.Equal(MinutesUiCoordinator.SaveFailedNotice, manualErr.Notice);
        Assert.DoesNotContain("SECRET", manualErr.Notice);

        var excelErr = throwingCoordinator.ExportExcel(Path.Combine(_tempDir, "fail.xlsx"), new AppSettings());
        Assert.False(excelErr.Succeeded);
        Assert.Equal(MinutesUiCoordinator.ExcelFailedNotice, excelErr.Notice);
        Assert.DoesNotContain("SECRET", excelErr.Notice);
    }

    private static CaptionSegment MakeSegment(
        string id,
        string sourceText,
        string? targetText = null,
        string? sourceLanguage = null,
        string? engineName = null)
    {
        return new CaptionSegment
        {
            SentenceId = id,
            SourceText = sourceText,
            SourceState = CaptionState.Final,
            TargetText = targetText,
            TranslationState = targetText is null ? TranslationState.NotProvided : TranslationState.Final,
            SourceLanguage = sourceLanguage,
            EngineName = engineName,
            UpdatedAt = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.FromHours(9)),
        };
    }
}
