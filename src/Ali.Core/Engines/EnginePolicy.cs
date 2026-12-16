using Ali.Core.Settings;

namespace Ali.Core.Engines;

/// <summary>EngineCatalog에 등록되는 엔진 ID. Ali.Engines/EngineRegistration의 ID와 같아야 한다(변경 시 양쪽을 함께 바꾼다).</summary>
public static class EngineIds
{
    public const string Fake = "fake";
    public const string Soniox = "soniox";
    public const string Whisper = "whisper";
    public const string Compare = "compare";
    public const string Cohere = "cohere";
}

public sealed record PreflightResult(bool CanStart, IReadOnlyList<string> Notices);

/// <summary>
/// 엔진 시작 전 준비물 점검(FR-023). 안내 문구는 모두 고정 문구이며 키 값·경로·예외 원문을 넣지 않는다(R9, AC-08).
/// 가정: 비교 모드는 한쪽 엔진만 준비되어도 시작한다(CompareSpeechProvider가 부분 실패를 허용). 둘 다 없으면 시작하지 않는다.
/// </summary>
public static class EnginePreflight
{
    public const string MissingSonioxKey = "Soniox API 키가 없습니다 — [설정]에서 입력하세요";
    public const string MissingWhisperModel = "Whisper 모델 파일이 없습니다 — [설정]에서 선택하세요";
    public const string InvalidRemoteServerUrl = "Cohere 원격 서버 주소가 올바르지 않습니다 — [설정]에서 외부 도메인은 wss://, 사설(Tailscale/로컬)은 ws:// 또는 wss:// 주소를 입력하세요";
    public const string MissingRemoteToken = "Cohere 원격 서버 토큰이 없습니다 — [설정]에서 입력하세요";

    /// <param name="hasSonioxKey">Soniox 키 저장 여부. 지연 평가이므로 Soniox를 쓰지 않는 엔진에서는 호출되지 않는다.</param>
    /// <param name="whisperModelPath">설정의 모델 경로(없을 수 있음).</param>
    /// <param name="fileExists">파일 존재 확인(테스트에서 대체).</param>
    /// <param name="remoteServerUrl">Cohere 원격 서버 WebSocket URL(없으면 기본 URL로 취급).</param>
    /// <param name="hasRemoteToken">Cohere 원격 서버 토큰 저장 여부. 지연 평가이며 미지정 시 없는 것으로 간주(fail-closed).</param>
    public static PreflightResult Evaluate(
        string engineId,
        Func<bool> hasSonioxKey,
        string? whisperModelPath,
        Func<string, bool> fileExists,
        string? remoteServerUrl = null,
        Func<bool>? hasRemoteToken = null)
    {
        var needsSoniox = engineId is EngineIds.Soniox or EngineIds.Compare;
        var needsWhisper = engineId is EngineIds.Whisper or EngineIds.Compare;
        var needsCohere = engineId == EngineIds.Cohere;

        var notices = new List<string>();
        var sonioxOk = !needsSoniox || hasSonioxKey();
        var whisperOk = !needsWhisper || (!string.IsNullOrWhiteSpace(whisperModelPath) && fileExists(whisperModelPath));
        var cohereUrlOk = !needsCohere || SettingsInput.TryNormalizeWebSocketUrl(remoteServerUrl, out _);
        var cohereTokenOk = !needsCohere || (hasRemoteToken is not null && hasRemoteToken());

        if (!sonioxOk) notices.Add(MissingSonioxKey);
        if (!whisperOk) notices.Add(MissingWhisperModel);
        if (!cohereUrlOk) notices.Add(InvalidRemoteServerUrl);
        if (!cohereTokenOk) notices.Add(MissingRemoteToken);

        var canStart = engineId == EngineIds.Compare
            ? sonioxOk || whisperOk
            : sonioxOk && whisperOk && cohereUrlOk && cohereTokenOk;
        return new PreflightResult(canStart, notices);
    }
}

