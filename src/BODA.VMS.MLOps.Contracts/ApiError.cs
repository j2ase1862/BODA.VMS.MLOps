using System.Text.Json;
using System.Text.Json.Serialization;

namespace BODA.VMS.MLOps.Contracts;

/// <summary>오류 규약 (Phase 1 §5): 400 검증 실패 code, 409 상태 전이 불가, 413 크기 초과</summary>
public sealed record ApiError(string Code, string Message, IReadOnlyList<string>? Details = null);

/// <summary>검증 실패 코드 (Phase 1 §5 + Phase 3)</summary>
public static class ErrorCodes
{
    public const string ClassMismatch = "ClassMismatch";
    public const string MissingNames = "MissingNames";
    public const string MissingInputSize = "MissingInputSize";
    public const string UnsupportedFormat = "UnsupportedFormat";
    public const string TooLarge = "TooLarge";
    public const string LicenseRequired = "LicenseRequired";
    public const string InvalidStageTransition = "InvalidStageTransition";
    /// <summary>
    /// 라인이 받을 수 없는 단계의 버전이다 (Candidate · Retired). 409 로 나간다.
    /// 라인 쪽은 이 코드를 "서버에 닿지 못했다" 와 갈라야 한다 — 닿지 못한 것이면 캐시본으로 이어 가지만,
    /// 이것은 "쓰지 말라" 는 답이라 캐시에 남은 파일로도 이어 가면 안 된다.
    /// </summary>
    public const string NotDeployable = "NotDeployable";
    /// <summary>
    /// 모델 계열은 있는데 그 참조로 내줄 버전이 없다 — 그 단계에 올라온 버전이 없거나, 고정한 번호의 버전이 없다. 404 로 나간다.
    /// 이것도 "쓰지 말라" 는 답이다: 운영에서 내리고 새 버전을 올리지 않았는데 라인이 캐시에 남은 옛 운영 모델로 이어 가면,
    /// 내렸다는 결정이 캐시가 있는 라인에는 닿지 않는다. 계열 자체가 없을 때의 <see cref="NotFound"/> 와는 다르다 —
    /// 그쪽은 서버를 새로 깔았거나 주소가 틀린 고장일 수 있어 라인이 캐시본으로 검사를 잇는다.
    /// </summary>
    public const string NoVersionToDeploy = "NoVersionToDeploy";
    public const string InvalidJobTransition = "InvalidJobTransition";
    public const string InvalidHyperparams = "InvalidHyperparams";
    public const string TaskTypeMismatch = "TaskTypeMismatch";
    public const string NotFound = "NotFound";
    public const string Forbidden = "Forbidden";
    public const string DuplicateJob = "DuplicateJob";
    public const string WorkerDisabled = "WorkerDisabled";
    public const string ProtocolMismatch = "ProtocolMismatch";
    public const string ScriptDisabled = "ScriptDisabled";
    public const string PretrainedRequired = "PretrainedRequired";
    public const string PretrainedNotSupported = "PretrainedNotSupported";
    public const string Validation = "Validation";

    // ── 자체 계정 로그인 (Auth:Mode=Local) ──
    /// <summary>아이디나 비밀번호가 맞지 않는다. 둘 중 무엇이 틀렸는지는 알리지 않는다 — 계정 이름 훑기를 돕는 셈이다.</summary>
    public const string InvalidCredentials = "InvalidCredentials";
    /// <summary>연속 실패로 계정이 잠겼다. 언제 풀리는지는 메시지에 있다.</summary>
    public const string AccountLocked = "AccountLocked";
    /// <summary>임시 비밀번호 상태. 바꾸기 전에는 다른 화면에 들어가지 못한다.</summary>
    public const string PasswordChangeRequired = "PasswordChangeRequired";
    /// <summary>한 IP 에서 너무 자주 시도했다.</summary>
    public const string TooManyAttempts = "TooManyAttempts";
}

/// <summary>서버·워커·클라이언트 공통 JSON 규약 — camelCase, enum 문자열</summary>
public static class MlopsJson
{
    public static readonly JsonSerializerOptions Options = Create();

    public static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            // 한글을 \uXXXX 로 이스케이프하지 않는다. 기본 인코더를 쓰면 DB 에 저장된 JSON 문자열과
            // 사용자가 입력한 문자열이 달라져 태그·클래스 검색이 어긋나고, 오류 메시지도 읽을 수 없게 나간다.
            // JSON 을 HTML 에 그대로 박지 않으므로 이 인코더로 인한 위험은 없다.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }

    /// <summary>워커 ↔ 서버 프로토콜 버전 헤더 (Phase 3 §10)</summary>
    public const string ProtocolHeader = "X-Worker-Protocol";
    public const int ProtocolVersion = 1;
}
