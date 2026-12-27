using System.Text.Json;
using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

public class FindingReportingToolsTests
{
    private readonly FindingSink _sink = new();
    private readonly RunOutputLedger _outputs;
    private readonly FindingReportingTools _tools;

    public FindingReportingToolsTests()
    {
        // git grep answers "found" only for lines of this one-line repository.
        var runtime = new FakeExecutionRuntimeProvider
        {
            Respond = c => new ExecutionCommandResult("if (quantity < 0) throw new ArgumentException();".Contains(c.Args[^2], StringComparison.Ordinal), "", null, 1),
        };
        _outputs = new RunOutputLedger(runtime, new ExecutionSessionHandle("s"));
        _tools = new FindingReportingTools(_sink, _outputs);
    }

    private Task<string> Report(string output, string steps = "Send an order without items") =>
        _tools.ReportFinding(FindingCategory.FunctionalDefect, "An empty order is accepted", steps, output);

    [Fact]
    public async Task OutputOfACommandThatRanSomething_IsRecordedWithThatCommand()
    {
        _outputs.AddCommand("dotnet", ["test", "--filter", "Empty"], "  Failed Empty [12 ms]\r\n  Expected: 400\r\n  Actual:   200\r\n", "exit code 1");

        Assert.Equal("Recorded.", await Report("Expected: 400\nActual: 200"));

        var finding = Assert.Single(_sink.Findings);
        Assert.Equal("An empty order is accepted", finding.Description);
        Assert.Equal("Send an order without items\n\n$ dotnet test --filter Empty\nExpected: 400\nActual: 200", finding.Evidence);
    }

    [Theory]
    [InlineData("Expected: 400\nActual: 201", "not returned by any call")]
    [InlineData("Code inspection reveals the quantity is never checked", "not returned by any call")]
    [InlineData("", "must quote")]
    [InlineData("   \n```", "must quote")]
    public async Task OutputNoCallReturned_IsRejected(string output, string why)
    {
        _outputs.AddCommand("dotnet", ["test"], "Expected: 400\nActual: 200", "exit code 1");

        var answer = await Report(output);

        Assert.StartsWith("Rejected", answer);
        Assert.Contains(why, answer);
        Assert.Empty(_sink.Findings);
    }

    [Theory]
    [InlineData("cat", new[] { "Order.cs" })]
    [InlineData("/usr/bin/grep", new[] { "-n", "quantity", "Order.cs" })]
    [InlineData("sh", new[] { "-c", "cd src && grep -rn quantity . | head -20" })]
    [InlineData("bash", new[] { "-lc", "LC_ALL=C sort Order.cs; cat Order.cs" })]
    public async Task OutputOfACommandThatOnlyReads_IsRejected(string command, string[] args)
    {
        _outputs.AddCommand(command, args, "12: accepted without a check", null);

        Assert.Contains("only reads files", await Report("12: accepted without a check"));
        Assert.Empty(_sink.Findings);
    }

    [Fact]
    public async Task AReadingCommandInAPipeline_DoesNotDisqualifyWhatRan()
    {
        _outputs.AddCommand("sh", ["-c", "cd src && dotnet test 2>&1 | tail -5"], "Failed!  - Failed: 1, Passed: 4", null);

        Assert.Equal("Recorded.", await Report("Failed! - Failed: 1, Passed: 4"));
    }

    [Fact]
    public async Task TextOfTheRepository_IsNotAnOutcome_WhateverPrintedIt()
    {
        _outputs.AddCommand("sh", ["-c", "cat Order.cs; dotnet --version"], "if (quantity < 0) throw new ArgumentException();\n11.0.100", null);

        Assert.Contains("does not show that anything happened", await Report("if (quantity < 0) throw new ArgumentException();"));
    }

    [Fact]
    public async Task TextTheAgentTyped_IsNotAnOutcome()
    {
        _outputs.AddCommand("sh", ["-c", "cat > t.py <<'X'\nprint('BUG: negative quantity accepted')\nX"], "", null);
        _outputs.AddCommand("python3", ["t.py"], "BUG: negative quantity accepted", null);

        Assert.Contains("does not show that anything happened", await Report("BUG: negative quantity accepted"));
    }

    [Fact]
    public async Task ALeftOutMiddleAndWhatMomosAdds_DoNotBreakAQuote()
    {
        _outputs.AddCommand("dotnet", ["run"], "starting\nline a\nline b\nUnhandled exception: boom", "exit code 134");

        Assert.Equal("Recorded.", await Report("$ dotnet run\nCommand failed after 31ms: exit code 134\nstdout:\nstarting\n...\nUnhandled exception: boom"));
        Assert.EndsWith("$ dotnet run\nexit code 134\nstarting\n...\nUnhandled exception: boom", Assert.Single(_sink.Findings).Evidence);
    }

