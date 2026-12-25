using Microsoft.Extensions.Logging.Abstractions;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Inspection;

public sealed class SchemaLoaderTests
{
    [Theory]
    [InlineData("""<PackageReference Include="Microsoft.EntityFrameworkCore.SqlServer" Version="10.0.11" />""", "sqlserver Microsoft.EntityFrameworkCore.SqlServer 10.0.11")]
    [InlineData("""<PackageVersion Include="Npgsql" Version="9.0.1-rc.1" /><PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="9.0.0" />""", "postgres Npgsql 9.0.1-rc.1")]
    // A version that is a property, and a reference whose version stands elsewhere, say nothing usable.
    [InlineData("""<PackageReference Include="Npgsql" Version="$(NpgsqlVersion)" /><PackageReference Include="Microsoft.Data.SqlClient" /><PackageReference Include="xunit" Version="2.9.3" />""", null)]
    public void TheDriver_IsTheProjectsOwn(string references, string? expected) =>
        Assert.Equal(expected is null ? [] : [expected], SchemaLoader.DriversIn(references).Select(d => $"{d.Engine} {d.Package} {d.Version}"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAProgramThatBuilds_IsOffered(bool builds)
    {
        var runtime = new FakeExecutionRuntimeProvider
        {
            Respond = c => c.Name == "git"
                ? new ExecutionCommandResult(true, """<PackageReference Include="Npgsql" Version="9.0.1" />""", null, 1)
                : new ExecutionCommandResult(builds, null, null, 1),
        };

        Assert.Equal(builds ? ["/tmp/momos/apply-postgres"] : [], await SchemaLoader.PlaceAsync(runtime, new ExecutionSessionHandle("s"), NullLogger.Instance, TestContext.Current.CancellationToken));
    }
}
