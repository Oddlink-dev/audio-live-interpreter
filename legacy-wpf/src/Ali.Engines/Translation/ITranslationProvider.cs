namespace Ali.Engines.Translation;

/// <summary>로컬 STT 원문을 대상 언어로 번역하는 엔진 인터페이스.</summary>
public interface ITranslationProvider
{
    string Name { get; }
    bool IsEnabled { get; }
    bool SendsDataExternally { get; }
    Task<string?> TranslateAsync(string sourceText, string? sourceLanguage,
                                 string targetLanguage, CancellationToken ct);
}

/// <summary>번역 엔진이 선택되지 않았을 때 사용하는 비활성 기본 구현.</summary>
public sealed class NullTranslationProvider : ITranslationProvider
{
    public static NullTranslationProvider Instance { get; } = new();

    public string Name => "번역 미선택";
    public bool IsEnabled => false;
    public bool SendsDataExternally => false;

    public Task<string?> TranslateAsync(string sourceText, string? sourceLanguage,
                                        string targetLanguage, CancellationToken ct)
        => Task.FromResult<string?>(null);
}
