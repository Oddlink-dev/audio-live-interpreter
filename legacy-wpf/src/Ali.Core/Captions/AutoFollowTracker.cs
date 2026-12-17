namespace Ali.Core.Captions;

/// <summary>맨 아래 따라가기 on/off 판정. 순수 로직이며 실제 스크롤은 호출자가 수행한다.</summary>
public sealed class AutoFollowTracker
{
    /// <summary>px 단위. 픽셀 스크롤 전제(R6).</summary>
    public const double Tolerance = 2.0;

    public bool IsFollowing { get; private set; } = true;

    /// <summary>R16. 반환 true이면 호출자가 ScrollToEnd()를 해야 한다.</summary>
    public bool OnScrollChanged(double verticalOffset, double verticalChange, double scrollableHeight,
                                double extentHeightChange, double viewportHeightChange)
    {
        var atBottom = verticalOffset >= scrollableHeight - Tolerance;

        // A2: 행 교체(문장 분할·병합)로 Extent가 줄거나 창(뷰포트)이 커지면 오프셋이 프로그램 때문에 위로 밀린다.
        // 이 이벤트의 VerticalChange<0은 사용자 스크롤이 아니다. 따라가던 중이었다면 그대로 따라가고(아래에서 ScrollToEnd 요청),
        // 따라가지 않던 중이었다면 맨 아래에 닿았을 때만 다시 켠다.
        // 가정: 사용자의 위 스크롤이 같은 레이아웃 패스의 Extent 감소와 합쳐지는 경우는 드물다. 그런 때 한 번 더 올리면 된다.
        var contentShrank = extentHeightChange < 0 || viewportHeightChange > 0;

        // 위로 스크롤하면 맨 아래가 아니면 따라가기를 끈다. 아래로 이동은 맨 아래에 닿았을 때만 켠다.
        // 아래 이동(ScrollToEnd)과 행 추가가 한 이벤트로 합쳐져도 따라가기가 꺼지지 않게 방향을 나눈다.
        if (verticalChange < 0)
        {
            IsFollowing = contentShrank ? IsFollowing || atBottom : atBottom;
        }
        else if (verticalChange > 0 && atBottom)
        {
            IsFollowing = true;
        }

        if (extentHeightChange != 0 || viewportHeightChange != 0)
        {
            return IsFollowing;
        }

        return false;
    }

    public void Resume() => IsFollowing = true;

    public void Pause() => IsFollowing = false;
}
