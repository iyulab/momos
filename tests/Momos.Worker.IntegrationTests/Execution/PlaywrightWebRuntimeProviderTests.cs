using System.Diagnostics;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Momos.Worker.Execution;

namespace Momos.Worker.IntegrationTests.Execution;

/// <summary>The tests that start browser containers run one after another: some count the containers there are.</summary>
[CollectionDefinition(Name)]
public sealed class BrowserContainers
{
    public const string Name = "browser containers";
}

/// <summary>Drives the real browser container against a page served on a network of the test's own.</summary>
[Collection(BrowserContainers.Name)]
public sealed class PlaywrightWebRuntimeProviderTests : IAsyncLifetime
{
    private const string Page = """
        <!doctype html><title>Order desk</title>
        <form onsubmit="event.preventDefault(); document.getElementById('said').textContent = 'length ' + document.getElementById('p').value.length">
        <label>Password <input id="p" type="password"></label><button>Sign in</button></form><p id="said"></p>
        """;

    private readonly INetwork _network = new NetworkBuilder().Build();
    private IContainer _site = null!;

    /// <summary>Those of a Worker that runs on the same machine.</summary>
    private string[] _others = [];

    public async ValueTask InitializeAsync()
    {
        _site = new ContainerBuilder("nginx:1.29-alpine")
            .WithNetwork(_network)
            .WithNetworkAliases("orders", "elsewhere")
            .WithResourceMapping(Encoding.UTF8.GetBytes(Page), FilePath.Of("/usr/share/nginx/html/index.html"))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("wget", "-q", "-O", "/dev/null", "http://127.0.0.1/"))
            .Build();
        await _site.StartAsync();
        _others = await ContainersAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _site.DisposeAsync();
        await _network.DisposeAsync();
    }

    [Fact]
    public async Task ABrowserReadsTheTarget_FillsInASecretItDoesNotShow_AndIsGoneAfterwards()
    {
        const string secret = "Qa-1.x_y~z";
        var provider = Provider(new WebTarget { Origin = "http://orders", Secrets = { ["SIGN_IN_PASSWORD"] = secret } });

        string container;
        await using (var session = await provider.OpenAsync("http://orders/", CancellationToken.None))
        {
            Assert.NotNull(session);
            Assert.Equal(["SIGN_IN_PASSWORD"], session.SecretNames);
            Assert.DoesNotContain(session.Tools, t => t.Name is "browser_run_code_unsafe" or "browser_take_screenshot");
            container = Assert.Single(await ContainersAsync());

            var opened = await CallAsync(session, "browser_navigate", new() { ["url"] = "http://orders/" });
            Assert.Contains("Order desk", opened);

            var page = await CallAsync(session, "browser_snapshot", []);
            var field = System.Text.RegularExpressions.Regex.Match(page, @"textbox ""?Password.*?\[ref=(\w+)\]").Groups[1].Value;
            Assert.NotEmpty(field);
            var typed = await CallAsync(session, "browser_type",
                new() { ["element"] = "Password", ["target"] = field, ["text"] = "SIGN_IN_PASSWORD", ["submit"] = true });
            var after = await CallAsync(session, "browser_snapshot", []);
            Assert.Contains($"length {secret.Length}", after);
            Assert.DoesNotContain(secret, typed + after);

            // Same server, an origin nobody listed.
            var elsewhere = await CallAsync(session, "browser_navigate", new() { ["url"] = "http://elsewhere/" });
            Assert.DoesNotContain("Order desk", elsewhere);
        }

        // It removes itself when its server ends, and closing does not wait for Docker to finish that.
        var waited = Stopwatch.StartNew();
        while ((await ContainersAsync()).Contains(container) && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        Assert.DoesNotContain(container, await ContainersAsync());
    }

    [Fact]
    public async Task WhatAPageShowsForAMomentOnly_IsToldToWhoLooksAfterwards_Once()
    {
        const string message = "() => { const host = document.body.appendChild(document.createElement('div')); const root = host.attachShadow({ mode: 'open' });"
            + " const show = (to, text) => { const p = document.createElement('p'); p.textContent = text; to.append(p); setTimeout(() => p.remove(), text === 'Mail sent' ? 100 : 700); };"
            + " show(document.body, 'Order saved'); show(root, 'Mail sent'); show(document.body, 'Password'); return 'clicked'; }";
        var ledger = new RunOutputLedger(new LocalProcessExecutionRuntimeProvider(), new ExecutionSessionHandle("s"));
        await using var session = await Provider(new WebTarget { Origin = "http://orders" }).OpenAsync("http://orders/", CancellationToken.None);
        Assert.NotNull(session);
        await CallAsync(session, "browser_navigate", new() { ["url"] = "http://orders/" });
        await CallAsync(session, "browser_evaluate", new() { ["function"] = message });
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        var look = new TracedBrowserTool(session.Tools.Single(t => t.Name == "browser_snapshot"), new ToolCallTraceSink(), ledger, session.Tools.Single(t => t.Name == "browser_evaluate"));

        var first = $"{await look.InvokeAsync([], TestContext.Current.CancellationToken)}";
        var second = $"{await look.InvokeAsync([], TestContext.Current.CancellationToken)}";

        Assert.StartsWith("The page showed this and took it away again", first, StringComparison.Ordinal);
        Assert.Contains("\"Order saved\" (for 0.7 s)", first);
        Assert.Contains("\"Mail sent\"", first);
        Assert.Contains("only if the user needed it to stay", first);
        // It is on the page still.
        Assert.DoesNotContain("\"Password\" (for", first);
        Assert.Contains("Sign in", second);
        Assert.DoesNotContain("took it away again", second);
        Assert.NotNull((await ledger.FindAsync("\"Order saved\"", TestContext.Current.CancellationToken)).Found);
    }

    [Fact]
    public async Task ACallThatNeverComesBack_IsGivenUp_AndTheNextOneIsAnswered()
    {
        var provider = new PlaywrightWebRuntimeProvider(Options.Create(new WebRuntimeOptions
        {
            Targets = [new WebTarget { Origin = "http://orders" }],
            Network = _network.Name,
            CallTimeout = TimeSpan.FromSeconds(8),
        }), NullLoggerFactory.Instance);
        await using var session = await provider.OpenAsync("http://orders/", CancellationToken.None);
        Assert.NotNull(session);
        await CallAsync(session, "browser_navigate", new() { ["url"] = "http://orders/" });

        Assert.Contains("Not finished within 8 seconds", await CallAsync(session, "browser_evaluate", new() { ["function"] = "() => new Promise(() => { })" }));
        Assert.Contains("Password", await CallAsync(session, "browser_snapshot", []));
    }

    [Fact]
    public async Task ABrowserThatCannotStart_IsAnEnvironmentFailure_AndLeavesNothingBehind()
    {
        var provider = Provider(new WebTarget { Origin = "http://orders" }, network: "no-such-network-" + Guid.NewGuid().ToString("N"));

        var failure = await Assert.ThrowsAsync<RunFailedException>(() => provider.OpenAsync("http://orders/", CancellationToken.None));

        Assert.Equal(FailureCause.Environment, FailureCauses.Of(failure));
        Assert.Empty(await ContainersAsync());
    }

    private PlaywrightWebRuntimeProvider Provider(WebTarget target, string? network = null) =>
        new(Options.Create(new WebRuntimeOptions { Targets = [target], Network = network ?? _network.Name }), NullLoggerFactory.Instance);

    private static async Task<string> CallAsync(IWebRuntimeSession session, string tool, Dictionary<string, object?> arguments) =>
        System.Text.RegularExpressions.Regex.Unescape(
            (await session.Tools.Single(t => t.Name == tool).InvokeAsync(new AIFunctionArguments(arguments)))?.ToString() ?? string.Empty);

    /// <summary>The browser containers of these tests, running or not. The tests that start one run one at a time.</summary>
    private async Task<string[]> ContainersAsync()
    {
        using var docker = Process.Start(new ProcessStartInfo(
            "docker", ["ps", "--all", "--filter", "name=" + PlaywrightWebRuntimeProvider.ContainerPrefix, "--format", "{{.Names}}"])
        { RedirectStandardOutput = true })!;
        var names = await docker.StandardOutput.ReadToEndAsync();
        await docker.WaitForExitAsync();
        return [.. names.Split('\n', StringSplitOptions.RemoveEmptyEntries).Except(_others)];
    }
}
