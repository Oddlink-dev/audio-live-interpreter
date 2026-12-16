namespace Ali.Core.Captions;

/// <summary>
/// 비교 모드(FR-012): 세그먼트의 EngineName으로 좌/우 CaptionStore에 나눠 넣는다.
/// 가정:
/// - UI 스레드에서만 호출한다(CaptionStore와 같다).
/// - 한 CaptionUpdate는 한 엔진의 결과다(CompareSpeechProvider가 엔진별로 중계). ReplacesIds는 그 세그먼트들과 같은 쪽에 적용한다.
/// - SentenceId는 엔진 사이에서 겹치지 않는다(ISpeechProvider 계약).
/// - 이름이 좌/우 어느 쪽도 아닌 세그먼트(EngineName이 null 포함)는 버린다. 엉뚱한 쪽에 표시하는 것보다 낫다.
/// </summary>
public sealed class CompareCaptionRouter
{
    public CaptionStore Left { get; } = new();
    public CaptionStore Right { get; } = new();
    public string? LeftName { get; private set; }
    public string? RightName { get; private set; }

    public bool IsConfigured => LeftName is not null && RightName is not null;

    public void SetEngines(string leftName, string rightName)
    {
        if (string.IsNullOrWhiteSpace(leftName) || string.IsNullOrWhiteSpace(rightName) || leftName == rightName)
        {
            throw new ArgumentException("좌/우 엔진 이름은 서로 달라야 하고 비어 있으면 안 됩니다.");
        }

        LeftName = leftName;
        RightName = rightName;
    }

    /// <summary>SetEngines의 예외 없는 판. 이름이 비었거나 같으면 false이고 기존 설정은 바뀌지 않는다(타이머 틱에서 호출해도 안전).</summary>
    public bool TrySetEngines(string? leftName, string? rightName)
    {
        if (string.IsNullOrWhiteSpace(leftName) || string.IsNullOrWhiteSpace(rightName) || leftName == rightName) return false;

        LeftName = leftName;
        RightName = rightName;
        return true;
    }

    /// <summary>변경이 있으면 true. 설정 전이면 InvalidOperationException, 검증 실패는 CaptionStore와 같이 ArgumentException.</summary>
    public bool Apply(CaptionUpdate update)
    {
        if (!IsConfigured) throw new InvalidOperationException("SetEngines를 먼저 호출해야 합니다.");

        var left = new List<CaptionSegment>();
        var right = new List<CaptionSegment>();
        foreach (var segment in update.Segments)
        {
            if (segment.EngineName == LeftName) left.Add(segment);
            else if (segment.EngineName == RightName) right.Add(segment);
        }

        // 세그먼트가 없는 순수 삭제 갱신은 어느 쪽 것인지 알 수 없으므로 양쪽에 적용한다(없는 ID는 무시된다).
        if (update.Segments.Count == 0) return Left.Apply(update) | Right.Apply(update);

        var changed = false;
        if (left.Count > 0) changed |= Left.Apply(new CaptionUpdate(left, update.ReplacesIds));
        if (right.Count > 0) changed |= Right.Apply(new CaptionUpdate(right, update.ReplacesIds));
        return changed;
    }

    /// <summary>R10: 양쪽 모두 열린 행을 종결한다. 바뀐 행 수를 반환한다.</summary>
    public int FinalizeOpenRows() => Left.FinalizeOpenRows() + Right.FinalizeOpenRows();

    /// <summary>양쪽 자막 목록과 엔진 이름 설정을 초기화한다.</summary>
    public void Clear()
    {
        Left.Clear();
        Right.Clear();
        LeftName = null;
        RightName = null;
    }
}
