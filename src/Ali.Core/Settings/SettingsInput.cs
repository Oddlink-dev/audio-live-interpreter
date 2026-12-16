using System.Security;
using System.Text.RegularExpressions;

namespace Ali.Core.Settings;

/// <summary>설정 창 입력 정규화. 잘못된 값은 저장하지 않고 호출자가 고정 문구로 안내한다.</summary>
public static partial class SettingsInput
{
    public const string DefaultSonioxModel = "stt-rt-v6";
    public const string DefaultRemoteServerUrl = "ws://100.92.119.24:8790/ws/transcribe";
    public const double MinFontSize = 12;   // AppSettings.CaptionFontSize 범위 12~40, 단계 2
    public const double MaxFontSize = 40;
    public const double FontStep = 2;
    public const string InvalidLanguageHint = "언어 힌트는 en, ja, ko 같은 언어 코드로 입력하세요(비우면 자동).";
    public const string InvalidModelName = "모델명은 영문·숫자·점·밑줄·하이픈만 쓸 수 있습니다.";
    public const string InvalidMinutesFolder = "회의록 저장 폴더는 올바른 전체 경로로 입력하세요(비우면 기본 폴더).";
    public const string InvalidRemoteServerUrl = "원격 서버 주소는 ws:// 또는 wss://로 시작하는 올바른 주소로 입력하세요(비우면 기본 주소).";

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private static readonly char[] DirectorySeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$")]
    private static partial Regex LanguageRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex ModelRegex();

    /// <summary>비어 있으면 "" (자동). 형식이 틀리면 false.</summary>
    public static bool TryNormalizeLanguageHint(string? input, out string value)
    {
        value = (input ?? string.Empty).Trim();
        if (value.Length == 0) return true;
        if (!LanguageRegex().IsMatch(value)) return false;
        value = value.ToLowerInvariant();
        return true;
    }

    /// <summary>비어 있으면 기본 모델명. 형식이 틀리면 false.</summary>
    public static bool TryNormalizeModelName(string? input, out string value)
    {
        value = (input ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            value = DefaultSonioxModel;
            return true;
        }

        return ModelRegex().IsMatch(value);
    }

    /// <summary>비어 있으면 null(미지정). 경로 존재 여부는 시작 시 점검한다.</summary>
    public static string? NormalizePath(string? input)
    {
        var trimmed = (input ?? string.Empty).Trim().Trim('"');
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>비어 있으면 null(기본 폴더 사용). 전체 경로가 아니거나 금지 문자·예약어·기존 파일이면 false.</summary>
    public static bool TryNormalizeDirectoryPath(string? input, out string? normalized)
    {
        normalized = null;
        var candidate = (input ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return true;
        }

        if (IsDeviceNamespacePath(candidate) || !Path.IsPathFullyQualified(candidate))
        {
            return false;
        }

        if (!HasValidSegmentsAfterRoot(candidate, allowDotNavigation: true))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return false;
        }

        if (IsDeviceNamespacePath(fullPath) || !Path.IsPathFullyQualified(fullPath))
        {
            return false;
        }

        if (!HasValidUncRoot(fullPath) || !HasValidSegmentsAfterRoot(fullPath, allowDotNavigation: false))
        {
            return false;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        if (File.Exists(trimmed))
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }

    /// <summary>비어 있으면 기본 원격 서버 URL. ws:// 또는 wss:// 절대 URI(호스트 필수)가 아니면 false.</summary>
    public static bool TryNormalizeWebSocketUrl(string? input, out string normalized)
    {
        var candidate = (input ?? string.Empty).Trim();
        if (candidate.Length == 0)
        {
            normalized = DefaultRemoteServerUrl;
            return true;
        }

        if (candidate.Any(char.IsWhiteSpace)
            || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("ws" or "wss")
            || string.IsNullOrWhiteSpace(uri.Host)
            || uri.HostNameType == UriHostNameType.Unknown)
        {
            normalized = string.Empty;
            return false;
        }

        normalized = uri.AbsoluteUri;
        return true;
    }

    private static bool IsDeviceNamespacePath(string path) =>
        path.StartsWith(@"\\.\", StringComparison.Ordinal)
        || path.StartsWith(@"\\?\", StringComparison.Ordinal)
        || path.StartsWith("//./", StringComparison.Ordinal)
        || path.StartsWith("//?/", StringComparison.Ordinal);

    private static bool HasValidUncRoot(string fullPath)
    {
        if (!fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var parts = root.Split(DirectorySeparators, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts.All(IsValidDirectorySegment);
    }

    private static bool HasValidSegmentsAfterRoot(string path, bool allowDotNavigation)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var remainder = path[root.Length..];
        foreach (var segment in remainder.Split(DirectorySeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (allowDotNavigation && segment is "." or "..")
            {
                continue;
            }

            if (!IsValidDirectorySegment(segment))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidDirectorySegment(string segment)
    {
        if (segment.Length == 0) return false;
        if (segment.IndexOfAny(InvalidFileNameChars) >= 0) return false;
        if (segment[^1] is ' ' or '.') return false;

        var dotIndex = segment.IndexOf('.');
        var baseName = dotIndex >= 0 ? segment[..dotIndex] : segment;
        return !ReservedDeviceNames.Contains(baseName);
    }
}
