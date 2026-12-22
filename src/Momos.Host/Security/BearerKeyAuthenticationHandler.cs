using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Momos.Host.Data;

namespace Momos.Host.Security;

/// <summary>
/// Turns <c>Authorization: Bearer …</c> into one of three callers: the operator, a Worker, or an
/// integration client. What each may reach is decided by <see cref="AccessPolicies"/>.
/// </summary>
public sealed class BearerKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<OperatorAuthOptions> operatorAuth,
    IOptions<WorkerAuthOptions> workerAuth,
    MomosDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Bearer";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers[HeaderNames.Authorization].ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var key = header["Bearer ".Length..].Trim();
        if (Matches(key, operatorAuth.Value.ApiKey))
        {
            return Success(CallerRoles.Operator, "operator");
        }

        if (workerAuth.Value.Keys.FirstOrDefault(w => Matches(key, w.Value)).Key is { } worker)
        {
            return Success(CallerRoles.Worker, worker);
        }

        if (key.StartsWith(IntegrationTokens.Prefix, StringComparison.Ordinal))
        {
            var hash = IntegrationTokens.Hash(key);
            var clientId = await db.IntegrationClients
                .Where(c => c.TokenHash == hash)
                .Select(c => (Guid?)c.Id)
                .SingleOrDefaultAsync(Context.RequestAborted);
            if (clientId is { } id)
            {
                return Success(CallerRoles.IntegrationClient, id.ToString());
            }
        }

        return AuthenticateResult.Fail("Unknown key.");
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = SchemeName;
        return base.HandleChallengeAsync(properties);
    }

    // Hashing first makes both sides the same length, so the comparison leaks neither content nor length.
    private static bool Matches(string provided, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(provided)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

    private static AuthenticateResult Success(string role, string subject)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, subject), new Claim(ClaimTypes.Role, role)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
