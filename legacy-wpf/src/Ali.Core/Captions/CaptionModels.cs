using System.ComponentModel;
using System.Globalization;

namespace Ali.Core.Captions;

/// <summary>원문 인식 상태. Interrupted는 엔진 정지로 종결된 상태다(R10).</summary>
public enum CaptionState { Partial, Final, Interrupted }

/// <summary>번역 상태(R4). Interrupted는 엔진 정지로 종결된 상태다(R10).</summary>
public enum TranslationState { NotProvided, Pending, Partial, Final, Interrupted }

/// <summary>문장 하나의 갱신 내용. 선택 필드는 init으로만 추가한다.</summary>
public sealed record CaptionSegment
{
    public required string SentenceId { get; init; }
    public required string SourceText { get; init; }
    public required CaptionState SourceState { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    /// <summary>TranslationState가 Partial/Final일 때만 non-null.</summary>
    public string? TargetText { get; init; }
    public TranslationState TranslationState { get; init; } = TranslationState.NotProvided;
    /// <summary>원문 언어 코드(예: "en", "ko"). 미지정·감지 전이면 null.</summary>
    public string? SourceLanguage { get; init; }
    /// <summary>결과를 낸 엔진 이름(R5·R7).</summary>
    public string? EngineName { get; init; }
    /// <summary>AudioChunk.CapturedAt과 같은 세션 시계 기준(R5).</summary>
    public TimeSpan? AudioStart { get; init; }
    public TimeSpan? AudioEnd { get; init; }
}

/// <summary>ReplacesIds가 비어 있으면 Segments를 각각 upsert하고, 있으면 해당 행들을 Segments로 교체한다.</summary>
public sealed record CaptionUpdate(IReadOnlyList<CaptionSegment> Segments, IReadOnlyList<string> ReplacesIds)
{
    public static CaptionUpdate Upsert(params CaptionSegment[] segments) => new(segments, Array.Empty<string>());

    public static CaptionUpdate Replace(IReadOnlyList<string> replacesIds, params CaptionSegment[] segments) =>
        new(segments, replacesIds);

    /// <summary>SourceState가 Final이고 AudioEnd가 있는 세그먼트 중 arrivedAt − AudioEnd의 최댓값. 없으면 null(R5).</summary>
    public TimeSpan? FinalLatency(TimeSpan arrivedAt)
    {
        TimeSpan? latest = null;
        foreach (var segment in Segments)
        {
            if (segment.SourceState != CaptionState.Final || segment.AudioEnd is not { } audioEnd)
            {
                continue;
            }

            var latency = arrivedAt - audioEnd;
            if (latest is null || latency > latest)
            {
                latest = latency;
            }
        }

        return latest;
    }
}

/// <summary>자막 목록의 한 행. 문장 ID 하나를 나타내며 원문·번역 상태를 따로 가진다.</summary>
public sealed class CaptionRow : INotifyPropertyChanged
{
    public CaptionRow(CaptionSegment segment)
    {
        SentenceId = segment.SentenceId;
        SourceText = segment.SourceText;
        SourceState = segment.SourceState;
        TargetText = segment.TargetText;
        TranslationState = segment.TranslationState;
        SourceLanguage = segment.SourceLanguage;
        EngineName = segment.EngineName;
        AudioStart = segment.AudioStart;
        AudioEnd = segment.AudioEnd;
        UpdatedAt = segment.UpdatedAt;
        SourceFinalizedAt = segment.SourceState == CaptionState.Final ? segment.UpdatedAt : null;
        TranslationFinalizedAt = segment.TranslationState == TranslationState.Final ? segment.UpdatedAt : null;
        SourceLabel = ComposeSourceLabel();
        TargetLabel = ComposeTargetLabel();
        CompareLabel = ComposeCompareLabel();
    }

