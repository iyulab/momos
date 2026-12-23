using Momos.Worker.Execution;
using Momos.Worker.Quality;

namespace Momos.Worker.Tests;

internal sealed class FakeStaticQualityExam : IStaticQualityExam
{
    public Task<ExamResultsPayload> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken) =>
        Task.FromResult(new ExamResultsPayload("abc123", [], [], []));
}
