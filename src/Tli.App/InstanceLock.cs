using System.Threading;

namespace Tli.App;

/// <summary>
/// 앱을 한 번에 하나만 실행하게 하는 잠금. 두 번째 실행이 시작하면서 첫 실행의 오디오 설정을
/// "지난 실행이 남긴 것"으로 보고 되돌려 버리는 일을 막는다.
/// </summary>
internal static class InstanceLock
{
    /// <summary>이 이름으로 처음 잡으면 잠금을, 이미 다른 곳에서 잡고 있으면 null을 돌려준다. 잠금은 Dispose하거나 프로세스가 끝나면 풀린다.</summary>
    public static IDisposable? TryAcquire(string name)
    {
        var mutex = new Mutex(initiallyOwned: false, name, out var createdNew);
        if (createdNew) return mutex;

        mutex.Dispose();
        return null;
    }
}
