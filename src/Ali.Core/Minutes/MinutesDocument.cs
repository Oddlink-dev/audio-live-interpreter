using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ali.Core.Captions;

namespace Ali.Core.Minutes;

/// <summary>회의록 저장·내보내기 시 원문/번역 언어 판별 결과.</summary>
public sealed record MinutesLanguageClassification(
    bool IsForeign,
    string SourceLanguageCode,
    string TargetLanguageCode);

/// <summary>회의록 TXT/Excel 내보내기 단위 행.</summary>
public sealed record MinutesEntry(
    int SyncKey,
    DateTimeOffset? Timestamp,
    string SourceText,
    string? TargetText);

/// <summary>회의록 TXT 저장 결과(1개 또는 원문/번역 2개 파일).</summary>
public sealed record MinutesSaveResult(
    MinutesLanguageClassification Classification,
    string PrimaryPath,
    string? SecondaryPath,
    int EntryCount);

/// <summary>회의록 TXT 열람 결과.</summary>
public sealed record MinutesLoadResult(
    MinutesLanguageClassification Classification,
    IReadOnlyList<CaptionSegment> Segments,
    string PrimaryPath,
    string? SecondaryPath);

/// <summary>열람된 회의록 파일 쌍 탐색 형태.</summary>
public enum MinutesLoadKind
{
    KoreanOnly,
    Paired,
    StandaloneText,
}

/// <summary>선택한 파일과 짝 파일 탐색 결과.</summary>
public sealed record MinutesPairMatch(
    string LeftPath,
    string? RightPath,
    MinutesLoadKind LoadKind,
    string SourceLanguageCode,
    string TargetLanguageCode);

/// <summary>파싱된 단일 회의록 행(좌우 싱크 입력).</summary>
public sealed record MinutesLine(
    int? SyncKey,
    DateTimeOffset Timestamp,
    string Text);

/// <summary>세션 언어 힌트·목표 언어·자막 행 분포를 바탕으로 단독/이중언어 회의록 형식을 판별한다.</summary>
public static class MinutesLanguageResolver
{
    private static readonly Dictionary<string, string> Iso3ToIso1 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kor"] = "ko",
        ["eng"] = "en",
        ["jpn"] = "ja",
        ["zho"] = "zh",
        ["chi"] = "zh",
        ["cmn"] = "zh",
        ["yue"] = "zh",
        ["deu"] = "de",
        ["ger"] = "de",
        ["fra"] = "fr",
        ["fre"] = "fr",
        ["spa"] = "es",
        ["ita"] = "it",
        ["por"] = "pt",
        ["rus"] = "ru",
        ["ara"] = "ar",
        ["hin"] = "hi",
        ["vie"] = "vi",
        ["tha"] = "th",
        ["ind"] = "id",
    };

    /// <summary>BCP-47 언어 태그에서 소문자 주 언어 하위태그를 추출한다. "und"·"auto"·빈 값은 "".</summary>
    public static string NormalizePrimaryTag(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return string.Empty;
        }

        var trimmed = languageCode.Trim().ToLowerInvariant();
        var sepIndex = trimmed.IndexOfAny(['-', '_']);
        var primary = sepIndex >= 0 ? trimmed[..sepIndex] : trimmed;

        if (primary is "" or "und" or "auto" or "unknown")
        {
            return string.Empty;
        }

        return Iso3ToIso1.TryGetValue(primary, out var mapped) ? mapped : primary;
    }

    /// <summary>원문 힌트, 목표 언어, 자막 행을 분석해 한국어 단독 또는 이중언어 저장 구성을 결정한다.</summary>
    public static MinutesLanguageClassification Classify(
        string? sourceLanguageHint,
        string? targetLanguage,
        IReadOnlyList<CaptionRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var sourceHint = NormalizePrimaryTag(sourceLanguageHint);
        var normalizedTarget = NormalizePrimaryTag(targetLanguage);
        if (string.IsNullOrEmpty(normalizedTarget))
        {
            normalizedTarget = "ko";
        }

        var hasValidTranslation = HasValidTranslation(rows);
        var (koCount, nonKoCounts, nonKoSum) = AggregateDetectedLanguages(rows);
        var topNonKo = FindMostFrequentLanguage(nonKoCounts);

        if (!string.IsNullOrEmpty(sourceHint))
        {
            if (hasValidTranslation)
            {
                // 원문 힌트가 "ko"라도 유효 번역이 있으면 번역을 보존하기 위해 이중언어로 분류한다.
                var srcCode = sourceHint != "ko"
                    ? sourceHint
                    : topNonKo ?? "ko";
                return new MinutesLanguageClassification(
                    IsForeign: true,
                    SourceLanguageCode: MinutesFileNaming.SanitizeLangSuffix(srcCode),
                    TargetLanguageCode: MinutesFileNaming.SanitizeLangSuffix(normalizedTarget));
            }

            if (sourceHint == "ko")
            {
                return new MinutesLanguageClassification(IsForeign: false, "ko", "ko");
            }

            return new MinutesLanguageClassification(
                IsForeign: true,
                SourceLanguageCode: MinutesFileNaming.SanitizeLangSuffix(sourceHint),
                TargetLanguageCode: MinutesFileNaming.SanitizeLangSuffix(normalizedTarget));
        }

        // 자동 감지(sourceHint == "")
        if (koCount + nonKoSum > 0)
        {
            if (hasValidTranslation || nonKoSum >= koCount)
            {
                var srcCode = topNonKo ?? "ko";
                return new MinutesLanguageClassification(
                    IsForeign: true,
                    SourceLanguageCode: MinutesFileNaming.SanitizeLangSuffix(srcCode),
                    TargetLanguageCode: MinutesFileNaming.SanitizeLangSuffix(normalizedTarget));
            }

            return new MinutesLanguageClassification(IsForeign: false, "ko", "ko");
        }

        // 토큰 감지 언어가 전무한 경우
        if (hasValidTranslation)
        {
            return new MinutesLanguageClassification(
                IsForeign: true,
                SourceLanguageCode: "auto",
                TargetLanguageCode: MinutesFileNaming.SanitizeLangSuffix(normalizedTarget));
        }

        var (hangulCount, foreignLetterCount) = CountLetterDistribution(rows);
        if (foreignLetterCount > hangulCount || (hangulCount == 0 && foreignLetterCount > 0))
        {
            return new MinutesLanguageClassification(
                IsForeign: true,
                SourceLanguageCode: "auto",
                TargetLanguageCode: MinutesFileNaming.SanitizeLangSuffix(normalizedTarget));
        }

        return new MinutesLanguageClassification(IsForeign: false, "ko", "ko");
    }

    private static bool HasValidTranslation(IReadOnlyList<CaptionRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.TranslationState is TranslationState.Partial or TranslationState.Final
                && !string.IsNullOrWhiteSpace(row.TargetText)
                && !string.Equals(row.SourceText.Trim(), row.TargetText.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static (int KoCount, Dictionary<string, int> NonKoCounts, int NonKoSum) AggregateDetectedLanguages(
        IReadOnlyList<CaptionRow> rows)
    {
        var koCount = 0;
        var nonKoCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var nonKoSum = 0;

        foreach (var row in rows)
        {
            var tag = NormalizePrimaryTag(row.SourceLanguage);
            if (string.IsNullOrEmpty(tag))
            {
                continue;
            }

            if (tag == "ko")
            {
                koCount++;
            }
            else
            {
                nonKoCounts.TryGetValue(tag, out var count);
                nonKoCounts[tag] = count + 1;
                nonKoSum++;
            }
        }

        return (koCount, nonKoCounts, nonKoSum);
    }

    private static string? FindMostFrequentLanguage(Dictionary<string, int> counts)
    {
        string? best = null;
        var bestCount = 0;
        foreach (var kvp in counts)
        {
            if (kvp.Value > bestCount)
            {
                best = kvp.Key;
                bestCount = kvp.Value;
            }
        }

        return best;
    }

    private static (int HangulCount, int ForeignLetterCount) CountLetterDistribution(IReadOnlyList<CaptionRow> rows)
    {
        var hangulCount = 0;
        var foreignLetterCount = 0;

        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.SourceText))
            {
                continue;
            }

            foreach (var c in row.SourceText)
            {
                if (IsHangulChar(c))
                {
                    hangulCount++;
                }
                else if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') || char.IsLetter(c))
                {
                    foreignLetterCount++;
                }
            }
        }

        return (hangulCount, foreignLetterCount);
    }

    private static bool IsHangulChar(char c) =>
        c is (>= '\uAC00' and <= '\uD7AF')
            or (>= '\u1100' and <= '\u11FF')
            or (>= '\u3130' and <= '\u318F');
}

