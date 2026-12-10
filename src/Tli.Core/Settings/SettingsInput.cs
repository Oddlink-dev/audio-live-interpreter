using System.Text.RegularExpressions;

namespace Tli.Core.Settings;

/// <summary>설정 창 입력 정규화. 잘못된 값은 저장하지 않고 호출자가 고정 문구로 안내한다.</summary>
public static partial class SettingsInput
{
    public const string DefaultSonioxModel = "stt-rt-v6";
    public const double MinFontSize = 12;   // AppSettings.CaptionFontSize 범위 12~40, 단계 2
    public const double MaxFontSize = 40;
    public const double FontStep = 2;
    public const string InvalidLanguageHint = "언어 힌트는 en, ja, ko 같은 언어 코드로 입력하세요(비우면 자동).";
    public const string InvalidModelName = "모델명은 영문·숫자·점·밑줄·하이픈만 쓸 수 있습니다.";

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
}
