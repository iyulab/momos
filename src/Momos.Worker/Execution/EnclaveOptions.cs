namespace Momos.Worker.Execution;

/// <summary>
/// Leases each session's sandbox from a Y-Enclave installation instead of opening it on the Worker's
/// own machine. Off by default; setting <see cref="BaseUrl"/> turns it on for every session, and there
/// is no fallback: when the installation cannot be reached the run fails rather than moving to a
/// weaker sandbox nobody chose.
/// </summary>
public sealed class EnclaveOptions
{
    public const string SectionName = "Momos:Worker:Enclave";

    /// <summary>The control API, up to and including its version — <c>https://enclave.example.com/v0/</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The API key the leases are made with.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The preset to lease. Its image needs git, the tools the inspected projects build with, and
    /// shell-tunnel 0.36.0 or later as the in-enclave daemon — earlier ones take control characters out of what a command wrote.</summary>
    public string? Preset { get; set; }

    /// <summary>How long a lease may live. The Worker deletes it when the run ends; this ends the lease of a
    /// Worker that stopped before it could. Longer than the longest run.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(2);

    /// <summary>How long a lease may take to start.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long one command may run. An installation may hold it to less.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromMinutes(5);

    public bool IsEnabled => !string.IsNullOrWhiteSpace(BaseUrl);

    internal static bool IsValid(EnclaveOptions options) =>
        !options.IsEnabled
        || (Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
            && url.UserInfo.Length == 0
            && !string.IsNullOrWhiteSpace(options.ApiKey)
            && !string.IsNullOrWhiteSpace(options.Preset)
            && options.Lifetime > TimeSpan.Zero
            && options.StartTimeout > TimeSpan.Zero
            && options.CommandTimeout >= TimeSpan.FromSeconds(1));
}
