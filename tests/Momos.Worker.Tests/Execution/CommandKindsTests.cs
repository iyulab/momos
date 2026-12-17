using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

public class CommandKindsTests
{
    [Theory]
    [InlineData(CommandKind.Reads, "cd src && grep -rn 'Foo\\|Bar' . 2>/dev/null | head -5")]
    [InlineData(CommandKind.Reads, "for f in *.cs; do cat $f; done")]
    [InlineData(CommandKind.Reads, "LC_ALL=C ls 2>&1")]
    [InlineData(CommandKind.Writes, "cat > T.cs <<'EOF'\nvar x = Run(1);\ndotnet test\nEOF")]
    [InlineData(CommandKind.Writes, "mkdir -p t && cp a t/")]
    [InlineData(CommandKind.Prepares, "cd src && dotnet build -v q | tail -3")]
    [InlineData(CommandKind.Runs, "cat > T.cs <<EOF\nx\nEOF\ndotnet test --filter T 2>&1 | tail -20")]
    [InlineData(CommandKind.Runs, "timeout 60 dotnet run")]
    [InlineData(CommandKind.Runs, "./script.sh > out.txt; cat out.txt")]
    public void AScript_IsTheKindOfItsStrongestPart(CommandKind expected, string script) =>
        Assert.Equal(expected, CommandKinds.Of("sh", ["-c", script]));

    [Theory]
    [InlineData(CommandKind.Reads, "/bin/cat", "a")]
    [InlineData(CommandKind.Prepares, "dotnet", "restore")]
    [InlineData(CommandKind.Runs, "dotnet", "test")]
    [InlineData(CommandKind.Runs, "sh", "total.sh")]
    [InlineData(CommandKind.Runs, "curl", "http://localhost")]
    public void AProgram_IsKnownByItsName(CommandKind expected, string command, string arg) =>
        Assert.Equal(expected, CommandKinds.Of(command, [arg]));
}
