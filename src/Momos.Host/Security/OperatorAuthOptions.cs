using System.ComponentModel.DataAnnotations;

namespace Momos.Host.Security;

public sealed class OperatorAuthOptions
{
    public const string SectionName = "Momos:Host:OperatorAuth";

    /// <summary>
    /// The key of whoever runs this Host. It registers projects and integration clients, and reaches
    /// every project — it could grant itself any of them anyway.
    /// </summary>
    [Required(ErrorMessage = "Momos:Host:OperatorAuth:ApiKey가 비어 있습니다 — Momos__Host__OperatorAuth__ApiKey 환경 변수로 주입하세요(README.md '설정' 참고).")]
    public required string ApiKey { get; set; }
}