/// <summary>회의록 파일명 언어 접미사 정제, Windows 예약어 차단, 쌍 파일 탐색 규칙.</summary>
public static class MinutesFileNaming
{
    private static readonly Regex ValidLangSuffixRegex = new(
        @"^[a-z]{2,3}(-[a-z0-9]{2,8})?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TrailingLangSuffixRegex = new(
        @"^(.+)_([a-z]{2,3}(?:-[a-z0-9]{2,8})?|auto)\.txt$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ReservedWindowsNames = BuildReservedWindowsNames();
    private static readonly HashSet<string> WhitelistedPrimaryCodes = BuildWhitelistedLanguageCodes();

    /// <summary>언어 코드를 파일명 접미사로 안전하게 정제한다. 규칙 위반·예약장치명이면 "auto" 반환.</summary>
    public static string SanitizeLangSuffix(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return "auto";
        }

        var normalized = languageCode.Trim().ToLowerInvariant();
        if (normalized == "auto")
        {
            return "auto";
        }

        if (!ValidLangSuffixRegex.IsMatch(normalized) || IsReservedWindowsName(normalized))
        {
            return "auto";
        }

        return normalized;
    }

    /// <summary>파일명(또는 줄기)이 Windows 예약 장치명(CON, PRN, AUX, NUL, COM1~9, LPT1~9)인지 검사한다.</summary>
    public static bool IsReservedWindowsName(string? nameOrFileName)
    {
        if (string.IsNullOrWhiteSpace(nameOrFileName))
        {
            return false;
        }

        var candidate = Path.GetFileName(nameOrFileName.Trim()).TrimEnd('.', ' ');
        var dotIndex = candidate.IndexOf('.');
        var stem = dotIndex >= 0 ? candidate[..dotIndex] : candidate;
        return ReservedWindowsNames.Contains(stem);
    }

    /// <summary>파일명 끝 접미사가 허용 언어코드 화이트리스트에 속하는지 판별한다(_bak 등 제외).</summary>
    public static bool IsWhitelistedLanguageCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var normalized = code.Trim().ToLowerInvariant();
        if (IsReservedWindowsName(normalized))
        {
            return false;
        }

        if (normalized == "auto")
        {
            return true;
        }

        if (!ValidLangSuffixRegex.IsMatch(normalized))
        {
            return false;
        }

