using System.Net;
using IronHive.Abstractions.Exceptions;
using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

public sealed class FailureCausesTests
{
    public static TheoryData<Exception, FailureCause> Exceptions => new()
    {
        { new UnisolatedExecutionRuntimeException("no Docker"), FailureCause.SandboxPolicy },
        { new HttpRequestException("Connection refused"), FailureCause.Environment },
        { new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable), FailureCause.Environment },
        { new HttpRequestException("rejected", null, HttpStatusCode.BadRequest), FailureCause.Unclassified },
        { new RateLimitException("too many requests"), FailureCause.Environment },
        { new TaskCanceledException("one call timed out"), FailureCause.Environment },
        { new InvalidOperationException("model call failed", new HttpRequestException("Connection refused")), FailureCause.Environment },
        { new RunFailedException("no such commit", FailureCause.TargetRepository, new HttpRequestException("x")), FailureCause.TargetRepository },
        { new InvalidOperationException("the network timed out, says the text"), FailureCause.Unclassified },
    };

    [Theory]
    [MemberData(nameof(Exceptions))]
    public void AnExceptionIsPlacedByWhatItIs_NotByItsText(Exception exception, FailureCause expected) =>
        Assert.Equal(expected, FailureCauses.Of(exception));

    [Theory]
    [InlineData("fatal: unable to access 'https://example.invalid/r.git/': Could not resolve host: example.invalid", FailureCause.Environment)]
    [InlineData("fatal: unable to access 'https://example.invalid/r.git/': The requested URL returned error: 503", FailureCause.Environment)]
    [InlineData("fatal: could not read Username for 'https://example.invalid': terminal prompts disabled", FailureCause.SandboxPolicy)]
    [InlineData("fatal: destination path '.' already exists and is not an empty directory.", FailureCause.Unclassified)]
    [InlineData(null, FailureCause.Unclassified)]
    public void AFailedClone_IsPlacedByWhatGitSays(string? error, FailureCause expected) =>
        Assert.Equal(expected, FailureCauses.OfClone(error, credential: null));
}
