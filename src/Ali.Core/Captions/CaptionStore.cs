using System.Collections.ObjectModel;

namespace Ali.Core.Captions;

/// <summary>문장 ID 기준 자막 행 목록. 스레드 안전하지 않으므로 UI 스레드에서만 호출한다.</summary>
public sealed class CaptionStore
{
    private readonly ObservableCollection<CaptionRow> _rows = new();

    public CaptionStore()
    {
        Rows = new ReadOnlyObservableCollection<CaptionRow>(_rows);
    }

    public ReadOnlyObservableCollection<CaptionRow> Rows { get; }

    /// <summary>변경이 하나라도 있으면 true. 검증에 실패하면 ArgumentException을 던지고 목록을 바꾸지 않는다.</summary>
    public bool Apply(CaptionUpdate update)
    {
        Validate(update.Segments);

        return update.ReplacesIds.Count == 0
            ? UpsertAll(update.Segments)
            : ReplaceAll(update.ReplacesIds, update.Segments);
    }

    /// <summary>R10: 모든 행에 Interrupt()를 적용하고 바뀐 행 수를 반환한다.</summary>
    public int FinalizeOpenRows()
    {
        var count = 0;
        foreach (var row in _rows)
        {
            if (row.Interrupt())
            {
                count++;
            }
        }

        return count;
    }

    public void Clear() => _rows.Clear();

    /// <summary>검증을 먼저 수행한 뒤 기존 목록을 O(N)으로 일괄 교체한다. 검증 실패 시 목록을 바꾸지 않는다.</summary>
    public void ReplaceAll(IReadOnlyList<CaptionSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        Validate(segments);

        _rows.Clear();
        foreach (var segment in segments)
        {
            _rows.Add(new CaptionRow(segment));
        }
    }

    private static void Validate(IReadOnlyList<CaptionSegment> segments)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var segment in segments)
        {
            if (!ids.Add(segment.SentenceId))
            {
                throw new ArgumentException("같은 SentenceId가 한 갱신에 두 번 들어 있습니다.", nameof(segments));
            }

            var translated = segment.TranslationState is TranslationState.Partial or TranslationState.Final;
            if (translated && segment.TargetText is null)
            {
                throw new ArgumentException("번역 상태가 Partial/Final이면 TargetText가 필요합니다.", nameof(segments));
            }

            var untranslated = segment.TranslationState is TranslationState.NotProvided or TranslationState.Pending;
            if (untranslated && segment.TargetText is not null)
            {
                throw new ArgumentException("번역 상태가 NotProvided/Pending이면 TargetText는 null이어야 합니다.", nameof(segments));
            }
        }
    }

    private bool UpsertAll(IReadOnlyList<CaptionSegment> segments)
    {
        var changed = false;
        foreach (var segment in segments)
        {
            var row = FindRow(segment.SentenceId);
            if (row is null)
            {
                _rows.Add(new CaptionRow(segment));
                changed = true;
            }
            else
            {
                changed |= row.ApplyFrom(segment);
            }
        }

        return changed;
    }

    private bool ReplaceAll(IReadOnlyList<string> replacesIds, IReadOnlyList<CaptionSegment> segments)
    {
        var targets = new HashSet<string>(replacesIds, StringComparer.Ordinal);
        var insertAt = _rows.Count;
        var changed = false;

        // 뒤에서부터 지우면 앞쪽 인덱스가 밀리지 않고, 마지막에 잡히는 값이 최소 인덱스가 된다.
        for (var i = _rows.Count - 1; i >= 0; i--)
        {
            if (targets.Contains(_rows[i].SentenceId))
            {
                _rows.RemoveAt(i);
                insertAt = i;
                changed = true;
            }
        }

        foreach (var segment in segments)
        {
            var existing = FindRow(segment.SentenceId);
            if (existing is not null)
            {
                changed |= existing.ApplyFrom(segment);
                continue;
            }

            _rows.Insert(insertAt++, new CaptionRow(segment));
            changed = true;
        }

        return changed;
    }

    private CaptionRow? FindRow(string sentenceId) =>
        _rows.FirstOrDefault(row => row.SentenceId == sentenceId);
}
