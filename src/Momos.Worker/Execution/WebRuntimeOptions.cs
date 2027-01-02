using System.Text.RegularExpressions;

namespace Momos.Worker.Execution;

/// <summary>
/// Which deployed applications this Worker may open in a browser during an inspection. Empty by
/// default: a deployment URL comes from whoever registered the project, so without this list anyone
/// who can register a project could point a browser inside the Worker's network at any address.
/// </summary>
public sealed partial class WebRuntimeOptions
{
    public const string SectionName = "Momos:Worker:Web";

    public List<WebTarget> Targets { get; set; } = [];

    /// <summary>The Playwright MCP image, pinned by digest so a run does not change under a moving tag.</summary>
    public string Image { get; set; } =
        "mcr.microsoft.com/playwright/mcp:v0.0.87@sha256:34a09f5634672531a7955a6a9ae5a4934aa014ec7afc91606c91a8c060d30c14";

    /// <summary>The Docker network the browser joins; Docker's default when empty. One that reaches
    /// only the target keeps the browser from everything else the Worker's machine can reach.</summary>
    public string? Network { get; set; }

    /// <summary>Whether an inspection may open the application it started in its own sandbox. That browser reaches the
    /// sandbox's localhost only, so it needs no list; it takes up to 2 GB of memory next to the sandbox.</summary>
    public bool Sandbox { get; set; } = true;

    /// <summary>How long one call of the browser may take. Of thousands that came back none took longer than the fifteen seconds it was
    /// told to wait, and those that did not come back took inspections up to fourteen minutes at two minutes each.</summary>
    public TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>The same for opening a page, which alone may take it a minute.</summary>
    public TimeSpan OpenTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The configured target whose origin <paramref name="deploymentUrl"/> has, if any.</summary>
    internal WebTarget? Find(string deploymentUrl) =>
        Uri.TryCreate(deploymentUrl, UriKind.Absolute, out var url) && IsWeb(url) && url.UserInfo.Length == 0
            ? Targets.FirstOrDefault(t => OriginOf(new Uri(t.Origin)) == OriginOf(url))
            : null;

    internal static bool IsValid(WebRuntimeOptions options) =>
        options.Image.Length > 0 && options.CallTimeout > TimeSpan.Zero && options.OpenTimeout > TimeSpan.Zero
        && options.Targets.All(t =>
            IsOrigin(t.Origin) && t.AlsoAllowed.All(IsOrigin)
            && t.Secrets.All(s => SecretName().IsMatch(s.Key) && SecretValue().IsMatch(s.Value)));

    internal static string OriginOf(Uri url) => url.GetLeftPart(UriPartial.Authority).ToLowerInvariant();

    private static bool IsWeb(Uri url) => url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps;

    private static bool IsOrigin(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var url) && IsWeb(url) && url.UserInfo.Length == 0 && url.PathAndQuery == "/" && url.Fragment.Length == 0;

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]*\z")]
    private static partial Regex SecretName();

    // The browser blanks a secret out of what it returns by looking for the exact text, so a value
    // that a page dump or a URL would escape gets past it. These characters are written as they are
    // ('@' is not, in a URL; it is here because sign-in names are mail addresses).
    [GeneratedRegex(@"^[A-Za-z0-9._~@-]+\z")]
    private static partial Regex SecretValue();
}

public sealed class WebTarget
{
    /// <summary>Scheme, host and port — <c>https://dev.example.com</c>. A project whose deployment URL
    /// has this origin is inspected in a browser.</summary>
    public string Origin { get; set; } = "";

    /// <summary>Other origins the application needs, such as a sign-in page or a CDN.</summary>
    public List<string> AlsoAllowed { get; set; } = [];

    /// <summary>Values the agent may type by name without seeing them — the sign-in of an account made
    /// for inspections. Names are upper case, digits and underscores; values are letters, digits and
    /// <c>. _ ~ @ -</c>. This keeps a value out of reports, not out of reach: the agent drives the page
    /// the value was typed into.</summary>
    public Dictionary<string, string> Secrets { get; set; } = [];
}