        var dashIndex = normalized.IndexOf('-');
        var primary = dashIndex >= 0 ? normalized[..dashIndex] : normalized;
        return WhitelistedPrimaryCodes.Contains(primary);
    }

    /// <summary>선택된 파일명에서 확장자(.txt)와 허용된 언어 접미사(_ko, _en 등)를 제거해 순수 이름 줄기를 얻는다.</summary>
    public static string StripLanguageSuffix(string fileName)
    {
        var nameOnly = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(nameOnly))
        {
            return string.Empty;
        }

        var match = TrailingLangSuffixRegex.Match(nameOnly);
        if (match.Success && IsWhitelistedLanguageCode(match.Groups[2].Value))
        {
            return match.Groups[1].Value;
        }

        return nameOnly.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? nameOnly[..^4]
            : nameOnly;
    }

    /// <summary>열람할 TXT 파일에 대해 1순위 헤더(짝:) 및 2순위 화이트리스트 접미사+헤더로 쌍 파일을 탐색한다.</summary>
    public static MinutesPairMatch FindPair(string selectedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedPath);

        var fullSelectedPath = Path.GetFullPath(selectedPath);
        var directory = Path.GetDirectoryName(fullSelectedPath)
            ?? throw new InvalidOperationException("파일 디렉터리를 확인할 수 없습니다.");
        var selectedName = Path.GetFileName(fullSelectedPath);
        var selectedHeader = IsWithinHeaderScanLimit(fullSelectedPath)
            ? MinutesHeader.TryReadFromFile(fullSelectedPath)
            : null;

        // 1순위: 헤더의 '짝: <fileName>' 검증(경로 순회 차단 + 동일 디렉터리 경계 + 유효 ALI 헤더)
        if (selectedHeader?.PairFileName is { Length: > 0 } rawPairName
            && TryResolveSafeSibling(directory, fullSelectedPath, rawPairName, out var pairByHeader, out var partnerHeaderByHeader))
        {
            return BuildPairedMatch(fullSelectedPath, selectedHeader, pairByHeader, partnerHeaderByHeader);
        }

        // 2순위: 허용 언어 접미사 + 동일 이름 줄기 + 후보 파일의 ALI 원문/번역 헤더 확인
        var selectedMatch = TrailingLangSuffixRegex.Match(selectedName);
        if (selectedMatch.Success
            && IsWhitelistedLanguageCode(selectedMatch.Groups[2].Value)
            && selectedHeader?.Role != MinutesHeaderRole.KoreanOnly)
        {
            var baseStem = selectedMatch.Groups[1].Value;
            var desiredPartnerRole = selectedHeader?.Role switch
            {
                MinutesHeaderRole.Source => MinutesHeaderRole.Target,
                MinutesHeaderRole.Target => MinutesHeaderRole.Source,
                _ => (MinutesHeaderRole?)null,
            };

            string? bestPartnerPath = null;
            MinutesHeader? bestPartnerHeader = null;

            foreach (var candidate in Directory.EnumerateFiles(directory, "*.txt", SearchOption.TopDirectoryOnly))
            {
                var candidateFull = Path.GetFullPath(candidate);
                if (StringComparer.OrdinalIgnoreCase.Equals(candidateFull, fullSelectedPath))
                {
                    continue;
                }

                var candMatch = TrailingLangSuffixRegex.Match(Path.GetFileName(candidateFull));
                if (!candMatch.Success)
                {
                    continue;
                }

                if (!string.Equals(candMatch.Groups[1].Value, baseStem, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var candSuffix = candMatch.Groups[2].Value.ToLowerInvariant();
                if (!IsWhitelistedLanguageCode(candSuffix))
                {
                    continue;
                }

                if (!IsWithinHeaderScanLimit(candidateFull))
                {
                    continue;
                }

                var candHeader = MinutesHeader.TryReadFromFile(candidateFull);
                if (candHeader is null || candHeader.Role is not (MinutesHeaderRole.Source or MinutesHeaderRole.Target))
                {
                    continue;
                }

                if (desiredPartnerRole is not null && candHeader.Role != desiredPartnerRole.Value)
                {
                    continue;
                }

                if (bestPartnerPath is null || candSuffix == "ko")
                {
                    bestPartnerPath = candidateFull;
                    bestPartnerHeader = candHeader;
                    if (candSuffix == "ko")
                    {
                        break;
                    }
                }
            }

            if (bestPartnerPath is not null && bestPartnerHeader is not null)
            {
                return BuildPairedMatch(fullSelectedPath, selectedHeader, bestPartnerPath, bestPartnerHeader);
            }
        }

        // 3순위: _ko.txt 또는 한국어 단독 헤더 -> KoreanOnly
        if (IsKoreanOnlyCandidate(selectedName, selectedHeader))
        {
            return new MinutesPairMatch(
                LeftPath: fullSelectedPath,
                RightPath: null,
                LoadKind: MinutesLoadKind.KoreanOnly,
                SourceLanguageCode: "ko",
                TargetLanguageCode: "ko");
        }

        // 4순위: 접미사 없는 일반 타임스탬프 텍스트 또는 짝 없는 원문 파일
        var standaloneSourceLang = selectedHeader?.LanguageCode is { Length: > 0 } headerLang
            ? SanitizeLangSuffix(headerLang)
            : (selectedMatch.Success && IsWhitelistedLanguageCode(selectedMatch.Groups[2].Value)
                ? SanitizeLangSuffix(selectedMatch.Groups[2].Value)
                : "auto");

        return new MinutesPairMatch(
            LeftPath: fullSelectedPath,
            RightPath: null,
            LoadKind: MinutesLoadKind.StandaloneText,
            SourceLanguageCode: standaloneSourceLang,
            TargetLanguageCode: "ko");
    }

    private static bool TryResolveSafeSibling(
        string directory,
        string selectedFullPath,
        string rawPairFileName,
        out string partnerFullPath,
        out MinutesHeader partnerHeader)
    {
        partnerFullPath = string.Empty;
        partnerHeader = null!;

        var trimmed = rawPairFileName.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed is "." or "..")
        {
            return false;
        }

        // 경로 구분자, 루트 경로, Path.GetFileName 불일치 시 경로 순회 시도로 간주해 즉시 차단한다.
        if (trimmed.IndexOfAny(['/', '\\']) >= 0
            || Path.IsPathRooted(trimmed)
            || !string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
        {
            return false;
        }

        var dirFull = Path.GetFullPath(directory);
        var candidateFull = Path.GetFullPath(Path.Combine(dirFull, trimmed));
        var candidateDir = Path.GetDirectoryName(candidateFull);
        if (!StringComparer.OrdinalIgnoreCase.Equals(candidateDir, dirFull)
            || StringComparer.OrdinalIgnoreCase.Equals(candidateFull, selectedFullPath)
            || !File.Exists(candidateFull))
        {
            return false;
        }

        var header = MinutesHeader.TryReadFromFile(candidateFull);
        if (header is null || header.Role == MinutesHeaderRole.KoreanOnly)
        {
            return false;
        }

        partnerFullPath = candidateFull;
        partnerHeader = header;
        return true;
    }

    private static MinutesPairMatch BuildPairedMatch(
        string selectedPath,
        MinutesHeader? selectedHeader,
        string partnerPath,
        MinutesHeader partnerHeader)
    {
        bool selectedIsRight;
        if (selectedHeader?.Role == MinutesHeaderRole.Target && partnerHeader.Role == MinutesHeaderRole.Source)
        {
            selectedIsRight = true;
        }
        else if (selectedHeader?.Role == MinutesHeaderRole.Source && partnerHeader.Role == MinutesHeaderRole.Target)
        {
            selectedIsRight = false;
        }
        else if (partnerHeader.Role == MinutesHeaderRole.Source)
        {
            selectedIsRight = true;
        }
        else if (partnerHeader.Role == MinutesHeaderRole.Target)
        {
            selectedIsRight = false;
        }
        else
        {
            selectedIsRight = selectedPath.EndsWith("_ko.txt", StringComparison.OrdinalIgnoreCase)
                && !partnerPath.EndsWith("_ko.txt", StringComparison.OrdinalIgnoreCase);
        }

        var leftPath = selectedIsRight ? partnerPath : selectedPath;
        var rightPath = selectedIsRight ? selectedPath : partnerPath;
        var leftHeader = selectedIsRight ? partnerHeader : selectedHeader;
        var rightHeader = selectedIsRight ? selectedHeader : partnerHeader;

        var srcLang = ExtractLanguageFromHeaderOrPath(leftHeader, leftPath, "auto");
        var tgtLang = ExtractLanguageFromHeaderOrPath(rightHeader, rightPath, "ko");

        return new MinutesPairMatch(
            LeftPath: leftPath,
            RightPath: rightPath,
            LoadKind: MinutesLoadKind.Paired,
            SourceLanguageCode: srcLang,
            TargetLanguageCode: tgtLang);
    }

    private static string ExtractLanguageFromHeaderOrPath(MinutesHeader? header, string path, string fallback)
    {
        if (header?.LanguageCode is { Length: > 0 } lang)
        {
            return SanitizeLangSuffix(lang);
        }

        var match = TrailingLangSuffixRegex.Match(Path.GetFileName(path));
        if (match.Success && IsWhitelistedLanguageCode(match.Groups[2].Value))
        {
            return SanitizeLangSuffix(match.Groups[2].Value);
        }

        return fallback;
    }

    private static bool IsWithinHeaderScanLimit(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            return info.Exists && info.Length <= MinutesTextStorage.MaxFileSizeBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsKoreanOnlyCandidate(string fileName, MinutesHeader? header)
    {
        if (header?.Role == MinutesHeaderRole.KoreanOnly)
        {
            return true;
        }

        if (fileName.EndsWith("_ko.txt", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return header?.Role == MinutesHeaderRole.Target
            && string.Equals(header.LanguageCode, "ko", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> BuildReservedWindowsNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
        };

        for (var i = 1; i <= 9; i++)
        {
            set.Add($"COM{i}");
            set.Add($"LPT{i}");
        }

        return set;
    }

    private static HashSet<string> BuildWhitelistedLanguageCodes()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // 주요 2자리 BCP-47 코드 및 특수 코드(오프라인/글로벌라이제이션 무관 보장)
            "ko", "en", "ja", "zh", "de", "fr", "es", "it", "pt", "ru",
            "ar", "hi", "vi", "th", "id", "nl", "pl", "tr", "sv", "da",
            "fi", "no", "nb", "nn", "cs", "el", "he", "uk", "ro", "hu",
            "bg", "hr", "sk", "sl", "sr", "et", "lv", "lt", "ms", "ta",
            "te", "bn", "ur", "fa", "sw", "tl", "ca", "eu", "gl",
            "auto", "src",
            // 알려진 3자리 언어 코드(_bak, _old, _log, _dev 등은 절대 포함하지 않는다)
            "kor", "eng", "jpn", "zho", "deu", "fra", "spa", "ita", "por", "rus",
            "ara", "hin", "vie", "tha", "ind", "fil", "yue", "cmn",
        };

        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
        {
            if (culture.Name.Length == 2)
            {
                set.Add(culture.Name.ToLowerInvariant());
            }

            if (culture.TwoLetterISOLanguageName.Length == 2
                && !string.Equals(culture.TwoLetterISOLanguageName, "iv", StringComparison.OrdinalIgnoreCase))
            {
                set.Add(culture.TwoLetterISOLanguageName.ToLowerInvariant());
            }
        }

        return set;
    }
}

/// <summary>회의록 저장 경로 계산 및 충돌 없는 자동 채번.</summary>
public static class MinutesPathResolver
{
    public const int MaxCollisionAttempts = 10_000;

    /// <summary>기본 회의록 저장 폴더(%UserProfile%\Documents\ALI\Minutes).</summary>
    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ALI", "Minutes");

    /// <summary>설정값 또는 기본 폴더를 반환한다.</summary>
    public static string ResolveDirectory(string? configuredFolderPath) =>
        string.IsNullOrWhiteSpace(configuredFolderPath)
            ? DefaultDirectory
            : configuredFolderPath.Trim();

    /// <summary>기본 파일 접두사(ALI_yyyyMMdd_HHmmss)를 생성한다.</summary>
    public static string BuildDefaultPrefix(DateTimeOffset timestamp) =>
        "ALI_" + timestamp.ToLocalTime().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

    /// <summary>1~2파일 동시 비존재를 확인해 충돌 없는 저장 경로를 산출한다(-2, -3...).</summary>
    public static (string PrimaryPath, string? SecondaryPath) ResolveUniquePaths(
        string directory,
        string basePrefix,
        MinutesLanguageClassification classification)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(classification);

        var safePrefix = NormalizeStem(basePrefix, fallbackTimestamp: DateTimeOffset.Now);
        var (src, tgt) = ResolveSuffixPair(classification);

        for (var attempt = 1; attempt <= MaxCollisionAttempts; attempt++)
        {
            var prefix = attempt == 1 ? safePrefix : $"{safePrefix}-{attempt}";
            if (!classification.IsForeign)
            {
                var single = Path.Combine(directory, $"{prefix}_ko.txt");
                if (!File.Exists(single))
                {
                    return (single, null);
                }
            }
            else
            {
                var primary = Path.Combine(directory, $"{prefix}_{src}.txt");
                var secondary = Path.Combine(directory, $"{prefix}_{tgt}.txt");
                if (!File.Exists(primary) && !File.Exists(secondary))
                {
                    return (primary, secondary);
                }
            }
        }

        throw new IOException("회의록 파일 이름 충돌이 너무 많아 저장 경로를 생성할 수 없습니다.");
    }

    /// <summary>수동 저장 시 사용자가 고른 경로에서 기록될 실제 1~2개 파일 경로를 미리 계산한다.</summary>
    public static (string PrimaryPath, string? SecondaryPath) ResolveTargetPaths(
        string selectedFilePath,
        MinutesLanguageClassification classification)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedFilePath);
        ArgumentNullException.ThrowIfNull(classification);

        var full = Path.GetFullPath(selectedFilePath);
        var directory = Path.GetDirectoryName(full)
            ?? throw new InvalidOperationException("대상 디렉터리를 확인할 수 없습니다.");

        var strippedStem = MinutesFileNaming.StripLanguageSuffix(Path.GetFileName(full));
        var safeStem = NormalizeStem(strippedStem, DateTimeOffset.Now);

        if (!classification.IsForeign)
        {
            return (Path.Combine(directory, $"{safeStem}_ko.txt"), null);
        }

        var (src, tgt) = ResolveSuffixPair(classification);
        return (
            Path.Combine(directory, $"{safeStem}_{src}.txt"),
            Path.Combine(directory, $"{safeStem}_{tgt}.txt"));
    }

    private static (string SourceSuffix, string TargetSuffix) ResolveSuffixPair(MinutesLanguageClassification classification)
    {
        var src = MinutesFileNaming.SanitizeLangSuffix(classification.SourceLanguageCode);
        var tgt = MinutesFileNaming.SanitizeLangSuffix(classification.TargetLanguageCode);
        if (string.Equals(src, tgt, StringComparison.OrdinalIgnoreCase))
        {
            src = string.Equals(tgt, "src", StringComparison.OrdinalIgnoreCase) ? "orig" : "src";
        }

        return (src, tgt);
    }

    private static string NormalizeStem(string? stem, DateTimeOffset fallbackTimestamp)
    {
        var trimmed = (stem ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || MinutesFileNaming.IsReservedWindowsName(trimmed))
        {
            return BuildDefaultPrefix(fallbackTimestamp);
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            sb.Append(Array.IndexOf(invalidChars, c) >= 0 ? '_' : c);
        }

        var sanitized = sb.ToString().TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(sanitized) || MinutesFileNaming.IsReservedWindowsName(sanitized))
        {
            return BuildDefaultPrefix(fallbackTimestamp);
        }

        return sanitized;
    }
}

