using System.Diagnostics;
using IronHive.Agent.Mcp;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Momos.Worker.Execution;

/// <summary>
/// Starts Playwright's MCP server in a container of its own for each inspection and hands its browser
/// tools to the agent. The profile lives in memory and the container is removed afterwards, so no
/// cookie, sign-in or download outlives the inspection that made it.
/// </summary>
public sealed class PlaywrightWebRuntimeProvider(
    IOptions<WebRuntimeOptions> options, ILoggerFactory loggerFactory) : IWebRuntimeProvider
{
    internal const string ContainerPrefix = "momos-web-";
    private const string SecretsVariable = "MOMOS_WEB_SECRETS";

    // The image's own command. A shell stands before it, which writes the files that the server reads.
    private const string Server = "node /app/cli.js --headless --browser chromium --no-sandbox";
    private const string ScriptFile = "/tmp/shown-and-gone.js";
    private const string WriteScript = $"printf %s \"$1\" > {ScriptFile}; shift; ";
    private const string LocalMachine = "host.docker.internal";

    // Pulling the image the first time is the slow case.
    private static readonly TimeSpan PullTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RemoveTimeout = TimeSpan.FromSeconds(30);

    // The agent reads pages as text, so a picture says nothing to it; the rest hand it code that runs
    // outside the page, or files of the browser's container.
    private static readonly HashSet<string> LeftOut =
        ["browser_take_screenshot", "browser_run_code_unsafe", "browser_file_upload", "browser_drop"];

    private readonly ILogger _logger = loggerFactory.CreateLogger<PlaywrightWebRuntimeProvider>();

    public async Task<IWebRuntimeSession?> OpenAsync(string deploymentUrl, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (settings.Find(deploymentUrl) is not { } target)
        {
            return null;
        }

        var name = NewName();
        return await StartAsync(
            name, RunArguments(settings, target, name, OperatingSystem.IsLinux()),
            target.Secrets.Count == 0 ? [] : new Dictionary<string, string> { [SecretsVariable] = SecretsFile(target) },
            [.. target.Secrets.Keys.Order(StringComparer.Ordinal)], target.Origin, cancellationToken);
    }

    /// <summary>Opens a browser in the network of the container <paramref name="container"/>: it reaches what listens on
    /// that container's localhost and nothing else. It holds no secrets.</summary>
    public Task<IWebRuntimeSession> OpenBesideAsync(string container, CancellationToken cancellationToken)
    {
        var name = NewName();
        return StartAsync(name, BesideArguments(options.Value, container, name), [], [], "the sandbox", cancellationToken);
    }

    private static string NewName() => ContainerPrefix + Guid.NewGuid().ToString("N");

    private async Task<IWebRuntimeSession> StartAsync(
        string name, IReadOnlyList<string> arguments, Dictionary<string, string> environment, IReadOnlyList<string> secretNames, string what, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var manager = new McpPluginManager(loggerFactory.CreateLogger<McpPluginManager>());
        try
        {
            if (await DockerAsync(["image", "inspect", settings.Image], StartTimeout, cancellationToken) is not null
                && await DockerAsync(["pull", "--quiet", settings.Image], PullTimeout, cancellationToken) is { } error)
            {
                throw new InvalidOperationException($"its image could not be pulled: {error}");
            }

            await manager.ConnectAsync(name, new McpPluginConfig
            {
                Transport = McpTransportType.Stdio,
                Command = "docker",
                Arguments = [.. arguments],
                Environment = environment,
                TimeoutMs = (int)StartTimeout.TotalMilliseconds,
                AutoReconnect = false,
            }, cancellationToken);
            var tools = (await manager.GetToolsAsync(name, cancellationToken)).OfType<AIFunction>().Where(t => !LeftOut.Contains(t.Name))
                .Select(AIFunction (t) => new TimedBrowserTool(t, t.Name == "browser_navigate" ? settings.OpenTimeout : settings.CallTimeout)).ToList();
            if (tools.Count == 0)
            {
                throw new InvalidOperationException("it offered no tools.");
            }

            return new Session(tools, secretNames, () => CloseAsync(manager, name));
        }
        catch (Exception ex)
        {
            await CloseAsync(manager, name);
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new RunFailedException($"The browser for {what} could not be started: {ex.Message}", FailureCause.Environment, ex);
        }
    }

    internal static IReadOnlyList<string> BesideArguments(WebRuntimeOptions settings, string container, string name) =>
    [
        "run", "--interactive", "--rm", "--name", name, "--memory", "2g", "--security-opt", "no-new-privileges", "--network", $"container:{container}",
        "--entrypoint", "sh", settings.Image, "-c", $"{WriteScript}exec {Server} \"$@\"", "sh", ShownAndGone.Script,
        "--init-script", ScriptFile, "--isolated", "--image-responses", "omit", "--codegen", "none", "--allowed-origins",
        // The pattern for any port leaves out the one an address does not write.
        "http://localhost;http://localhost:*;http://127.0.0.1;http://127.0.0.1:*",
    ];

    internal static IReadOnlyList<string> RunArguments(WebRuntimeOptions settings, WebTarget target, string name, bool linux)
    {
        List<string> arguments = ["run", "--interactive", "--rm", "--name", name, "--memory", "2g", "--security-opt", "no-new-privileges"];
        if (!string.IsNullOrEmpty(settings.Network))
        {
            arguments.AddRange(["--network", settings.Network]);
        }

        // Docker Desktop resolves this name by itself; an ordinary Linux daemon has to be told.
        if (linux && new Uri(target.Origin).Host == LocalMachine)
        {
            arguments.AddRange(["--add-host", $"{LocalMachine}:host-gateway"]);
        }

        // With secrets a shell first writes them to the file the server reads them from: the container's
        // own, so nothing is left on the Worker's disk, and their values are in no argument list.
        if (target.Secrets.Count > 0)
        {
            arguments.AddRange(["--env", SecretsVariable]);
        }

        var secrets = target.Secrets.Count == 0 ? string.Empty : $"umask 077; printf %s \"${SecretsVariable}\" > /tmp/secrets; unset {SecretsVariable}; ";
        arguments.AddRange(["--entrypoint", "sh", settings.Image, "-c",
            $"{WriteScript}{secrets}exec {Server} {(target.Secrets.Count == 0 ? string.Empty : "--secrets /tmp/secrets ")}\"$@\"", "sh", ShownAndGone.Script, "--init-script", ScriptFile]);

        var origins = target.AlsoAllowed.Prepend(target.Origin).Select(o => WebRuntimeOptions.OriginOf(new Uri(o))).Distinct();
        arguments.AddRange(["--isolated", "--image-responses", "omit", "--codegen", "none", "--allowed-origins", string.Join(';', origins)]);
        return arguments;
    }

    private static string SecretsFile(WebTarget target) =>
        string.Concat(target.Secrets.Select(s => $"{s.Key}={s.Value}\n"));

    // Never throws: it runs while a result, or another failure, is on its way out.
    private async Task CloseAsync(McpPluginManager manager, string name)
    {
        try
        {
            await manager.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Disconnecting from browser {Container} failed", name);
        }

        // The container removes itself when its server ends; this is for the server that did not.
        try
        {
            if (await DockerAsync(["rm", "--force", name], RemoveTimeout, CancellationToken.None) is { } error
                && !error.Contains("No such container", StringComparison.OrdinalIgnoreCase)
                && !error.Contains("already in progress", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Browser container {Container} could not be removed: {Error}", name, error);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Browser container {Container} could not be removed", name);
        }
    }

    /// <summary>Runs a docker command; null when it succeeded, else what it said.</summary>
    private static async Task<string?> DockerAsync(string[] arguments, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        using var process = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new InvalidOperationException("docker could not be started.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            _ = await output;
            return process.ExitCode == 0 ? null : (await error).Trim();
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"docker {arguments[0]} did not finish within {limit.TotalSeconds:0} seconds.");
        }
    }

    private sealed class Session(IReadOnlyList<AIFunction> tools, IReadOnlyList<string> secretNames, Func<Task> close) : IWebRuntimeSession
    {
        public IReadOnlyList<AIFunction> Tools => tools;

        public IReadOnlyList<string> SecretNames => secretNames;

        public async ValueTask DisposeAsync() => await close();
    }
}
