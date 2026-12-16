using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

public sealed class WebRuntimeOptionsTests
{
    private static WebRuntimeOptions With(string origin, string[]? alsoAllowed = null, Dictionary<string, string>? secrets = null) =>
        new() { Targets = [new WebTarget { Origin = origin, AlsoAllowed = [.. alsoAllowed ?? []], Secrets = secrets ?? [] }] };

    [Theory]
    [InlineData("https://dev.example.com", true)]
    [InlineData("https://dev.example.com/", true)]
    [InlineData("https://DEV.example.com:443/app?x=1", true)]
    [InlineData("http://dev.example.com", false)]
    [InlineData("https://dev.example.com:8443", false)]
    [InlineData("https://dev.example.com.evil.test", false)]
    [InlineData("https://user:pw@dev.example.com", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("not a url", false)]
    public void ATargetIsFoundByItsExactOrigin(string deploymentUrl, bool found) =>
        Assert.Equal(found, With("https://dev.example.com").Find(deploymentUrl) is not null);

    [Fact]
    public void NothingMayBeOpenedByDefault()
    {
        var options = new WebRuntimeOptions();

        Assert.True(WebRuntimeOptions.IsValid(options));
        Assert.Null(options.Find("https://dev.example.com"));
    }

    [Theory]
    [InlineData("https://dev.example.com", true)]
    [InlineData("http://host.docker.internal:8080/", true)]
    [InlineData("https://dev.example.com/app", false)]
    [InlineData("https://dev.example.com/?x", false)]
    [InlineData("https://user@dev.example.com", false)]
    [InlineData("dev.example.com", false)]
    [InlineData("ftp://dev.example.com", false)]
    [InlineData("", false)]
    public void AnOriginIsSchemeHostAndPort(string origin, bool valid)
    {
        Assert.Equal(valid, WebRuntimeOptions.IsValid(With(origin)));
        Assert.Equal(valid, WebRuntimeOptions.IsValid(With("https://ok.example.com", [origin])));
    }

    [Theory]
    [InlineData("PASSWORD", "Qa-1.x_y~z@example.com", true)]
    [InlineData("password", "x", false)]
    [InlineData("A=B", "x", false)]
    [InlineData("PASSWORD", "", false)]
    [InlineData("PASSWORD", "a\\b", false)]
    [InlineData("PASSWORD", "a b", false)]
    [InlineData("PASSWORD", "a\nOTHER=b", false)]
    [InlineData("PASSWORD", "a'b", false)]
    public void ASecretHasAPlainNameAndAValueNothingWouldEscape(string name, string value, bool valid) =>
        Assert.Equal(valid, WebRuntimeOptions.IsValid(With("https://dev.example.com", secrets: new() { [name] = value })));

    [Fact]
    public void SecretValues_AreNotInTheContainersArguments()
    {
        var options = With("https://dev.example.com", ["https://login.example.com/"], new() { ["PASSWORD"] = "s3cret" });

        var arguments = PlaywrightWebRuntimeProvider.RunArguments(options, options.Targets[0], "momos-web-1", linux: true);

        Assert.DoesNotContain(arguments, a => a.Contains("s3cret"));
        Assert.Contains("https://dev.example.com;https://login.example.com", arguments);
        Assert.DoesNotContain("--add-host", arguments);
    }

    [Theory]
    [InlineData("http://host.docker.internal:8080", true, true)]
    [InlineData("http://host.docker.internal:8080", false, false)]
    [InlineData("http://dev.example.com", true, false)]
    public void OnlyATargetOnTheWorkersOwnMachine_NeedsItsNameAdded(string origin, bool linux, bool added)
    {
        var options = With(origin);

        Assert.Equal(added, PlaywrightWebRuntimeProvider.RunArguments(options, options.Targets[0], "momos-web-1", linux).Contains("--add-host"));
    }
}
