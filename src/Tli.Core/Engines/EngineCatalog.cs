namespace Tli.Core.Engines;

/// <summary>엔진 목록 한 항목. IsSupported=false는 목록에만 보이고 실행되지 않는다.</summary>
public sealed record EngineOption(string Id, string DisplayName, bool IsSupported)
{
    /// <summary>접근성: 콤보 상자 항목의 이름(UI Automation)이 레코드 덤프가 아니라 표시 이름이 되게 한다(A5).</summary>
    public override string ToString() => DisplayName;
}

/// <summary>
/// 등록형 엔진 목록(R17). Tli.Core는 Tli.Engines를 참조하지 않는다 — 앱이 시작할 때 등록한다(순환 방지).
/// </summary>
public sealed class EngineCatalog
{
    private readonly List<EngineOption> _options = new();
    private readonly Dictionary<string, Func<ISpeechProvider>?> _factories = new(StringComparer.Ordinal);

    /// <summary>등록 순서.</summary>
    public IReadOnlyList<EngineOption> All => _options.AsReadOnly();

    /// <summary>같은 Id면 자리를 유지한 채 교체한다. IsSupported와 factory 유무가 어긋나면 ArgumentException.</summary>
    public void Register(EngineOption option, Func<ISpeechProvider>? factory)
    {
        if (option.IsSupported != (factory is not null))
        {
            throw new ArgumentException("IsSupported와 factory 유무가 일치해야 합니다.", nameof(option));
        }

        var index = _options.FindIndex(existing => existing.Id == option.Id);
        if (index >= 0)
        {
            _options[index] = option;
        }
        else
        {
            _options.Add(option);
        }

        _factories[option.Id] = factory;
    }

    /// <summary>미등록·미지원이면 NotSupportedException.</summary>
    public ISpeechProvider Create(string id)
    {
        if (!_factories.TryGetValue(id, out var factory) || factory is null)
        {
            throw new NotSupportedException($"지원하지 않는 엔진입니다: {id}");
        }

        return factory();
    }

    public static EngineCatalog CreateDefault()
    {
        var catalog = new EngineCatalog();
        catalog.Register(new EngineOption("fake", "가짜 엔진 (테스트)", true), () => FakeSpeechProvider.CreateDemo());
        catalog.Register(new EngineOption("soniox", "Soniox (미지원)", false), null);
        catalog.Register(new EngineOption("whisper", "Whisper (미지원)", false), null);
        catalog.Register(new EngineOption("compare", "비교 모드 (미지원)", false), null);
        catalog.Register(new EngineOption("cohere", "Cohere Transcribe 2 (미지원 · 검증 예정)", false), null);
        return catalog;
    }
}
