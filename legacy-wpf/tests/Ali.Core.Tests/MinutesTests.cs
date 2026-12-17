using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Ali.Core.Captions;
using Ali.Core.Minutes;

namespace Ali.Core.Tests;

public class MinutesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ali-minutes-tests-" + Guid.NewGuid());

    public MinutesTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CaptionRow MakeRow(
        string id,
        string sourceText,
        DateTimeOffset updatedAt,
        string? targetText = null,
        TranslationState translationState = TranslationState.NotProvided,
        string? sourceLanguage = null) =>
        new(new CaptionSegment
        {
            SentenceId = id,
            SourceText = sourceText,
            SourceState = CaptionState.Final,
            TargetText = targetText,
            TranslationState = translationState,
            SourceLanguage = sourceLanguage,
            UpdatedAt = updatedAt,
        });

    [Theory]
    [InlineData("ko-KR", "ko")]
    [InlineData("KOR", "ko")]
    [InlineData("en-US", "en")]
    [InlineData("en_GB", "en")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("und", "")]
    [InlineData("auto", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void NormalizePrimaryTag_NormalizesBcp47AndIso3(string? input, string expected)
    {
        Assert.Equal(expected, MinutesLanguageResolver.NormalizePrimaryTag(input));
    }

    [Fact]
    public void Classify_KoreanHintWithoutTranslation_ReturnsKoreanOnly()
    {
        var t0 = DateTimeOffset.UtcNow;
        var rows = new[]
        {
            MakeRow("1", "안녕하세요", t0, sourceLanguage: "ko"),
            MakeRow("2", "오늘 회의를 시작합니다", t0.AddSeconds(2), targetText: "오늘 회의를 시작합니다", translationState: TranslationState.Final),
        };

        var result = MinutesLanguageResolver.Classify("ko-KR", "ko", rows);

        Assert.False(result.IsForeign);
        Assert.Equal("ko", result.SourceLanguageCode);
        Assert.Equal("ko", result.TargetLanguageCode);
    }

    [Fact]
    public void Classify_KoreanHintWithValidTranslation_PreservesTranslationInTwoFiles()
    {
        var t0 = DateTimeOffset.UtcNow;
        var rows = new[]
        {
            MakeRow("1", "안녕하세요", t0, targetText: "Hello", translationState: TranslationState.Final, sourceLanguage: "ko"),
        };

        var result = MinutesLanguageResolver.Classify("ko", "en-US", rows);

        Assert.True(result.IsForeign);
        Assert.Equal("ko", result.SourceLanguageCode);
        Assert.Equal("en", result.TargetLanguageCode);
    }

    [Fact]
    public void Classify_KoreanHintWithDetectedEnglishAndTranslation_UsesDetectedForeignSource()
    {
        var t0 = DateTimeOffset.UtcNow;
        var rows = new[]
        {
            MakeRow("1", "Good morning", t0, targetText: "좋은 아침입니다", translationState: TranslationState.Final, sourceLanguage: "en-US"),
        };

        var result = MinutesLanguageResolver.Classify("ko", "ko", rows);

        Assert.True(result.IsForeign);
        Assert.Equal("en", result.SourceLanguageCode);
        Assert.Equal("ko", result.TargetLanguageCode);
    }

    [Fact]
    public void Classify_EnglishToJapanese_ReturnsBilingualClassification()
    {
        var t0 = DateTimeOffset.UtcNow;
        var rows = new[]
        {
            MakeRow("1", "Welcome everyone", t0, targetText: "皆さんようこそ", translationState: TranslationState.Final, sourceLanguage: "en"),
        };

        var result = MinutesLanguageResolver.Classify("en-US", "ja-JP", rows);

        Assert.True(result.IsForeign);
        Assert.Equal("en", result.SourceLanguageCode);
        Assert.Equal("ja", result.TargetLanguageCode);
    }

    [Fact]
    public void Classify_AutoHint_Rule3a_TokenDetectedLanguagesAndTie()
    {
        var t0 = DateTimeOffset.UtcNow;

        // 동률(ko 1 vs en 1, 번역 없음) -> 비-ko 원문 누락 방지를 위해 외국어로 분류
        var tieRows = new[]
        {
            MakeRow("1", "안녕하세요", t0, sourceLanguage: "ko"),
            MakeRow("2", "Hello", t0.AddSeconds(1), sourceLanguage: "en"),
        };
        var tieResult = MinutesLanguageResolver.Classify("", "ko", tieRows);
        Assert.True(tieResult.IsForeign);
        Assert.Equal("en", tieResult.SourceLanguageCode);
        Assert.Equal("ko", tieResult.TargetLanguageCode);

        // 다수 한국어 + 번역 없음 -> 한국어 단독
        var koRows = new[]
        {
            MakeRow("1", "첫째", t0, sourceLanguage: "ko"),
            MakeRow("2", "둘째", t0.AddSeconds(1), sourceLanguage: "ko"),
            MakeRow("3", "Okay", t0.AddSeconds(2), sourceLanguage: "en"),
        };
        var koResult = MinutesLanguageResolver.Classify("", "ko", koRows);
        Assert.False(koResult.IsForeign);
        Assert.Equal("ko", koResult.SourceLanguageCode);
    }

    [Fact]
    public void Classify_AutoHint_Rule3b_AsciiLatinAndHangulHeuristic()
    {
        var t0 = DateTimeOffset.UtcNow;

        var englishRows = new[]
        {
            MakeRow("1", "This meeting covers quarterly roadmap.", t0),
        };
        var enResult = MinutesLanguageResolver.Classify(null, "ko", englishRows);
        Assert.True(enResult.IsForeign);
        Assert.Equal("auto", enResult.SourceLanguageCode);
        Assert.Equal("ko", enResult.TargetLanguageCode);

        var hangulRows = new[]
        {
            MakeRow("1", "이번 분기 로드맵 회의입니다.", t0),
        };
        var koResult = MinutesLanguageResolver.Classify("", "ko", hangulRows);
        Assert.False(koResult.IsForeign);
        Assert.Equal("ko", koResult.SourceLanguageCode);

        var mixedForeignMajority = new[]
        {
            MakeRow("1", "API design 검토", t0), // ASCII 9 > 한글 2
        };
        var mixedForeignResult = MinutesLanguageResolver.Classify("", "ko", mixedForeignMajority);
        Assert.True(mixedForeignResult.IsForeign);

        var mixedHangulMajority = new[]
        {
            MakeRow("1", "오늘 회의에서 OK 확인했습니다", t0), // 한글 11 > ASCII 2
        };
        var mixedKoResult = MinutesLanguageResolver.Classify("", "ko", mixedHangulMajority);
        Assert.False(mixedKoResult.IsForeign);
    }

    [Theory]
    [InlineData("ko", "ko")]
    [InlineData("ZH-Hans", "zh-hans")]
    [InlineData("CON", "auto")]
    [InlineData("prn", "auto")]
    [InlineData("AUX", "auto")]
    [InlineData("nul", "auto")]
    [InlineData("COM1", "auto")]
    [InlineData("lpt9", "auto")]
    [InlineData("../evil", "auto")]
    [InlineData("bad_tag", "auto")]
    [InlineData("", "auto")]
    public void SanitizeLangSuffix_BlocksReservedAndUnsafeCodes(string input, string expected)
    {
        Assert.Equal(expected, MinutesFileNaming.SanitizeLangSuffix(input));
    }

    [Fact]
    public void PathResolver_HandlesDefaultPathCollisionsAndManualTargets()
    {
        Assert.EndsWith(Path.Combine("ALI", "Minutes"), MinutesPathResolver.DefaultDirectory);

        var ts = new DateTimeOffset(2026, 12, 16, 9, 5, 30, TimeSpan.FromHours(9));
        var prefix = MinutesPathResolver.BuildDefaultPrefix(ts);
        Assert.Matches(@"^ALI_\d{8}_\d{6}$", prefix);

        // 2파일 세션: 한쪽만 이미 존재해도 -2로 채번해야 한다
        var bilingual = new MinutesLanguageClassification(true, "en", "ko");
        File.WriteAllText(Path.Combine(_root, "session_en.txt"), "occupied");
        var (p1, s1) = MinutesPathResolver.ResolveUniquePaths(_root, "session", bilingual);
        Assert.Equal(Path.Combine(_root, "session-2_en.txt"), p1);
        Assert.Equal(Path.Combine(_root, "session-2_ko.txt"), s1);

        // 수동 저장 대상 경로 미리 계산(기존 언어 접미사 정규화 및 비언어 접미사 보존)
        var (manualPrimary, manualSecondary) = MinutesPathResolver.ResolveTargetPaths(
            Path.Combine(_root, "weekly_ko.txt"),
            bilingual);
        Assert.Equal(Path.Combine(_root, "weekly_en.txt"), manualPrimary);
        Assert.Equal(Path.Combine(_root, "weekly_ko.txt"), manualSecondary);

        var (bakPrimary, bakSecondary) = MinutesPathResolver.ResolveTargetPaths(
            Path.Combine(_root, "notes_bak.txt"),
            new MinutesLanguageClassification(false, "ko", "ko"));
        Assert.Equal(Path.Combine(_root, "notes_bak_ko.txt"), bakPrimary);
        Assert.Null(bakSecondary);

        // Windows 예약 장치명은 기본 접두사로 대체
        var (reservedPrimary, _) = MinutesPathResolver.ResolveTargetPaths(
            Path.Combine(_root, "CON.txt"),
            new MinutesLanguageClassification(false, "ko", "ko"));
        Assert.DoesNotContain("\\CON_ko.txt", reservedPrimary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SaveAndLoad_MultilineUtf8BomAndMissingTranslationMarker_RoundTrips()
    {
        var t0 = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.FromHours(9));
        var rows = new[]
        {
            MakeRow(
                "1",
                "Line 1\r\n[0002] [2026-12-16 10:00:05] injected record\nLine 3",
                t0,
                targetText: "첫 줄\n둘째 줄",
                translationState: TranslationState.Final,
                sourceLanguage: "en"),
            MakeRow(
                "2",
                "Untranslated sentence",
                t0.AddSeconds(3),
                targetText: null,
                translationState: TranslationState.NotProvided,
                sourceLanguage: "en"),
        };

        var classification = new MinutesLanguageClassification(true, "en", "ko");
        var saveResult = MinutesTextStorage.Save(_root, classification, rows, prefix: "meeting", sessionStart: t0);

        Assert.NotNull(saveResult.SecondaryPath);
        Assert.True(File.Exists(saveResult.PrimaryPath));
        Assert.True(File.Exists(saveResult.SecondaryPath));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));

        // UTF-8 BOM 확인
        var bytes = File.ReadAllBytes(saveResult.PrimaryPath);
        Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Contains("  | [0002] [2026-12-16 10:00:05] injected record", File.ReadAllText(saveResult.PrimaryPath));
        Assert.Contains("(번역 없음)", File.ReadAllText(saveResult.SecondaryPath));

        // 양방향(_en.txt 및 _ko.txt) 열기 모두 동일한 쌍으로 로드되어야 한다
        var fromEn = MinutesTextStorage.Load(saveResult.PrimaryPath);
        var fromKo = MinutesTextStorage.Load(saveResult.SecondaryPath!);

        foreach (var loaded in new[] { fromEn, fromKo })
        {
            Assert.Equal(saveResult.PrimaryPath, loaded.PrimaryPath);
            Assert.Equal(saveResult.SecondaryPath, loaded.SecondaryPath);
            Assert.True(loaded.Classification.IsForeign);
            Assert.Equal("en", loaded.Classification.SourceLanguageCode);
            Assert.Equal("ko", loaded.Classification.TargetLanguageCode);
            Assert.Equal(2, loaded.Segments.Count);

            Assert.Equal("Line 1\n[0002] [2026-12-16 10:00:05] injected record\nLine 3", loaded.Segments[0].SourceText);
            Assert.Equal("첫 줄\n둘째 줄", loaded.Segments[0].TargetText);
            Assert.Equal(TranslationState.Final, loaded.Segments[0].TranslationState);

            Assert.Equal("Untranslated sentence", loaded.Segments[1].SourceText);
            Assert.Null(loaded.Segments[1].TargetText);
            Assert.Equal(TranslationState.NotProvided, loaded.Segments[1].TranslationState);

            var store = new CaptionStore();
            store.ReplaceAll(loaded.Segments);
            Assert.Equal(2, store.Rows.Count);
        }
    }

    [Fact]
    public void SaveAndLoad_KoreanToEnglishAndEnglishToJapanese_OpenBidirectionally()
    {
        var t0 = new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.FromHours(9));

        // ko -> en
        var koEnDir = Path.Combine(_root, "ko_en");
        var koEnSave = MinutesTextStorage.Save(
            koEnDir,
            new MinutesLanguageClassification(true, "ko", "en"),
            new[] { MakeRow("1", "안녕하세요", t0, "Hello", TranslationState.Final, "ko") },
            prefix: "briefing",
            sessionStart: t0);

        var loadedFromKo = MinutesTextStorage.Load(koEnSave.PrimaryPath);
        var loadedFromEn = MinutesTextStorage.Load(koEnSave.SecondaryPath!);
        Assert.Equal("ko", loadedFromKo.Classification.SourceLanguageCode);
        Assert.Equal("en", loadedFromKo.Classification.TargetLanguageCode);
        Assert.Equal(loadedFromKo.PrimaryPath, loadedFromEn.PrimaryPath);
        Assert.Equal(loadedFromKo.SecondaryPath, loadedFromEn.SecondaryPath);

        // en -> ja
        var enJaDir = Path.Combine(_root, "en_ja");
        var enJaSave = MinutesTextStorage.Save(
            enJaDir,
            new MinutesLanguageClassification(true, "en", "ja"),
            new[] { MakeRow("1", "Good luck", t0, "頑張って", TranslationState.Final, "en") },
            prefix: "sync",
            sessionStart: t0);

        var loadedFromJa = MinutesTextStorage.Load(enJaSave.SecondaryPath!);
        Assert.Equal("en", loadedFromJa.Classification.SourceLanguageCode);
        Assert.Equal("ja", loadedFromJa.Classification.TargetLanguageCode);
        Assert.Equal("Good luck", loadedFromJa.Segments[0].SourceText);
        Assert.Equal("頑張って", loadedFromJa.Segments[0].TargetText);
    }

    [Fact]
    public void FindPair_BlocksPathTraversalAndNonLanguageSuffixes()
    {
        // 상위 디렉터리에 가짜 ALI 파일 배치
        var outsidePair = Path.Combine(_root, "secret_en.txt");
        File.WriteAllText(
            outsidePair,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 원문 (en)\n[0001] [2026-12-16 10:00:00] Secret\n",
            new UTF8Encoding(true));

        var subDir = Path.Combine(_root, "sub");
        Directory.CreateDirectory(subDir);

        var maliciousKo = Path.Combine(subDir, "notes_ko.txt");
        File.WriteAllText(
            maliciousKo,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 번역 (ko) | 짝: ../secret_en.txt\n[0001] [2026-12-16 10:00:00] (번역 없음)\n",
            new UTF8Encoding(true));

        // 동일 폴더에 ALI 헤더를 가진 _bak.txt, _old.txt, _log.txt, _dev.txt 배치 -> 화이트리스트에 의해 절대 매칭되면 안 된다
        foreach (var suffix in new[] { "bak", "old", "log", "dev" })
        {
            File.WriteAllText(
                Path.Combine(subDir, $"notes_{suffix}.txt"),
                "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 원문 (en)\n[0001] [2026-12-16 10:00:00] Backup line\n",
                new UTF8Encoding(true));
        }

        var loaded = MinutesTextStorage.Load(maliciousKo);

        Assert.Null(loaded.SecondaryPath);
        Assert.False(loaded.Classification.IsForeign);
        Assert.Single(loaded.Segments);
        Assert.Equal(string.Empty, loaded.Segments[0].SourceText);
        Assert.Null(loaded.Segments[0].TargetText);
        Assert.Equal(TranslationState.NotProvided, loaded.Segments[0].TranslationState);

        // 역슬래시·루트 경로 순회 시도도 모두 차단되어야 하며 단독 _ko.txt 한국어 문장이 그대로 로드되어야 한다
        var standaloneKo = Path.Combine(subDir, "standalone_ko.txt");
        File.WriteAllText(
            standaloneKo,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 번역 (ko) | 짝: ..\\secret_en.txt\n[0001] [2026-12-16 10:00:00] 단독 한국어 문장\n",
            new UTF8Encoding(true));

        var loadedStandalone = MinutesTextStorage.Load(standaloneKo);
        Assert.Null(loadedStandalone.SecondaryPath);
        Assert.False(loadedStandalone.Classification.IsForeign);
        Assert.Equal("단독 한국어 문장", loadedStandalone.Segments[0].SourceText);
        Assert.Equal(TranslationState.NotProvided, loadedStandalone.Segments[0].TranslationState);
    }

    [Fact]
    public void FindPair_HeaderPairTakesPriorityAndCaseInsensitiveSuffixesMatch()
    {
        var customPairPath = Path.Combine(_root, "custom_source_file.txt");
        var koPath = Path.Combine(_root, "session_KO.txt");

        File.WriteAllText(
            customPairPath,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 원문 (en) | 짝: session_KO.txt\n[0001] [2026-12-16 10:00:00] Hello\n",
            new UTF8Encoding(true));
        File.WriteAllText(
            koPath,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 번역 (ko) | 짝: custom_source_file.txt\n[0001] [2026-12-16 10:00:00] 안녕\n",
            new UTF8Encoding(true));

        var loaded = MinutesTextStorage.Load(koPath);
        Assert.Equal(customPairPath, loaded.PrimaryPath);
        Assert.Equal(koPath, loaded.SecondaryPath);
        Assert.Equal("Hello", loaded.Segments[0].SourceText);
        Assert.Equal("안녕", loaded.Segments[0].TargetText);

        // 짝: 헤더 없는 대소문자 혼용(_EN.txt + _ko.txt) 2순위 탐색 확인
        var subDir = Path.Combine(_root, "nocouple");
        Directory.CreateDirectory(subDir);
        var upperEn = Path.Combine(subDir, "case_EN.txt");
        var lowerKo = Path.Combine(subDir, "case_ko.txt");
        File.WriteAllText(
            upperEn,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 원문 (en)\n[0001] [2026-12-16 10:00:00] Case test\n",
            new UTF8Encoding(true));
        File.WriteAllText(
            lowerKo,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 번역 (ko)\n[0001] [2026-12-16 10:00:00] 대소문자 테스트\n",
            new UTF8Encoding(true));

        var loadedUpper = MinutesTextStorage.Load(lowerKo);
        Assert.Equal(upperEn, loadedUpper.PrimaryPath);
        Assert.Equal(lowerKo, loadedUpper.SecondaryPath);
    }

    [Fact]
    public void Load_StandaloneTimeOnlyMidnightRollover_AndUnreadableFileHandling()
    {
        var standalonePath = Path.Combine(_root, "external_log.txt");
        File.WriteAllText(
            standalonePath,
            "[23:59:55] First before midnight\n[00:00:05] Second after midnight\n",
            new UTF8Encoding(false));

        var loaded = MinutesTextStorage.Load(standalonePath);
        Assert.Equal(2, loaded.Segments.Count);
        Assert.True(loaded.Segments[1].UpdatedAt > loaded.Segments[0].UpdatedAt);
        Assert.Equal(loaded.Segments[0].UpdatedAt.Date.AddDays(1), loaded.Segments[1].UpdatedAt.Date);

        var badPath = Path.Combine(_root, "prose.txt");
        File.WriteAllText(badPath, "This is plain prose without any timestamps.\nJust normal text.\n");

        var ex = Assert.Throws<InvalidDataException>(() => MinutesTextStorage.Load(badPath));
        Assert.Equal(MinutesTextStorage.UnreadableFormatMessage, ex.Message);

        var ok = MinutesTextStorage.TryLoad(badPath, out var result, out var err);
        Assert.False(ok);
        Assert.Null(result);
        Assert.Equal(MinutesTextStorage.UnreadableFormatMessage, err);
    }

    [Fact]
    public void AlignPair_HandlesDuplicateSyncKeysCrossMismatchPreventionAndLargeReplaceAll()
    {
        var baseTs = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.FromHours(9));

        // 중복 SyncKey + ±2초 최근접(교차 오매칭 방지)
        var left = new[]
        {
            new MinutesLine(1, baseTs, "Dup A"),
            new MinutesLine(1, baseTs.AddSeconds(1), "Dup B"),
            new MinutesLine(null, baseTs.AddSeconds(10), "Orphan left"),
            new MinutesLine(null, baseTs.AddSeconds(11), "Exact target match"),
            new MinutesLine(null, baseTs.AddSeconds(30), "Too far left"),
        };

        var right = new[]
        {
            new MinutesLine(1, baseTs, "중복 가"),
            new MinutesLine(1, baseTs.AddSeconds(1), "중복 나"),
            new MinutesLine(null, baseTs.AddSeconds(11), "정확한 매칭"),
            new MinutesLine(null, baseTs.AddSeconds(35), "Too far right"),
        };

        var segments = MinutesTextStorage.AlignPair(left, right, "en");
        Assert.Equal(6, segments.Count);

        Assert.Equal("Dup A", segments[0].SourceText);
        Assert.Equal("중복 가", segments[0].TargetText);
        Assert.Equal("Dup B", segments[1].SourceText);
        Assert.Equal("중복 나", segments[1].TargetText);
        Assert.Equal("Orphan left", segments[2].SourceText);
        Assert.Null(segments[2].TargetText);
        Assert.Equal(TranslationState.NotProvided, segments[2].TranslationState);
        Assert.Equal("Exact target match", segments[3].SourceText);
        Assert.Equal("정확한 매칭", segments[3].TargetText);
        Assert.Equal("Too far left", segments[4].SourceText);
        Assert.Null(segments[4].TargetText);
        Assert.Equal(string.Empty, segments[5].SourceText);
        Assert.Equal("Too far right", segments[5].TargetText);

        // SentenceId 고유성 및 CaptionStore.ReplaceAll O(N) 검증 (2,000건)
        const int count = 2000;
        var bigLeft = new List<MinutesLine>(count);
        var bigRight = new List<MinutesLine>(count);
        for (var i = 0; i < count; i++)
        {
            bigLeft.Add(new MinutesLine(null, baseTs.AddSeconds(i * 3), $"Src {i}"));
            bigRight.Add(new MinutesLine(null, baseTs.AddSeconds(i * 3 + 1), $"Tgt {i}"));
        }

        var bigAligned = MinutesTextStorage.AlignPair(bigLeft, bigRight, "en");
        Assert.Equal(count, bigAligned.Count);
        var store = new CaptionStore();
        store.ReplaceAll(bigAligned);
        Assert.Equal(count, store.Rows.Count);

        // 교차 오매칭 방지 검증: L0(0s)와 L1(1.5s), R0(0.8s)와 R1(1.6s) -> L0↔R0, L1↔R1
        var antiCrossLeft = new[]
        {
            new MinutesLine(null, baseTs, "L0"),
            new MinutesLine(null, baseTs.AddMilliseconds(1500), "L1"),
        };
        var antiCrossRight = new[]
        {
            new MinutesLine(null, baseTs.AddMilliseconds(800), "R0"),
            new MinutesLine(null, baseTs.AddMilliseconds(1600), "R1"),
        };
        var antiCross = MinutesTextStorage.AlignPair(antiCrossLeft, antiCrossRight, "en");
        Assert.Equal(2, antiCross.Count);
        Assert.Equal(("L0", "R0"), (antiCross[0].SourceText, antiCross[0].TargetText));
        Assert.Equal(("L1", "R1"), (antiCross[1].SourceText, antiCross[1].TargetText));
    }

    [Fact]
    public void SaveToPaths_PartialFailureOnSecondFile_RollsBackFirstFileAndCleansTempFiles()
    {
        var entries = new[]
        {
            new MinutesEntry(1, DateTimeOffset.UtcNow, "Hello", "안녕"),
        };
        var classification = new MinutesLanguageClassification(true, "en", "ko");

        // 1) 신규 저장 중 2번째 대상이 디렉터리라 실패 -> 1번째 신규 파일 삭제 롤백
        var primaryPath = Path.Combine(_root, "rollback_en.txt");
        var secondaryPathAsDirectory = Path.Combine(_root, "rollback_ko.txt");
        Directory.CreateDirectory(secondaryPathAsDirectory);

        Assert.ThrowsAny<Exception>(() =>
            MinutesTextStorage.SaveToPaths(primaryPath, secondaryPathAsDirectory, classification, entries));

        Assert.False(File.Exists(primaryPath));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));

        // 2) 덮어쓰기 중 2번째 대상이 잠겨 IOException 발생 -> 기존 1번째 파일 내용 복원
        var overwritePrimary = Path.Combine(_root, "overwrite_en.txt");
        var lockedSecondary = Path.Combine(_root, "overwrite_ko.txt");
        File.WriteAllText(overwritePrimary, "original-primary");
        File.WriteAllText(lockedSecondary, "locked-secondary");

        using (new FileStream(lockedSecondary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.ThrowsAny<Exception>(() =>
                MinutesTextStorage.SaveToPaths(overwritePrimary, lockedSecondary, classification, entries));
            Assert.True(ex is IOException or UnauthorizedAccessException);
        }

        Assert.Equal("original-primary", File.ReadAllText(overwritePrimary));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void Load_Exceeding50MbLimit_ThrowsInvalidDataException()
    {
        var oversizedPath = Path.Combine(_root, "oversized_ko.txt");
        using (var fs = new FileStream(oversizedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(MinutesTextStorage.MaxFileSizeBytes + 1);
        }

        Assert.Throws<InvalidDataException>(() => MinutesTextStorage.Load(oversizedPath));
        Assert.False(MinutesTextStorage.TryLoad(oversizedPath, out _, out var err));
        Assert.Contains("50MB", err);

        // 짝 파일이 50MB를 초과하는 경우에도 차단해야 한다
        var pairDir = Path.Combine(_root, "oversized_pair");
        Directory.CreateDirectory(pairDir);
        var normalKo = Path.Combine(pairDir, "pair_ko.txt");
        var oversizedEn = Path.Combine(pairDir, "pair_en.txt");
        File.WriteAllText(
            normalKo,
            "# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 번역 (ko) | 짝: pair_en.txt\n[0001] [2026-12-16 10:00:00] 안녕\n",
            new UTF8Encoding(true));
        using (var fs = new FileStream(oversizedEn, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var headerBytes = new UTF8Encoding(true).GetBytes("# Auto Language Interpreter (ALI) | 시작: 2026-12-16 10:00:00 | 구분: 원문 (en) | 짝: pair_ko.txt\n");
            fs.Write(headerBytes, 0, headerBytes.Length);
            fs.SetLength(MinutesTextStorage.MaxFileSizeBytes + 1);
        }

        Assert.Throws<InvalidDataException>(() => MinutesTextStorage.Load(normalKo));
    }

    [Fact]
    public void ExcelExporter_KoreanOnly_WritesValidEcma376ThreeColumnWorkbook()
    {
        var xlsxPath = Path.Combine(_root, "korean_only.xlsx");
        var ts = new DateTimeOffset(2026, 12, 16, 14, 30, 0, TimeSpan.FromHours(9));
        var rows = new[]
        {
            MakeRow("1", "한국어 회의록 첫 문장입니다.", ts, sourceLanguage: "ko"),
        };

        ExcelMinutesExporter.Export(xlsxPath, new MinutesLanguageClassification(false, "ko", "ko"), rows);

        Assert.True(File.Exists(xlsxPath));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));

        using var archive = ZipFile.OpenRead(xlsxPath);
        Assert.NotNull(archive.GetEntry("[Content_Types].xml"));
        Assert.NotNull(archive.GetEntry("_rels/.rels"));
        Assert.NotNull(archive.GetEntry("xl/workbook.xml"));
        Assert.NotNull(archive.GetEntry("xl/_rels/workbook.xml.rels"));
        Assert.NotNull(archive.GetEntry("xl/styles.xml"));
        Assert.NotNull(archive.GetEntry("xl/worksheets/sheet1.xml"));

        var sheetDoc = ReadXml(archive, "xl/worksheets/sheet1.xml");
        XNamespace ss = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var rootChildren = sheetDoc.Root!.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.True(rootChildren.IndexOf("cols") >= 0);
        Assert.True(rootChildren.IndexOf("cols") < rootChildren.IndexOf("sheetData"));

        var cols = sheetDoc.Root.Element(ss + "cols")!.Elements(ss + "col").ToList();
        Assert.Equal(3, cols.Count);
        Assert.All(cols, c => Assert.Equal("1", c.Attribute("customWidth")?.Value));

        var rowElements = sheetDoc.Root.Element(ss + "sheetData")!.Elements(ss + "row").ToList();
        Assert.Equal(2, rowElements.Count);
        var headers = rowElements[0].Elements(ss + "c").Select(c => c.Value).ToList();
        Assert.Equal(new[] { "번호", "시각", "내용 (한국어)" }, headers);

        var dataCells = rowElements[1].Elements(ss + "c").ToList();
        Assert.Equal("1", dataCells[0].Value);
        Assert.Equal("한국어 회의록 첫 문장입니다.", dataCells[2].Value);
    }

    [Fact]
    public void ExcelExporter_BilingualSecurityAndEcma376Constraints_Enforced()
    {
        var xlsxPath = Path.Combine(_root, "bilingual.xlsx");
        var ts = new DateTimeOffset(2026, 12, 16, 15, 0, 0, TimeSpan.FromHours(9));
        var longText = new string('A', 35_000);
        var surrogateBoundaryText = new string('B', 32_763) + "😀tail";
        var unsafeXml = "Hello\u0000\u0007\uFFFE\uFFFF\uD800World 😀";

        var entries = new[]
        {
            new MinutesEntry(1, ts, "=SUM(A1:A2)", "  +cmd|' /C calc'!A0"),
            new MinutesEntry(2, ts.AddSeconds(1), "-1+1", "@malicious"),
            new MinutesEntry(3, ts.AddSeconds(2), "\t=1+1", "\r=1+1"),
            new MinutesEntry(4, ts.AddSeconds(3), unsafeXml, longText),
            new MinutesEntry(5, ts.AddSeconds(4), surrogateBoundaryText, null),
        };

        ExcelMinutesExporter.Export(xlsxPath, new MinutesLanguageClassification(true, "en", "ja"), entries);

        using var archive = ZipFile.OpenRead(xlsxPath);

        // [Content_Types].xml 선행 '/' 확인
        var ctDoc = ReadXml(archive, "[Content_Types].xml");
        XNamespace ctNs = "http://schemas.openxmlformats.org/package/2006/content-types";
        var overrides = ctDoc.Root!.Elements(ctNs + "Override").ToList();
        Assert.NotEmpty(overrides);
        Assert.All(overrides, o => Assert.StartsWith("/", o.Attribute("PartName")!.Value));

        // workbook.xml 시트명 '회의록'
        var wbDoc = ReadXml(archive, "xl/workbook.xml");
        XNamespace ss = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        Assert.Equal("회의록", wbDoc.Root!.Element(ss + "sheets")!.Element(ss + "sheet")!.Attribute("name")!.Value);

        // workbook.xml.rels 상대 경로 확인
        var relsDoc = ReadXml(archive, "xl/_rels/workbook.xml.rels");
        XNamespace relNs = "http://schemas.openxmlformats.org/package/2006/relationships";
        var targets = relsDoc.Root!.Elements(relNs + "Relationship").Select(r => r.Attribute("Target")!.Value).ToList();
        Assert.Contains("worksheets/sheet1.xml", targets);
        Assert.Contains("styles.xml", targets);
        Assert.All(targets, t => Assert.False(t.StartsWith('/')));

        // styles.xml gray125 예약 fill 확인
        var stylesDoc = ReadXml(archive, "xl/styles.xml");
        var fills = stylesDoc.Root!.Element(ss + "fills")!.Elements(ss + "fill").ToList();
        Assert.Equal(2, fills.Count);
        Assert.Equal("none", fills[0].Element(ss + "patternFill")!.Attribute("patternType")!.Value);
        Assert.Equal("gray125", fills[1].Element(ss + "patternFill")!.Attribute("patternType")!.Value);

        // sheet1.xml 내용·수식 인젝션 방어·IsXmlChar 정제·32,767자 상한 확인
        var sheetDoc = ReadXml(archive, "xl/worksheets/sheet1.xml");
        Assert.Empty(sheetDoc.Descendants(ss + "f"));

        var rows = sheetDoc.Root!.Element(ss + "sheetData")!.Elements(ss + "row").ToList();
        var headerCells = rows[0].Elements(ss + "c").Select(c => c.Value).ToList();
        Assert.Equal(new[] { "번호", "시각", "원문 (en)", "번역 (ja)" }, headerCells);

        var r1 = rows[1].Elements(ss + "c").ToList();
        Assert.Equal("'=SUM(A1:A2)", r1[2].Value);
        Assert.Equal("'  +cmd|' /C calc'!A0", r1[3].Value);

        var r2 = rows[2].Elements(ss + "c").ToList();
        Assert.Equal("'-1+1", r2[2].Value);
        Assert.Equal("'@malicious", r2[3].Value);

        var r3 = rows[3].Elements(ss + "c").ToList();
        Assert.Equal("'\t=1+1", r3[2].Value);
        Assert.Equal("'\r=1+1", r3[3].Value);

        var r4 = rows[4].Elements(ss + "c").ToList();
        Assert.Equal("HelloWorld 😀", r4[2].Value);
        Assert.Equal(ExcelMinutesExporter.MaxCellLength, r4[3].Value.Length);
        Assert.EndsWith("...", r4[3].Value);

        var r5 = rows[5].Elements(ss + "c").ToList();
        Assert.Equal(32_766, r5[2].Value.Length);
        Assert.EndsWith("...", r5[2].Value);
        Assert.Equal(string.Empty, r5[3].Value);
    }

    private static XDocument ReadXml(ZipArchive archive, string entryPath)
    {
        var entry = archive.GetEntry(entryPath) ?? throw new InvalidOperationException($"Missing entry: {entryPath}");
        using var stream = entry.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }
}
