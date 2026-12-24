using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Momos.Worker.Execution;
using YEnclave;
using YEnclave.Client;

namespace Momos.Worker.Tests.Execution;

public class EnclaveExecutionRuntimeProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>Answers the control and in-enclave APIs with the JSON an installation sends.</summary>
    private sealed class Installation : HttpMessageHandler
    {
        public List<(string Call, string Body)> Calls { get; } = [];
        public string State { get; set; } = "running";
        public bool Downgraded { get; set; }
        public string ExecAnswer { get; set; } = Answer();
        public HttpStatusCode ExecStatus { get; set; } = HttpStatusCode.OK;
        public int UploadLimit { get; set; } = 4194304;
        public HttpStatusCode DeleteStatus { get; set; } = HttpStatusCode.Accepted;
        public HttpStatusCode CreateStatus { get; set; } = HttpStatusCode.Created;

        public JsonNode Body(string call) => JsonNode.Parse(Calls.Single(c => c.Call == call).Body)!;
        public int Count(string call) => Calls.Count(c => c.Call == call);

        public static string Answer(string stdout = "", string stderr = "", int? exitCode = 0, bool timedOut = false, bool truncated = false) =>
            new JsonObject
            {
                ["exitCode"] = exitCode,
                ["stdout"] = stdout,
                ["stderr"] = stderr,
                ["durationMs"] = 5000,
                ["timedOut"] = timedOut,
                ["truncated"] = truncated,
            }.ToJsonString();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            Calls.Add((call, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return call switch
            {
                "POST /v0/enclaves" when CreateStatus != HttpStatusCode.Created =>
                    Json("""{"title":"Too Many Requests","status":429,"detail":"no room","code":"capacity_exhausted"}""", CreateStatus),
                "POST /v0/enclaves" => Json(Lease("pending"), HttpStatusCode.Created),
                "GET /v0/enclaves/enc_1" => Json(Lease(State)),
                "DELETE /v0/enclaves/enc_1" => Json(Lease("terminating"), DeleteStatus),
                "POST /v0/enclaves/enc_1/access-tokens" =>
                    Json("""{"token":"inner","expiresAt":"2099-01-01T00:00:00+00:00","innerApiUrl":"http://enclave.test/v0/inner/enc_1/"}"""),
                "GET /v0/inner/enc_1/info" =>
                    Json($$"""{"os":"linux","capabilities":{"pty":false,"browser":"none"},"limits":{"maxInlineWriteBytes":{{UploadLimit}},"uploadChunkBytes":4194304,"maxExecOutputBytes":8000,"outputBufferBytes":1048576},"shell":"/bin/sh"}"""),
                "POST /v0/inner/enc_1/exec" => Json(ExecAnswer, ExecStatus),
                "PUT /v0/inner/enc_1/files" => Json("""{"path":"/tmp/x","type":"file","size":2}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }

        private string Lease(string state) =>
            $$"""{"id":"enc_1","preset":"checkup","state":"{{state}}","isolation":{"requested":"vm","actual":"{{(Downgraded ? "sandbox" : "vm")}}","downgraded":{{(Downgraded ? "true" : "false")}}},"pinned":false,"createdAt":"2026-12-01T09:00:00+00:00"}""";

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static EnclaveExecutionRuntimeProvider Provider(Installation installation, TimeSpan? startTimeout = null) => new(
        new EnclaveControlClient(new HttpClient(installation), new Uri("http://enclave.test/v0/"), "key"),
        Options.Create(new EnclaveOptions
        {
            BaseUrl = "http://enclave.test/v0/",
            ApiKey = "key",
            Preset = "checkup",
            Lifetime = TimeSpan.FromHours(1),
            StartTimeout = startTimeout ?? TimeSpan.FromSeconds(5),
            CommandTimeout = TimeSpan.FromSeconds(90),
        }),
        new FixedTime(),
        NullLogger<EnclaveExecutionRuntimeProvider>.Instance);

    private static Task<ExecutionSessionHandle> Open(EnclaveExecutionRuntimeProvider provider) =>
        provider.CreateSessionAsync(new ExecutionSessionRequest("dotnet"));

    [Fact]
    public async Task ASession_IsALeaseThatExpiresByItself_AndIsDeletedWhenItCloses()
    {
        var installation = new Installation();
        var provider = Provider(installation);

        var session = await Open(provider);
        Assert.Equal(0, installation.Count("DELETE /v0/enclaves/enc_1"));
        await provider.CloseSessionAsync(session, TestContext.Current.CancellationToken);
        await provider.CloseSessionAsync(session, TestContext.Current.CancellationToken);

        var lease = installation.Body("POST /v0/enclaves");
        Assert.Equal("checkup", (string?)lease["preset"]);
        Assert.Equal(Now.AddHours(1), lease["timePolicy"]!["expiresAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(1, installation.Count("DELETE /v0/enclaves/enc_1"));
    }

    [Theory]
    [InlineData("failed", false, typeof(EnclaveException))]
    [InlineData("pending", false, typeof(TimeoutException))]
    [InlineData("running", true, typeof(UnisolatedExecutionRuntimeException))]
    public async Task ALeaseThatCannotBeUsed_IsDeleted(string state, bool downgraded, Type expected)
    {
        var installation = new Installation { State = state, Downgraded = downgraded };

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => Open(Provider(installation, TimeSpan.FromMilliseconds(200))));

        Assert.IsType(expected, thrown);
        Assert.Equal(1, installation.Count("DELETE /v0/enclaves/enc_1"));
    }

    [Fact]
    public async Task AnInstallationWithoutRoom_IsAnEnvironmentFailure()
    {
        var installation = new Installation { CreateStatus = HttpStatusCode.TooManyRequests };

        var thrown = await Assert.ThrowsAsync<EnclaveException>(() => Open(Provider(installation)));

        Assert.Equal(FailureCause.Environment, FailureCauses.Of(thrown));
    }

    [Fact]
    public async Task ACommand_KeepsItsArgumentsApart_AndRunsInTheWorkspace()
    {
        var installation = new Installation();
        var provider = Provider(installation);
        var session = await Open(provider);

        await provider.ExecuteAsync(session, new ExecutionCommand(
            "git", ["log", "--format=%s; $HOME"], "src/app", new Dictionary<string, string> { ["A"] = "1" }), TestContext.Current.CancellationToken);

        var exec = installation.Body("POST /v0/inner/enc_1/exec");
        Assert.Equal(["git", "log", "--format=%s; $HOME"], exec["command"]!.AsArray().Select(a => (string)a!));
        Assert.Equal("/workspace/src/app", (string?)exec["cwd"]);
        Assert.Equal("1", (string?)exec["env"]!["A"]);
        Assert.Equal(90, (int?)exec["timeoutSeconds"]);
    }

    [Fact]
    public async Task Output_ComesBackAsTheCommandWroteIt()
    {
        var installation = new Installation { ExecAnswer = Installation.Answer("a.csproj\0b.csproj\0한글\n", "note\n") };
        var provider = Provider(installation);

        var result = await provider.ExecuteAsync(await Open(provider), new ExecutionCommand("git", ["ls-files", "-z"]), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("a.csproj\0b.csproj\0한글\n", result.Output);
        Assert.Equal("note\n", result.Error);
    }

    [Fact]
    public async Task AFailedCommand_KeepsItsOutputAndNamesItsExitCode()
    {
        var installation = new Installation { ExecAnswer = Installation.Answer("1 failed", exitCode: 3) };
        var provider = Provider(installation);

        var result = await provider.ExecuteAsync(await Open(provider), new ExecutionCommand("dotnet", ["test"]), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("1 failed", result.Output);
        Assert.Equal("exit code 3", result.Error);
    }

    [Fact]
    public async Task ACommandStoppedAtTheLimit_Fails()
    {
        var installation = new Installation { ExecAnswer = Installation.Answer("", "", exitCode: null, timedOut: true) };
        var provider = Provider(installation);

        var result = await provider.ExecuteAsync(await Open(provider), new ExecutionCommand("sleep", ["999"]), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("stopped after 5 s", result.Error);
    }

    [Fact]
    public async Task CutOutput_IsAFailure_NotAShorterSuccess()
    {
        var installation = new Installation { ExecAnswer = Installation.Answer("abc", truncated: true) };
        var provider = Provider(installation);

        var result = await provider.ExecuteAsync(await Open(provider), new ExecutionCommand("cat", ["big"]), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("abc", result.Output);
        Assert.Contains("more than 8000 bytes", result.Error);
    }

    [Fact]
    public async Task ACommandThatCannotStartAsAsked_FailsWithTheReason_ButALostLeaseThrows()
    {
        var installation = new Installation
        {
            ExecStatus = HttpStatusCode.UnprocessableEntity,
            ExecAnswer = """{"type":"about:blank","title":"Unprocessable","status":422,"detail":"working_dir cannot be used: /workspace/none","code":"invalid_request"}""",
        };
        var provider = Provider(installation);
        var session = await Open(provider);

        var result = await provider.ExecuteAsync(session, new ExecutionCommand("pwd", [], "none"), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Contains("/workspace/none", result.Error);

        installation.ExecStatus = HttpStatusCode.NotFound;
        installation.ExecAnswer = """{"type":"about:blank","title":"Not found","status":404,"detail":"no such enclave","code":"not_found"}""";
        await Assert.ThrowsAsync<EnclaveException>(() => provider.ExecuteAsync(session, new ExecutionCommand("pwd", []), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AFileOverOneUpload_GoesInPieces_AndIsPutTogether()
    {
        var installation = new Installation { UploadLimit = 64 << 20 };
        var provider = Provider(installation);

        await provider.UploadAsync(await Open(provider), "/tmp/x", new MemoryStream(new byte[EnclaveExecutionRuntimeProvider.UploadPieceBytes + 1]), TestContext.Current.CancellationToken);

        Assert.Equal(2, installation.Count("PUT /v0/inner/enc_1/files"));
        var join = installation.Body("POST /v0/inner/enc_1/exec")["command"]!.AsArray();
        Assert.Equal("/tmp/x", (string?)join[^1]);
    }

    [Fact]
    public async Task ALeaseThatCannotBeDeleted_DoesNotFailTheRunThatEnded()
    {
        var installation = new Installation { DeleteStatus = HttpStatusCode.ServiceUnavailable };
        var provider = Provider(installation);

        await provider.CloseSessionAsync(await Open(provider), TestContext.Current.CancellationToken);

        Assert.Equal(1, installation.Count("DELETE /v0/enclaves/enc_1"));
    }
}