/// <summary>외부 전송 고지(PRD 08, FR-021). Soniox를 쓰는 엔진(단독·비교)과 공용 원격 서버 Cohere는 회의 음성을 외부로 보낸다.</summary>
public static class EngineTransmission
{
    public const string SonioxDisclosure = "Soniox 모드는 회의 음성을 외부 서비스로 전송합니다. 회사 보안 승인 후에만 사용하세요.";

    public static bool SendsExternally(string? engineId) => SendsExternally(engineId, remoteServerUrl: null);

    public static bool SendsExternally(string? engineId, string? remoteServerUrl) =>
        engineId is EngineIds.Soniox or EngineIds.Compare
        || (engineId == EngineIds.Cohere && !SettingsInput.IsPrivateWebSocketUrl(remoteServerUrl));

    /// <param name="activeEngineId">실행 중(공급자 생성 후)인 엔진 ID. 없으면 null.</param>
    public static string StatusText(string? activeEngineId) =>
        StatusTextForActive(activeEngineId, remoteServerUrl: null);

    /// <param name="activeEngineId">실행 중(공급자 생성 후)인 엔진 ID. 없으면 null.</param>
    /// <param name="remoteServerUrl">Cohere 원격 서버 URL(없으면 기본 사설 URL로 취급).</param>
    public static string StatusText(string? activeEngineId, string? remoteServerUrl) =>
        StatusTextForActive(activeEngineId, remoteServerUrl);

    /// <summary>
    /// 선택된 엔진과 실제 전송을 구분한다. 엔진이 열려 있지 않으면 전송은 없다 — 대기 중이면 "(대기)"를 붙이고,
    /// 선택된 엔진이 외부 전송형이면 시작하면 전송됨을 알린다.
    /// </summary>
    /// <param name="activeEngineId">공급자가 만들어진 엔진 ID. 없으면 null.</param>
    /// <param name="selectedEngineId">콤보에서 선택한 엔진 ID.</param>
    /// <param name="running">세션 실행 중 여부.</param>
    public static string StatusText(string? activeEngineId, string? selectedEngineId, bool running) =>
        StatusText(activeEngineId, selectedEngineId, running, remoteServerUrl: null);

    /// <summary>
    /// 선택된 엔진과 실제 전송을 구분하고, Cohere 원격 서버가 사설인지 공용(암호화)인지 구분해 표기한다.
    /// </summary>
    /// <param name="activeEngineId">공급자가 만들어진 엔진 ID. 없으면 null.</param>
    /// <param name="selectedEngineId">콤보에서 선택한 엔진 ID.</param>
    /// <param name="running">세션 실행 중 여부.</param>
    /// <param name="remoteServerUrl">Cohere 원격 서버 URL(없으면 기본 사설 URL로 취급).</param>
    public static string StatusText(string? activeEngineId, string? selectedEngineId, bool running, string? remoteServerUrl)
    {
        if (activeEngineId is not null || running) return StatusTextForActive(activeEngineId, remoteServerUrl);
        if (selectedEngineId is EngineIds.Soniox or EngineIds.Compare) return "외부 전송: 없음(대기) — 시작하면 Soniox로 전송";
        if (selectedEngineId == EngineIds.Cohere)
        {
            return SettingsInput.IsPrivateWebSocketUrl(remoteServerUrl)
                ? "전송: 대기 (원격 서버)"
                : "외부 전송: 없음(대기) — 시작하면 원격 서버로 전송(암호화)";
        }

        return "외부 전송: 없음(대기)";
    }

    private static string StatusTextForActive(string? activeEngineId, string? remoteServerUrl) => activeEngineId switch
    {
        EngineIds.Soniox or EngineIds.Compare => "외부 전송: Soniox",
        EngineIds.Cohere => SettingsInput.IsPrivateWebSocketUrl(remoteServerUrl)
            ? "전송: 원격 서버 (사설)"
            : "외부 전송: 원격 서버 (암호화)",
        _ => "외부 전송: 없음",
    };
}