/// <summary>회의록 TXT 파일의 원자적 UTF-8 BOM 저장, 50MB 가드, 쌍 로드 및 O(N log N) 좌우 싱크.</summary>
public static class MinutesTextStorage
{
    public const long MaxFileSizeBytes = 50L * 1024 * 1024;
    public const string MissingTranslationMarker = "(번역 없음)";
    public const string UnreadableFormatMessage = "회의록 파일 형식을 읽을 수 없습니다.";

    private const string ContinuationPrefix = "  | ";
    private static readonly Encoding Utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    private static readonly Regex IndexedDateTimeLineRegex = new(
        @"^\[(\d+)\]\s+\[(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2})\]\s?(.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex IndexedTimeOnlyLineRegex = new(
        @"^\[(\d+)\]\s+\[(\d{2}:\d{2}:\d{2})\]\s?(.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DateTimeLineRegex = new(
        @"^\[(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2})\]\s?(.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TimeOnlyLineRegex = new(
        @"^\[(\d{2}:\d{2}:\d{2})\]\s?(.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>자막 행 목록을 지정 디렉터리에 충돌 없는 새 파일(1~2개)로 원자 저장한다.</summary>
    public static MinutesSaveResult Save(
        string directory,
        MinutesLanguageClassification classification,
        IReadOnlyList<CaptionRow> rows,
        string? prefix = null,
        DateTimeOffset? sessionStart = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var effectiveStart = ResolveSessionStart(rows, sessionStart);
        var effectivePrefix = string.IsNullOrWhiteSpace(prefix)
            ? MinutesPathResolver.BuildDefaultPrefix(effectiveStart)
            : prefix;
        var (primaryPath, secondaryPath) = MinutesPathResolver.ResolveUniquePaths(directory, effectivePrefix, classification);
        return SaveToPaths(primaryPath, secondaryPath, classification, ToEntries(rows), effectiveStart);
    }

    /// <summary>항목 목록을 지정 디렉터리에 충돌 없는 새 파일(1~2개)로 원자 저장한다.</summary>
    public static MinutesSaveResult Save(
        string directory,
        MinutesLanguageClassification classification,
        IReadOnlyList<MinutesEntry> entries,
        string? prefix = null,
        DateTimeOffset? sessionStart = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var effectiveStart = ResolveSessionStart(entries, sessionStart);
        var effectivePrefix = string.IsNullOrWhiteSpace(prefix)
            ? MinutesPathResolver.BuildDefaultPrefix(effectiveStart)
            : prefix;
        var (primaryPath, secondaryPath) = MinutesPathResolver.ResolveUniquePaths(directory, effectivePrefix, classification);
        return SaveToPaths(primaryPath, secondaryPath, classification, entries, effectiveStart);
    }

    /// <summary>자막 행 목록을 지정 경로(1~2개)에 원자 저장한다.</summary>
    public static MinutesSaveResult SaveToPaths(
        string primaryPath,
        string? secondaryPath,
        MinutesLanguageClassification classification,
        IReadOnlyList<CaptionRow> rows,
        DateTimeOffset? sessionStart = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var effectiveStart = ResolveSessionStart(rows, sessionStart);
        return SaveToPaths(primaryPath, secondaryPath, classification, ToEntries(rows), effectiveStart);
    }

    /// <summary>항목 목록을 지정 경로(1~2개)에 UTF-8 BOM + 원자적 .tmp 교체로 저장한다. 2파일 중 두 번째 실패 시 첫 번째 변경을 롤백한다.</summary>
    public static MinutesSaveResult SaveToPaths(
        string primaryPath,
        string? secondaryPath,
        MinutesLanguageClassification classification,
        IReadOnlyList<MinutesEntry> entries,
        DateTimeOffset? sessionStart = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryPath);
        ArgumentNullException.ThrowIfNull(classification);
        ArgumentNullException.ThrowIfNull(entries);

        var fullPrimary = Path.GetFullPath(primaryPath);
        var fullSecondary = classification.IsForeign && !string.IsNullOrWhiteSpace(secondaryPath)
            ? Path.GetFullPath(secondaryPath)
            : null;

        if (classification.IsForeign && fullSecondary is null)
        {
            throw new ArgumentException("이중언어 저장에는 보조 파일 경로(secondaryPath)가 필요합니다.", nameof(secondaryPath));
        }

        var effectiveStart = ResolveSessionStart(entries, sessionStart);
        var primaryDir = Path.GetDirectoryName(fullPrimary)!;
        Directory.CreateDirectory(primaryDir);
        if (fullSecondary is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullSecondary)!);
        }

        var primaryContent = BuildFileContent(
            entries,
            effectiveStart,
            role: classification.IsForeign ? MinutesHeaderRole.Source : MinutesHeaderRole.KoreanOnly,
            languageCode: classification.IsForeign
                ? MinutesFileNaming.SanitizeLangSuffix(classification.SourceLanguageCode)
                : "ko",
            pairFileName: fullSecondary is not null ? Path.GetFileName(fullSecondary) : null,
            useTargetColumn: false);

        string? secondaryContent = fullSecondary is not null
            ? BuildFileContent(
                entries,
                effectiveStart,
                role: MinutesHeaderRole.Target,
                languageCode: MinutesFileNaming.SanitizeLangSuffix(classification.TargetLanguageCode),
                pairFileName: Path.GetFileName(fullPrimary),
                useTargetColumn: true)
            : null;

        var primaryTmp = $"{fullPrimary}.{Guid.NewGuid():N}.tmp";
        var secondaryTmp = fullSecondary is not null ? $"{fullSecondary}.{Guid.NewGuid():N}.tmp" : null;
        string? primaryBackupTmp = null;
        var primaryExistedBefore = File.Exists(fullPrimary);
        var primaryCommitted = false;

        try
        {
            File.WriteAllText(primaryTmp, primaryContent, Utf8Bom);
            if (secondaryTmp is not null && secondaryContent is not null)
            {
                File.WriteAllText(secondaryTmp, secondaryContent, Utf8Bom);
            }

            if (fullSecondary is not null && primaryExistedBefore)
            {
                // 덮어쓰기 중 2번째 파일이 실패할 경우 1번째 파일도 원상 복구할 수 있도록 백업을 유지한다.
                primaryBackupTmp = $"{fullPrimary}.{Guid.NewGuid():N}.bak.tmp";
                File.Copy(fullPrimary, primaryBackupTmp, overwrite: true);
            }

            File.Move(primaryTmp, fullPrimary, overwrite: true);
            primaryCommitted = true;

            if (fullSecondary is not null && secondaryTmp is not null)
            {
                File.Move(secondaryTmp, fullSecondary, overwrite: true);
            }

            return new MinutesSaveResult(classification, fullPrimary, fullSecondary, entries.Count);
        }
        catch
        {
            if (primaryCommitted)
            {
                try
                {
                    if (primaryExistedBefore && primaryBackupTmp is not null && File.Exists(primaryBackupTmp))
                    {
                        File.Move(primaryBackupTmp, fullPrimary, overwrite: true);
                    }
                    else if (!primaryExistedBefore && File.Exists(fullPrimary))
                    {
                        File.Delete(fullPrimary);
                    }
                }
                catch
                {
                    // best-effort rollback
                }
            }

            throw;
        }
        finally
        {
            TryDeleteFile(primaryTmp);
            TryDeleteFile(secondaryTmp);
            TryDeleteFile(primaryBackupTmp);
        }
    }

    /// <summary>선택된 회의록 TXT 파일을 50MB 상한·쌍 탐색·좌우 싱크를 거쳐 로드한다.</summary>
    public static MinutesLoadResult Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        EnsureWithinSizeLimit(fullPath);

        var match = MinutesFileNaming.FindPair(fullPath);
        EnsureWithinSizeLimit(match.LeftPath);
        if (match.RightPath is not null)
        {
            EnsureWithinSizeLimit(match.RightPath);
        }

        var leftHeader = MinutesHeader.TryReadFromFile(match.LeftPath);
        var leftLines = ParseFileLines(match.LeftPath, leftHeader?.StartedAt);

        if (match.LoadKind == MinutesLoadKind.Paired && match.RightPath is not null)
        {
            var rightHeader = MinutesHeader.TryReadFromFile(match.RightPath);
            var rightLines = ParseFileLines(match.RightPath, rightHeader?.StartedAt ?? leftHeader?.StartedAt);

            if (leftLines.Count == 0 && rightLines.Count == 0)
            {
                throw new InvalidDataException(UnreadableFormatMessage);
            }

            var segments = AlignPair(leftLines, rightLines, match.SourceLanguageCode);
            var classification = new MinutesLanguageClassification(
                IsForeign: true,
                SourceLanguageCode: match.SourceLanguageCode,
                TargetLanguageCode: match.TargetLanguageCode);

            return new MinutesLoadResult(classification, segments, match.LeftPath, match.RightPath);
        }

        if (leftLines.Count == 0)
        {
            throw new InvalidDataException(UnreadableFormatMessage);
        }

        if (match.LoadKind == MinutesLoadKind.KoreanOnly)
        {
            var segments = BuildStandaloneSegments(leftLines, sourceLanguage: "ko");

            return new MinutesLoadResult(
                new MinutesLanguageClassification(IsForeign: false, "ko", "ko"),
                segments,
                match.LeftPath,
                SecondaryPath: null);
        }

        // StandaloneText (접미사 없는 외부 타임스탬프 텍스트 또는 짝 파일이 유실된 단독 파일)
        var hintLang = leftHeader?.LanguageCode is { Length: > 0 } hl ? hl : null;
        var standaloneSegments = BuildStandaloneSegments(leftLines, sourceLanguage: hintLang);

        var rowsForClassify = new List<CaptionRow>(standaloneSegments.Count);
        foreach (var seg in standaloneSegments)
        {
            rowsForClassify.Add(new CaptionRow(seg));
        }

        var inferredClassification = leftHeader?.Role == MinutesHeaderRole.Source
            ? MinutesLanguageResolver.Classify(match.SourceLanguageCode, "ko", rowsForClassify)
            : MinutesLanguageResolver.Classify(string.Empty, "ko", rowsForClassify);

        return new MinutesLoadResult(inferredClassification, standaloneSegments, match.LeftPath, SecondaryPath: null);
    }

    /// <summary>예외 대신 성공 여부와 사용자 안내 메시지를 반환하는 로드 메서드.</summary>
    public static bool TryLoad(string path, out MinutesLoadResult? result, out string? errorMessage)
    {
        try
        {
            result = Load(path);
            errorMessage = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            result = null;
            errorMessage = ex is InvalidDataException ? ex.Message : UnreadableFormatMessage;
            return false;
        }
    }

    /// <summary>원문·번역 행을 1차 SyncKey(큐 소비), 2차 O(N log N) 투포인터 ±2초, 3차 잔여 병합으로 정렬해 세그먼트를 생성한다.</summary>
    public static IReadOnlyList<CaptionSegment> AlignPair(
        IReadOnlyList<MinutesLine> leftLines,
        IReadOnlyList<MinutesLine> rightLines,
        string? sourceLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(leftLines);
        ArgumentNullException.ThrowIfNull(rightLines);

        if (leftLines.Count == 0 && rightLines.Count == 0)
        {
            throw new InvalidDataException(UnreadableFormatMessage);
        }

        var leftUsed = new bool[leftLines.Count];
        var rightUsed = new bool[rightLines.Count];
        var aligned = new List<AlignedItem>(leftLines.Count + rightLines.Count);

        // 1차 매칭: SyncKey 일치 1:1 매칭 (중복 SyncKey도 큐 소비로 순서 보존)
        var rightQueues = new Dictionary<int, Queue<int>>();
        for (var j = 0; j < rightLines.Count; j++)
        {
            if (rightLines[j].SyncKey is int rk)
            {
                if (!rightQueues.TryGetValue(rk, out var queue))
                {
                    queue = new Queue<int>();
                    rightQueues[rk] = queue;
                }

                queue.Enqueue(j);
            }
        }

        for (var i = 0; i < leftLines.Count; i++)
        {
            if (leftLines[i].SyncKey is int lk
                && rightQueues.TryGetValue(lk, out var queue)
                && queue.Count > 0)
            {
                var j = queue.Dequeue();
                leftUsed[i] = true;
                rightUsed[j] = true;
                aligned.Add(new AlignedItem(
                    Timestamp: leftLines[i].Timestamp,
                    LeftIndex: i,
                    RightIndex: j,
                    SourceText: leftLines[i].Text,
                    TargetText: NormalizeTargetText(rightLines[j].Text)));
            }
        }

        // 2차 매칭: 미매칭 잔여 항목을 타임스탬프 오름차순 정렬 후 O(N log N) 투포인터로 ±2초 최근접 매칭
        var remLeft = new List<int>();
        for (var i = 0; i < leftLines.Count; i++)
        {
            if (!leftUsed[i])
            {
                remLeft.Add(i);
            }
        }

        var remRight = new List<int>();
        for (var j = 0; j < rightLines.Count; j++)
        {
            if (!rightUsed[j])
            {
                remRight.Add(j);
            }
        }

        remLeft.Sort((a, b) =>
        {
            var cmp = leftLines[a].Timestamp.CompareTo(leftLines[b].Timestamp);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });
        remRight.Sort((a, b) =>
        {
            var cmp = rightLines[a].Timestamp.CompareTo(rightLines[b].Timestamp);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        var maxDelta = TimeSpan.FromSeconds(2);
        var li = 0;
        var ri = 0;
        while (li < remLeft.Count && ri < remRight.Count)
        {
            var leftIdx = remLeft[li];
            var rightIdx = remRight[ri];
            var tL = leftLines[leftIdx].Timestamp;
            var tR = rightLines[rightIdx].Timestamp;
            var signedDiff = tR - tL;

            if (signedDiff < -maxDelta)
            {
                ri++;
                continue;
            }

            if (signedDiff > maxDelta)
            {
                li++;
                continue;
            }

            var absDiff = signedDiff.Duration();

            // 다음 왼쪽 항목이 현재 오른쪽 항목과 더 가깝고 자체적인 다음 오른쪽 짝이 더 가깝지 않다면 왼쪽을 전진시켜 교차 오매칭을 방지한다.
            if (tR > tL && li + 1 < remLeft.Count)
            {
                var nextLeftTs = leftLines[remLeft[li + 1]].Timestamp;
                var nextDiff = (tR - nextLeftTs).Duration();
                if (nextDiff < absDiff)
                {
                    var nextLeftPrefersNextRight = ri + 1 < remRight.Count
                        && (rightLines[remRight[ri + 1]].Timestamp - nextLeftTs).Duration() <= nextDiff;
                    if (!nextLeftPrefersNextRight)
                    {
                        li++;
                        continue;
                    }
                }
            }

            // 대칭적으로 다음 오른쪽 항목이 현재 왼쪽 항목과 더 가까우면 오른쪽을 전진시킨다.
            if (tL > tR && ri + 1 < remRight.Count)
            {
                var nextRightTs = rightLines[remRight[ri + 1]].Timestamp;
                var nextDiff = (tL - nextRightTs).Duration();
                if (nextDiff < absDiff)
                {
                    var nextRightPrefersNextLeft = li + 1 < remLeft.Count
                        && (leftLines[remLeft[li + 1]].Timestamp - nextRightTs).Duration() <= nextDiff;
                    if (!nextRightPrefersNextLeft)
                    {
                        ri++;
                        continue;
                    }
                }
            }

            leftUsed[leftIdx] = true;
            rightUsed[rightIdx] = true;
            aligned.Add(new AlignedItem(
                Timestamp: tL,
                LeftIndex: leftIdx,
                RightIndex: rightIdx,
                SourceText: leftLines[leftIdx].Text,
                TargetText: NormalizeTargetText(rightLines[rightIdx].Text)));
            li++;
            ri++;
        }

        // 3차: 미소비 단독 항목 병합 및 시간/순번 순 정렬
        for (var i = 0; i < leftLines.Count; i++)
        {
            if (!leftUsed[i])
            {
                aligned.Add(new AlignedItem(
                    Timestamp: leftLines[i].Timestamp,
                    LeftIndex: i,
                    RightIndex: int.MaxValue,
                    SourceText: leftLines[i].Text,
                    TargetText: null));
            }
        }

        for (var j = 0; j < rightLines.Count; j++)
        {
            if (!rightUsed[j])
            {
                aligned.Add(new AlignedItem(
                    Timestamp: rightLines[j].Timestamp,
                    LeftIndex: int.MaxValue,
                    RightIndex: j,
                    SourceText: string.Empty,
                    TargetText: NormalizeTargetText(rightLines[j].Text)));
            }
        }

        aligned.Sort((a, b) =>
        {
            var cmp = a.Timestamp.CompareTo(b.Timestamp);
            if (cmp != 0) return cmp;
            cmp = a.LeftIndex.CompareTo(b.LeftIndex);
            if (cmp != 0) return cmp;
            return a.RightIndex.CompareTo(b.RightIndex);
        });

        var segments = new List<CaptionSegment>(aligned.Count);
        for (var i = 0; i < aligned.Count; i++)
        {
            var item = aligned[i];
            segments.Add(new CaptionSegment
            {
                SentenceId = $"M-{i + 1:D4}",
                SourceText = item.SourceText,
                SourceState = CaptionState.Final,
                TargetText = item.TargetText,
                TranslationState = item.TargetText is null ? TranslationState.NotProvided : TranslationState.Final,
                SourceLanguage = sourceLanguage,
                UpdatedAt = item.Timestamp,
            });
        }

        return segments;
    }

    /// <summary>문자열 본문에서 ALI 행과 외부 [HH:mm:ss] 행, "  | " 멀티라인 연속 행을 파싱한다.</summary>
    public static IReadOnlyList<MinutesLine> ParseLines(string content, DateTimeOffset? defaultStart = null)
    {
        ArgumentNullException.ThrowIfNull(content);

        using var reader = new StringReader(content);
        return ParseLines(reader, defaultStart);
    }

    private static List<MinutesLine> ParseFileLines(string path, DateTimeOffset? headerStart)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return ParseLines(reader, headerStart);
    }

    private static List<MinutesLine> ParseLines(TextReader reader, DateTimeOffset? headerStart)
    {
        var results = new List<MinutesLine>();
        var currentDate = (headerStart?.LocalDateTime ?? DateTime.Today).Date;
        DateTime? prevTimeOnlyLocal = null;

        int? currentSyncKey = null;
        DateTimeOffset currentTimestamp = default;
        StringBuilder? currentText = null;

        void FlushCurrent()
        {
            if (currentText is null)
            {
                return;
            }

            results.Add(new MinutesLine(currentSyncKey, currentTimestamp, currentText.ToString()));
            currentSyncKey = null;
            currentText = null;
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (currentText is not null && line.StartsWith(ContinuationPrefix, StringComparison.Ordinal))
            {
                currentText.Append('\n').Append(line[ContinuationPrefix.Length..]);
                continue;
            }

            if (line.Length == 0 || line[0] == '#')
            {
                FlushCurrent();
                continue;
            }

            if (TryMatchEntryLine(line, ref currentDate, ref prevTimeOnlyLocal, out var syncKey, out var ts, out var text))
            {
                FlushCurrent();
                currentSyncKey = syncKey;
                currentTimestamp = ts;
                currentText = new StringBuilder(text);
            }
            else
            {
                // 형식에 맞지 않는 일반 텍스트 줄은 레코드로 취급하지 않고 현재 레코드만 종결한다.
                FlushCurrent();
            }
        }

        FlushCurrent();
        return results;
    }

    private static bool TryMatchEntryLine(
        string line,
        ref DateTime currentDate,
        ref DateTime? prevTimeOnlyLocal,
        out int? syncKey,
        out DateTimeOffset timestamp,
        out string text)
    {
        var indexedDateMatch = IndexedDateTimeLineRegex.Match(line);
        if (indexedDateMatch.Success
            && int.TryParse(indexedDateMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedKey1)
            && DateTime.TryParseExact(
                indexedDateMatch.Groups[2].Value,
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var dt1))
        {
            syncKey = parsedKey1;
            timestamp = ToLocalOffset(dt1);
            currentDate = dt1.Date;
            text = indexedDateMatch.Groups[3].Value;
            return true;
        }

        var indexedTimeMatch = IndexedTimeOnlyLineRegex.Match(line);
        if (indexedTimeMatch.Success
            && int.TryParse(indexedTimeMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedKey2)
            && TimeSpan.TryParseExact(indexedTimeMatch.Groups[2].Value, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var tod2))
        {
            var dt2 = AdvanceMonotonicTimeOnly(tod2, ref currentDate, ref prevTimeOnlyLocal);
            syncKey = parsedKey2;
            timestamp = ToLocalOffset(dt2);
            text = indexedTimeMatch.Groups[3].Value;
            return true;
        }

        var dateLineMatch = DateTimeLineRegex.Match(line);
        if (dateLineMatch.Success
            && DateTime.TryParseExact(
                dateLineMatch.Groups[1].Value,
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var dt3))
        {
            syncKey = null;
            timestamp = ToLocalOffset(dt3);
            currentDate = dt3.Date;
            text = dateLineMatch.Groups[2].Value;
            return true;
        }

        var timeOnlyMatch = TimeOnlyLineRegex.Match(line);
        if (timeOnlyMatch.Success
            && TimeSpan.TryParseExact(timeOnlyMatch.Groups[1].Value, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var tod4))
        {
            var dt4 = AdvanceMonotonicTimeOnly(tod4, ref currentDate, ref prevTimeOnlyLocal);
            syncKey = null;
            timestamp = ToLocalOffset(dt4);
            text = timeOnlyMatch.Groups[2].Value;
            return true;
        }

        syncKey = null;
        timestamp = default;
        text = string.Empty;
        return false;
    }

    private static DateTime AdvanceMonotonicTimeOnly(
        TimeSpan tod,
        ref DateTime currentDate,
        ref DateTime? prevTimeOnlyLocal)
    {
        var candidate = currentDate + tod;
        if (prevTimeOnlyLocal is { } prev && candidate < prev)
        {
            currentDate = currentDate.AddDays(1);
            candidate = currentDate + tod;
        }

        prevTimeOnlyLocal = candidate;
        return candidate;
    }

    private static DateTimeOffset ToLocalOffset(DateTime localDateTime)
    {
        var unspecified = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
    }

    private static List<CaptionSegment> BuildStandaloneSegments(IReadOnlyList<MinutesLine> lines, string? sourceLanguage)
    {
        var segments = new List<CaptionSegment>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var text = string.Equals(line.Text, MissingTranslationMarker, StringComparison.Ordinal)
                ? string.Empty
                : line.Text;

            segments.Add(new CaptionSegment
            {
                SentenceId = $"M-{i + 1:D4}",
                SourceText = text,
                SourceState = CaptionState.Final,
                TargetText = null,
                TranslationState = TranslationState.NotProvided,
                SourceLanguage = sourceLanguage,
                UpdatedAt = line.Timestamp,
            });
        }

        return segments;
    }

    private static string? NormalizeTargetText(string text) =>
        string.Equals(text, MissingTranslationMarker, StringComparison.Ordinal) ? null : text;

    private static void EnsureWithinSizeLimit(string fullPath)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("회의록 파일을 찾을 수 없습니다.", fullPath);
        }

        if (info.Length > MaxFileSizeBytes)
        {
            throw new InvalidDataException("회의록 파일 크기가 50MB 상한을 초과하여 열 수 없습니다.");
        }
    }

    private static string BuildFileContent(
        IReadOnlyList<MinutesEntry> entries,
        DateTimeOffset sessionStart,
        MinutesHeaderRole role,
        string languageCode,
        string? pairFileName,
        bool useTargetColumn)
    {
        var sb = new StringBuilder();
        var startStr = sessionStart.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var kindLabel = role switch
        {
            MinutesHeaderRole.Source => $"원문 ({languageCode})",
            MinutesHeaderRole.Target => $"번역 ({languageCode})",
            _ => $"한국어 단독 ({languageCode})",
        };

        sb.Append("# Auto Language Interpreter (ALI) | 시작: ")
            .Append(startStr)
            .Append(" | 구분: ")
            .Append(kindLabel);

        if (!string.IsNullOrEmpty(pairFileName))
        {
            sb.Append(" | 짝: ").Append(Path.GetFileName(pairFileName));
        }

        sb.AppendLine();

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var syncKey = entry.SyncKey > 0 ? entry.SyncKey : i + 1;
            var ts = (entry.Timestamp ?? sessionStart).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            var rawText = useTargetColumn
                ? (string.IsNullOrWhiteSpace(entry.TargetText) ? MissingTranslationMarker : entry.TargetText)
                : entry.SourceText;

            var normalized = (rawText ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var lines = normalized.Split('\n');

            sb.Append('[')
                .Append(syncKey.ToString("D4", CultureInfo.InvariantCulture))
                .Append("] [")
                .Append(ts)
                .Append("] ")
                .AppendLine(lines[0]);

            for (var lineIdx = 1; lineIdx < lines.Length; lineIdx++)
            {
                sb.Append(ContinuationPrefix).AppendLine(lines[lineIdx]);
            }
        }

        return sb.ToString();
    }

    /// <summary>자막 행 목록을 불변 회의록 항목 스냅샷 목록으로 변환한다.</summary>
    public static List<MinutesEntry> ToEntries(IReadOnlyList<CaptionRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var entries = new List<MinutesEntry>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var hasTarget = row.TranslationState is TranslationState.Partial or TranslationState.Final
                && !string.IsNullOrWhiteSpace(row.TargetText);
            entries.Add(new MinutesEntry(
                SyncKey: i + 1,
                Timestamp: (row.SourceFinalizedAt ?? row.UpdatedAt).ToLocalTime(),
                SourceText: row.SourceText,
                TargetText: hasTarget ? row.TargetText : null));
        }

        return entries;
    }

    private static DateTimeOffset ResolveSessionStart(IReadOnlyList<CaptionRow> rows, DateTimeOffset? sessionStart)
    {
        if (sessionStart is { } explicitStart)
        {
            return explicitStart;
        }

        return rows.Count > 0
            ? (rows[0].SourceFinalizedAt ?? rows[0].UpdatedAt)
            : DateTimeOffset.Now;
    }

    private static DateTimeOffset ResolveSessionStart(IReadOnlyList<MinutesEntry> entries, DateTimeOffset? sessionStart)
    {
        if (sessionStart is { } explicitStart)
        {
            return explicitStart;
        }

        return entries.Count > 0 && entries[0].Timestamp is { } firstTs
            ? firstTs
            : DateTimeOffset.Now;
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private readonly record struct AlignedItem(
        DateTimeOffset Timestamp,
        int LeftIndex,
        int RightIndex,
        string SourceText,
        string? TargetText);
}