    [Fact]
    public async Task WhatSeveralBrowserCallsShowed_IsOneQuote_EachPartUnderItsCall()
    {
        _outputs.AddBrowserCall("browser_snapshot", "", "- cell \"2\"\n- cell \"Cancelled\"");
        _outputs.AddBrowserCall("browser_network_requests", "", "7. [POST] /cancel/2 => [303] See Other");
        _outputs.AddCommand("cat", ["notes.txt"], "a line of a file", null);

        Assert.StartsWith("Rejected: Output was not returned", await Report("- cell \"Cancelled\"\n...\na line of a file"));
        Assert.StartsWith("Rejected: Output was not returned", await Report("- cell \"Cancelled\"\n...\nthe order is gone"));
        Assert.Equal("Recorded.", await Report("- cell \"Cancelled\"\n...\n[POST] /cancel/2 => [303] See Other"));
        Assert.EndsWith("$ browser_snapshot\n- cell \"Cancelled\"\n\n$ browser_network_requests\n[POST] /cancel/2 => [303] See Other", Assert.Single(_sink.Findings).Evidence);
    }

    [Fact]
    public async Task WhatAScriptInThePageGotBack_IsEvidence_AndWhatItSaysItselfIsNot()
    {
        const string script = "async () => { const r = await fetch('/api/orders', { method: 'POST' }); return 'the order is stored twice, status ' + r.status; }";
        var tool = new TracedBrowserTool(
            AIFunctionFactory.Create((string function) => $"### Result\n\"the order is stored twice, status 201\"\n### Ran Playwright code\nawait page.evaluate('{function}')", "browser_evaluate"),
            new ToolCallTraceSink(), _outputs);
        await tool.InvokeAsync(new AIFunctionArguments { ["function"] = script }, TestContext.Current.CancellationToken);

        Assert.True(_outputs.Typed("/api/orders"));
        Assert.StartsWith("Rejected: Every line of Output is text from", await Report("the order is stored twice, status"));
        Assert.StartsWith("Rejected: Output was not returned", await Report("await page.evaluate('async"));
        Assert.Equal("Recorded.", await Report("the order is stored twice, status 201"));
    }

    [Fact]
    public async Task JsonReturnedAsText_CanBeQuotedAsJson()
    {
        _outputs.AddBrowserCall("browser_evaluate", "", """
            ### Result
            "{\"value\":[{\"Id\":\"3b79-0\",\"Round\":1},{\"Id\":\"3b79-1\",\"Round\":1}]}"
            """, "async () => JSON.stringify(await (await fetch('/rounds')).json())");

        Assert.Equal("Recorded.", await Report("{\"Id\": \"3b79-0\", \"Round\": 1},\n{\n  \"Id\": \"3b79-1\",\n  \"Round\": 1\n}"));
        Assert.StartsWith("Rejected", await Report("{\"Id\": \"3b79-0\", \"Round\": 2}"));
    }

    [Fact]
    public async Task WhereLinesAreLeftOutWithoutAMark_TheMarkIsPutIn()
    {
        _outputs.AddBrowserCall("browser_snapshot", "", "- row:\n  - cell \"first\"\n  - cell \"Design\"\n- row:\n  - cell \"second\"\n  - cell \"Design\"");

        Assert.Equal("Recorded.", await Report("- cell \"first\"\n- cell \"second\"\n- cell \"Design\""));
        Assert.EndsWith("$ browser_snapshot\n- cell \"first\"\n...\n- cell \"second\"\n- cell \"Design\"", Assert.Single(_sink.Findings).Evidence);
        Assert.Contains("not in this order", await Report("- cell \"second\"\n- cell \"first\""));
    }

    [Fact]
    public async Task ARefusedQuote_IsAnsweredWithTheLineThatWasNotReturned_AndTheLogDoesNotGetIt()
    {
        _outputs.AddBrowserCall("browser_snapshot", "", "- cell \"1\"\n- cell \"Design\"\n- cell \"Open\"");

        Assert.EndsWith("`browser_snapshot` returned all of it but this: - row \"1 Design\"", await Report("- cell \"Design\"\n- row \"1 Design\"\n- cell \"Open\""));
        Assert.EndsWith("None of its lines was returned by any call.", await Report("two rounds are stored"));
        Assert.DoesNotContain("Design", Assert.Single(_tools.Refusals));
    }

    [Fact]
    public async Task WhatTheBrowserShowed_IsEvidence_EvenWhenTheRepositoryHasTheText()
    {
        var result = JsonSerializer.SerializeToElement(new { content = new[] { new { type = "text", text = "- alert: quantity < 0" } } });
        var tool = new TracedBrowserTool(
            AIFunctionFactory.Create((string element) => result, "browser_click"), new ToolCallTraceSink(), _outputs);
        // The agent gets the text itself, to quote as it stands.
        Assert.Equal("- alert: quantity < 0", await tool.InvokeAsync(new AIFunctionArguments { ["element"] = "Save" }, TestContext.Current.CancellationToken));

        Assert.Equal("Recorded.", await Report("alert: quantity < 0"));
        Assert.Contains("$ browser_click Save\n", Assert.Single(_sink.Findings).Evidence);
    }
}