    /// <summary>불변. ID가 바뀌면 행 자체를 교체한다.</summary>
    public string SentenceId { get; }
    public string SourceText { get; private set; }
    public CaptionState SourceState { get; private set; }
    public string? TargetText { get; private set; }
    public TranslationState TranslationState { get; private set; }
    public string? SourceLanguage { get; private set; }
    public string? EngineName { get; private set; }
    public TimeSpan? AudioStart { get; private set; }
    public TimeSpan? AudioEnd { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    /// <summary>원문이 Final로 바뀐 시각. 이후 번역이 도착해도 바뀌지 않는다.</summary>
    public DateTimeOffset? SourceFinalizedAt { get; private set; }
    /// <summary>번역이 Final로 바뀐 시각.</summary>
    public DateTimeOffset? TranslationFinalizedAt { get; private set; }
    public string SourceLabel { get; private set; }
    public string TargetLabel { get; private set; }
    /// <summary>비교 모드 행 머리글: 엔진명 · 시각 · 부분/확정(FR-012, AC-05).</summary>
    public string CompareLabel { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>UpdatedAt을 뺀 내용 필드가 모두 같으면 false이고 이벤트를 내지 않는다. 다르면 바뀐 속성마다 이벤트를 낸다.</summary>
    internal bool ApplyFrom(CaptionSegment segment)
    {
        if (SourceText == segment.SourceText
            && SourceState == segment.SourceState
            && TargetText == segment.TargetText
            && TranslationState == segment.TranslationState
            && SourceLanguage == segment.SourceLanguage
            && EngineName == segment.EngineName
            && AudioStart == segment.AudioStart
            && AudioEnd == segment.AudioEnd)
        {
            return false;
        }

        var changed = new List<string>();
        if (SourceText != segment.SourceText) { SourceText = segment.SourceText; changed.Add(nameof(SourceText)); }
        if (SourceState != segment.SourceState)
        {
            SourceState = segment.SourceState;
            SourceFinalizedAt = SourceState == CaptionState.Final ? segment.UpdatedAt : null;
            changed.Add(nameof(SourceState));
            changed.Add(nameof(SourceFinalizedAt));
        }
        if (TargetText != segment.TargetText) { TargetText = segment.TargetText; changed.Add(nameof(TargetText)); }
        if (TranslationState != segment.TranslationState)
        {
            TranslationState = segment.TranslationState;
            TranslationFinalizedAt = TranslationState == TranslationState.Final ? segment.UpdatedAt : null;
            changed.Add(nameof(TranslationState));
            changed.Add(nameof(TranslationFinalizedAt));
        }
        if (SourceLanguage != segment.SourceLanguage) { SourceLanguage = segment.SourceLanguage; changed.Add(nameof(SourceLanguage)); }
        if (EngineName != segment.EngineName) { EngineName = segment.EngineName; changed.Add(nameof(EngineName)); }
        if (AudioStart != segment.AudioStart) { AudioStart = segment.AudioStart; changed.Add(nameof(AudioStart)); }
        if (AudioEnd != segment.AudioEnd) { AudioEnd = segment.AudioEnd; changed.Add(nameof(AudioEnd)); }
        if (UpdatedAt != segment.UpdatedAt) { UpdatedAt = segment.UpdatedAt; changed.Add(nameof(UpdatedAt)); }

        Notify(changed);
        return true;
    }

    /// <summary>원문 Partial→Interrupted, 번역 Pending/Partial→Interrupted. 바뀌면 true.</summary>
    internal bool Interrupt()
    {
        var changed = new List<string>();
        if (SourceState == CaptionState.Partial)
        {
            SourceState = CaptionState.Interrupted;
            changed.Add(nameof(SourceState));
        }

        if (TranslationState is TranslationState.Pending or TranslationState.Partial)
        {
            TranslationState = TranslationState.Interrupted;
            changed.Add(nameof(TranslationState));
        }

        if (changed.Count == 0)
        {
            return false;
        }

        Notify(changed);
        return true;
    }

    private void Notify(List<string> changed)
    {
        var sourceLabel = ComposeSourceLabel();
        if (sourceLabel != SourceLabel) { SourceLabel = sourceLabel; changed.Add(nameof(SourceLabel)); }
        var targetLabel = ComposeTargetLabel();
        if (targetLabel != TargetLabel) { TargetLabel = targetLabel; changed.Add(nameof(TargetLabel)); }
        var compareLabel = ComposeCompareLabel();
        if (compareLabel != CompareLabel) { CompareLabel = compareLabel; changed.Add(nameof(CompareLabel)); }

        foreach (var name in changed)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    private string ComposeSourceLabel() => SourceState switch
    {
        CaptionState.Partial => "인식 중",
        CaptionState.Final => "확정 · " + (SourceFinalizedAt ?? UpdatedAt).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        CaptionState.Interrupted => "중단됨",
        _ => throw new ArgumentOutOfRangeException(nameof(SourceState)),
    };

    private string ComposeCompareLabel() =>
        string.Join(" · ", EngineName ?? "엔진 미상", UpdatedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), SourceState switch
        {
            CaptionState.Partial => "부분",
            CaptionState.Final => "확정",
            CaptionState.Interrupted => "중단됨",
            _ => throw new ArgumentOutOfRangeException(nameof(SourceState)),
        });

    private string ComposeTargetLabel() => TranslationState switch
    {
        TranslationState.NotProvided => "번역 미제공",
        TranslationState.Pending => "번역 대기",
        TranslationState.Partial => "번역 갱신 중",
        TranslationState.Final => "확정 · " + (TranslationFinalizedAt ?? UpdatedAt).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        TranslationState.Interrupted => "중단됨",
        _ => throw new ArgumentOutOfRangeException(nameof(TranslationState)),
    };
}