internal enum MinutesHeaderRole
{
    Unknown,
    KoreanOnly,
    Source,
    Target,
}

internal sealed record MinutesHeader(
    DateTimeOffset? StartedAt,
    MinutesHeaderRole Role,
    string? LanguageCode,
    string? PairFileName)
{
    private const string HeaderPrefix = "# Auto Language Interpreter (ALI)";
    private const int MaxHeaderScanBytes = 4096;
    private static readonly Regex RoleLangRegex = new(
        @"^(원문|번역|한국어 단독)\s*\(([^)]+)\)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static MinutesHeader? TryReadFromFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MaxHeaderScanBytes];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var read = fs.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead == 0)
            {
                return null;
            }

            using var ms = new MemoryStream(buffer, 0, totalRead, writable: false);
            using var reader = new StreamReader(ms, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            for (var i = 0; i < 5; i++)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    return null;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                return TryParse(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }

        return null;
    }

    public static MinutesHeader? TryParse(string line)
    {
        if (!line.StartsWith(HeaderPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        DateTimeOffset? startedAt = null;
        var role = MinutesHeaderRole.Unknown;
        string? lang = null;
        string? pairFileName = null;

        var parts = line.Split('|', StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.StartsWith("시작:", StringComparison.Ordinal))
            {
                var raw = part["시작:".Length..].Trim();
                if (DateTime.TryParseExact(raw, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                {
                    var unspecified = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
                    startedAt = new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
                }
            }
            else if (part.StartsWith("구분:", StringComparison.Ordinal))
            {
                var raw = part["구분:".Length..].Trim();
                var m = RoleLangRegex.Match(raw);
                if (m.Success)
                {
                    role = m.Groups[1].Value switch
                    {
                        "원문" => MinutesHeaderRole.Source,
                        "번역" => MinutesHeaderRole.Target,
                        "한국어 단독" => MinutesHeaderRole.KoreanOnly,
                        _ => MinutesHeaderRole.Unknown,
                    };
                    lang = m.Groups[2].Value.Trim();
                }
            }
            else if (part.StartsWith("짝:", StringComparison.Ordinal))
            {
                pairFileName = part["짝:".Length..].Trim();
            }
        }

        return new MinutesHeader(startedAt, role, lang, pairFileName);
    }
}
