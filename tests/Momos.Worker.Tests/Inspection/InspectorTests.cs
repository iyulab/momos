using IronHive.Agent.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Momos.Worker.Agent;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Tests.Agent;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Inspection;

public sealed class InspectorTests
{
    private static readonly ProjectInfo Project = new(Guid.NewGuid(), "acme", "https://example.invalid/acme.git", null, "Take orders.", "Reliable.", "The shop.");

    private readonly FakeExecutionRuntimeProvider _runtime = new()
    {
        // "dotnet test" fails with an outcome; git grep finds nothing in the repository.
        Respond = c => c is { Name: "git", Args: ["show", ..] } || c.Name == "cat"
            ? new ExecutionCommandResult(true, "class Order\n{\n    Submit();\n}", null, 1)
            : c.Name == "git"
            ? new ExecutionCommandResult(false, null, "exit code 1", 1)
            : new ExecutionCommandResult(false, "Expected: 400\nActual: 200", "exit code 1", 1),
    };

    private static ChatResponse Call(string tool, Dictionary<string, object?> args, long tokens = 10) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, args)]))
        {
            Usage = new UsageDetails { TotalTokenCount = tokens },
        };

    private static ChatResponse Done() => new(new ChatMessage(ChatRole.Assistant, "done"));

    private static FakeChatClient Pass(params ChatResponse[] turns) => new(turns, Done());

    private static ChatResponse Setup(string notes) => Call("RecordSetup", new() { ["notes"] = notes, ["exampleTest"] = "tests/ExampleTest.cs" });

    private static ChatResponse Area(string name) =>
        Call("ProposeArea", new() { ["name"] = name, ["files"] = $"{name}.cs", ["expectedBehavior"] = "it works" });

    private static ChatResponse Suspect(string title, string file = "Order.cs") =>
        Call("ProposeSuspicion", new() { ["title"] = title, ["file"] = file, ["lines"] = "3", ["trigger"] = "no items", ["expected"] = "400" });

    private static ChatResponse Try() => Call("RunCommand", new() { ["command"] = "dotnet", ["args"] = new[] { "test" } });

    private static ChatResponse Report(string output = "Expected: 400\nActual: 200", string description = "An empty order is accepted") => Call("ReportFinding", new()
    {
        ["category"] = FindingCategory.FunctionalDefect,
        ["description"] = description,
        ["steps"] = "Send one",
        ["output"] = output,
    });

    private static ChatResponse Read(string file = "Order.cs") => Call("RunCommand", new() { ["command"] = "cat", ["args"] = new[] { file } });

    private static ChatResponse Drop(string? wentThrough = "Expected: 400") => Call("DropSuspicion", new() { ["reason"] = "It answered 400.", ["wentThrough"] = wentThrough });

    private sealed class Database : ISessionServices
    {
        public IReadOnlyList<string> Offered => ["postgres"];

        public Task<StartedSessionService> StartAsync(ExecutionSessionHandle session, string service, CancellationToken cancellationToken = default) =>
            Task.FromResult(new StartedSessionService(service, $"Host={service}", null));
    }

    private ISessionServices? _services;
    private ISandboxBrowser? _sandboxBrowser;
    private ProjectInfo _project = Project;
    private TimeProvider _clock = TimeProvider.System;

    /// <summary>The pass over the stored data, which every inspection of a repository has right after the survey.</summary>
    private FakeChatClient _storedData = Pass();

    /// <summary>The pass that starts the application, which there is when an area is about its screens.</summary>
    private FakeChatClient? _application;

    /// <summary>The pass that puts records into it, which there is once it started.</summary>
    private FakeChatClient? _records;

    /// <summary>The pass that sets up the project's database, which there is when there are services.</summary>
    private FakeChatClient _database = Pass(Call("GiveUpDatabase", new() { ["reason"] = "It keeps no data." }));

    /// <summary>The pass that writes a test for it, which there is once it was set up and no application runs.</summary>
    private FakeChatClient? _databaseTest;

    private async Task<InspectionRecord> InspectAsync(InspectionOptions? options, params FakeChatClient[] passes)
    {
        if (_project.RepositoryUrl is not null)
        {
            FakeChatClient?[] setup = [passes[0], _services is null ? null : _database, _application, _services is null ? null : _databaseTest, _storedData, _records];
            passes = [.. setup.OfType<FakeChatClient>(), .. passes[1..]];
        }

        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FakeChatClientProvider(passes));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(_runtime);
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddSingleton(_clock);
        services.AddIronHiveAgentEngine();
        var inspector = new Inspector(
            services.BuildServiceProvider().GetRequiredService<IInspectionAgentLoopFactory>(), _runtime,
            Options.Create(options ?? new InspectionOptions()), _clock, NullLogger<Inspector>.Instance, _services, _sandboxBrowser);
        var session = new ExecutionSessionHandle("s");
        var record = new InspectionRecord(_runtime, session);
        await inspector.InspectAsync(session, _project, "orders first", browser: null, record, CancellationToken.None);
        return record;
    }

    private static string Prompt(FakeChatClient pass) => string.Join('\n', pass.LastMessages!.Where(m => m.Role == ChatRole.User).Select(m => m.Text));

    private static string[] Outcomes(InspectionRecord record) =>
        [.. record.ToolCalls.Calls.Where(c => c.Tool.StartsWith("Suspicion", StringComparison.Ordinal)).Select(c => $"{c.Tool} {c.Summary} {c.Success}")];

    [Fact]
    public async Task EachSuspicion_IsTriedInItsOwnPass_WithWhatTheEarlierOnesLearned()
    {
        var survey = Pass(Setup("dotnet test --filter X"), Area("ordering"));
        var area = Pass(Suspect("empty order"), Suspect("late order"));
        var first = Pass(Try(), Report());
        var second = Pass(Try(), Drop());

        var record = await InspectAsync(null, survey, area, first, second);

        Assert.Equal("An empty order is accepted", Assert.Single(record.Findings.Findings).Description);
        Assert.Equal(["SuspicionConfirmed empty order True", "SuspicionDropped late order True"], Outcomes(record));
        Assert.Null(record.IncompleteReason);
        Assert.Contains("orders first", Prompt(survey));
        Assert.Contains("ordering.cs", Prompt(area));
        Assert.Contains("dotnet test --filter X", Prompt(first));
        Assert.Contains("tests/ExampleTest.cs\nclass Order", Prompt(first));
        Assert.Contains("3:     Submit();", Prompt(first));
        Assert.Contains("Suspected: empty order", Prompt(first));
        Assert.DoesNotContain("Suspected: empty order", Prompt(second));
    }

    [Fact]
    public async Task AProjectWithoutARepository_IsTriedByUsingIt()
    {
        _project = Project with { RepositoryUrl = null };
        _services = new Database();
        FakeChatClient survey = Pass(Area("ordering")), area = Pass(Suspect("a negative quantity")), check = Pass(Try(), Drop());

        var record = await InspectAsync(null, survey, area, check);

        Assert.Equal(["SuspicionDropped a negative quantity True"], Outcomes(record));
        Assert.Contains("there are no files to look for", Prompt(survey));
        Assert.Contains("a negative number", Prompt(area));
        Assert.Contains("There is no code to read", Prompt(check));
        Assert.All([survey, area, check], p => Assert.DoesNotMatch("existing tests|example test|read the code", Prompt(p).ToLowerInvariant()));
    }

    [Fact]
    public async Task AFindingItsTesterThinksBetterOf_IsTakenBack_AndOnlyThen()
    {
        static ChatResponse Withdraw() => Call("WithdrawFinding", new() { ["reason"] = "The page says so." });

        var record = await InspectAsync(null, Pass(Area("ordering")), Pass(Suspect("one"), Suspect("two"), Suspect("three")),
            Pass(Try(), Report(), Drop()), Pass(Try(), Report("Actual: 200"), Drop(), Withdraw()), Pass(Try(), Withdraw(), Drop()));

        Assert.Equal(["SuspicionConfirmed one True", "SuspicionDropped two True", "SuspicionDropped three True"], Outcomes(record));
        Assert.Single(record.Findings.Findings);
    }

    private static ChatResponse Records(params string[] names) => Call("NameRecords", new() { ["records"] = names });

    private static ChatResponse Rule(string rule, string? enforcedAt = null, string? brokenBy = "do it", bool ordinary = false, string on = "Order", bool onlyOnce = false, string? harm = "the total counts it twice") => Call("RecordRule", new()
    {
        ["record"] = on,
        ["rule"] = rule,
        ["file"] = "Order.cs",
        ["lines"] = "3",
        ["enforcedAt"] = enforcedAt,
        ["brokenBy"] = brokenBy,
        ["harm"] = harm,
        ["ordinaryWork"] = ordinary,
        ["onlyOnce"] = onlyOnce,
    });

    [Fact]
    public async Task ARuleNothingEnforces_IsTried_AndAnEnforcedOneIsNot()
    {
        _storedData = Pass(Records("Order"), Rule("an order has a customer", enforcedAt: "Order.cs 2-3"), Rule("a number exists once", brokenBy: "submit the form twice"));
        var area = Pass(Suspect("empty order"));
        var rule = Pass(Try(), Drop());

        var record = await InspectAsync(null, Pass(Area("ordering")), area, rule, Pass(Try(), Drop()));

        Assert.Equal(["SuspicionDropped Order: nothing enforces that a number exists once True", "SuspicionDropped empty order True"], Outcomes(record));
        Assert.Contains("ordering.cs", Prompt(_storedData));
        Assert.Contains("Trigger: submit the form twice", Prompt(rule));
        Assert.Contains("this goes wrong: the total counts it twice", Prompt(rule));
        Assert.Contains("3:     Submit();", Prompt(rule));
        Assert.Contains("- Order: nothing enforces that a number exists once", Prompt(area));
    }

    [Fact]
    public async Task OfMoreUnenforcedRulesThanCanBeTried_ThoseOrdinaryWorkBreaksComeFirst()
    {
        _storedData = Pass(Records("Order"), Rule("r1"), Rule("r2", ordinary: true), Rule("r3", ordinary: true));

        var record = await InspectAsync(new InspectionOptions { MaxStoredRulesTried = 2 }, Pass(Area("a")), Pass(), Pass(Try(), Drop()), Pass(Try(), Drop()));

        Assert.Equal(["SuspicionDropped Order: nothing enforces that r2 True", "SuspicionDropped Order: nothing enforces that r3 True"], Outcomes(record));
    }

    [Fact]
    public async Task OfTheRulesOrdinaryWorkBreaks_OneOfEveryRecordComesFirst()
    {
        _storedData = Pass(Records("Order", "Proof"), Rule("r1", ordinary: true), Rule("r2", ordinary: true), Rule("r3", ordinary: true, on: "Proof"));

        var record = await InspectAsync(new InspectionOptions { MaxStoredRulesTried = 2 }, Pass(Area("a")), Pass(), Pass(Try(), Drop()), Pass(Try(), Drop()));

        Assert.Equal(["SuspicionDropped Order: nothing enforces that r1 True", "SuspicionDropped Proof: nothing enforces that r3 True"], Outcomes(record));
    }

    [Fact]
    public async Task OfTheRulesOrdinaryWorkBreaks_WhatMayExistOnlyOnceComesFirst()
    {
        _storedData = Pass(Records("Order", "Proof"), Rule("r1", ordinary: true), Rule("r2", ordinary: true, on: "Proof"), Rule("r3", ordinary: true, on: "Proof", onlyOnce: true));

        var record = await InspectAsync(new InspectionOptions { MaxStoredRulesTried = 1 }, Pass(Area("a")), Pass(), Pass(Try(), Drop()));

        Assert.Equal(["SuspicionDropped Proof: nothing enforces that r3 True"], Outcomes(record));
    }

    [Fact]
    public async Task WhoReportsADefect_IsShownWhatTheRepositorySaysAboutIt_AndMayTakeItBack()
    {
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c switch
        {
            { Name: "git", Args: ["grep", "-o", ..] } => new ExecutionCommandResult(true, "HEAD:src/Order.cs:2:OrderState", null, 1),
            { Name: "git", Args: ["show", "HEAD:src/Order.cs"] } => new ExecutionCommandResult(true, "// It stays settled on purpose.\nOrderState Next()", null, 1),
            _ => respond(c),
        };
        var check = Pass(Try(), Report(description: "OrderState stays as it is"), Call("WithdrawFinding", new() { ["reason"] = "src/Order.cs:1 It stays settled on purpose." }));

        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("s")), check);

        Assert.Empty(record.Findings.Findings);
        Assert.Contains("src/Order.cs:1 // It stays settled on purpose.", string.Join('\n', check.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString())));
    }

    private static ChatResponse Identity(string on, string[] by, string? checkedAt = null, string? twiceBy = "submit the form twice", string? harm = "it is counted twice") => Call("RecordIdentity", new()
    {
        ["record"] = on,
        ["toldApartBy"] = by,
        ["file"] = "Order.cs",
        ["lines"] = "3",
        ["checkedAt"] = checkedAt,
        ["twiceBy"] = twiceBy,
        ["harm"] = harm,
    });

    private void Repository(params string[] lines)
    {
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c is { Name: "git", Args: ["grep", ..] }
            ? new ExecutionCommandResult(true, string.Join('\n', lines.Select(l => c.Args.Contains("-h") ? l[(l.LastIndexOf(':') + 1)..] : l)), null, 1)
            : respond(c);
    }

    private string Answers() =>
        string.Join('\n', _storedData.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()));

    [Fact]
    public async Task ARecordNotToldApart_IsAskedFor_WhateverOtherRuleItHas()
    {
        _storedData = new FakeChatClient(
            [Records("Order", "OrderItem", "Proof", "Memo"), Rule("r1", "Order.cs 2", on: "OrderItem"), Identity("dbo.Order", ["No"], checkedAt: "Order.cs 2"), Identity("dbo.Order", ["No"], checkedAt: "Order.cs 2"),
                Identity("Memo", []), Identity("Memo", []), Done()], Done());

        await InspectAsync(null, Pass(Area("a")), Pass());

        Assert.Contains("tells two of them apart: OrderItem, Proof.", Prompt(_storedData));
    }

    [Fact]
    public async Task ATesterThatWritesNothingDownWhenAskedForAll_IsAskedForOneRecordAtATime_AndGoesOnFromThere()
    {
        _storedData = new FakeChatClient(
            [Records("Order", "Proof"), Done(), Done(), Identity("Order", []), Identity("Order", []), Done(), Identity("Proof", []), Identity("Proof", [])], Done());

        await InspectAsync(null, Pass(Area("a")), Pass());

        Assert.Equal(["Order", "Proof"], AskedAlone());
    }

    [Fact]
    public async Task ATesterThatNeverWritesAnythingDown_IsLetGoAfterThreeRecords()
    {
        _storedData = new FakeChatClient([Records("A", "B", "C", "D", "E")], Done());

        await InspectAsync(null, Pass(Area("a")), Pass());

        Assert.Equal(["A", "B", "C"], AskedAlone());
    }

    private IEnumerable<string> AskedAlone() =>
        _storedData.LastMessages!.Where(m => m.Role == ChatRole.User && m.Text.StartsWith("Leave the other records", StringComparison.Ordinal))
            .Select(m => m.Text.Split("only this one: ")[1].Split('.')[0]);

    [Fact]
    public async Task ATesterThatGetsOnWithWhatItOwes_IsAskedForTheRest_AndLetGoOnceItDoesNot()
    {
        _storedData = new FakeChatClient(
            [Records("Order", "Proof"), Done(), Identity("Order", []), Identity("Order", []), Done()], Done());

        await InspectAsync(null, Pass(Area("a")), Pass());

        var asked = _storedData.LastMessages!.Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();
        Assert.Single(asked, t => t.StartsWith("Of these records it is not said yet what tells two of them apart: Order, Proof.", StringComparison.Ordinal));
        Assert.Single(asked, t => t.StartsWith("Of these records it is not said yet what tells two of them apart: Proof.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhatMayBeStoredTwice_IsTriedBeforeOtherRules_InTheOrderUsersWriteThem_AndLastWhenItTakesManyColumnsToSay()
    {
        _storedData = Pass(Records("Order", "Log", "Proof", "Line"), Rule("r1", ordinary: true),
            Identity("Log", ["OrderId", "From", "To", "By"]), Identity("Log", ["OrderId", "From", "To", "By"]), Identity("Log", ["OrderId", "From", "To", "By"]),
            Identity("Line", ["OrderId", "LineNo"]), Identity("Line", ["OrderId", "LineNo"]),
            Identity("Proof", ["ItemId"]), Identity("Proof", ["ItemId", "Round"]));

        var record = await InspectAsync(new InspectionOptions { MaxStoredRulesTried = 3 }, Pass(Area("a")), Pass(), Pass(Try(), Drop()), Pass(Try(), Drop()), Pass(Try(), Drop()));

        Assert.Equal(
            ["SuspicionDropped Proof: nothing enforces that no two are stored with the same ItemId and Round True",
             "SuspicionDropped Line: nothing enforces that no two are stored with the same OrderId and LineNo True",
             "SuspicionDropped Order: nothing enforces that r1 True"],
            Outcomes(record));
    }

    [Fact]
    public async Task WhatIsNumberedUnderItsParent_IsTriedFirst_AndALogLast()
    {
        Repository("create table proof (\n  item_id uuid,\n  round integer\n);");
        static ChatResponse[] Told(string on, params string[] by) => [Identity(on, by), Identity(on, by)];
        _storedData = Pass([Records("OrderStateLog", "Catalog", "Proof"), .. Told("OrderStateLog", "OrderId", "State"), .. Told("Catalog", "Name"), .. Told("Proof", "ItemId", "Round")]);

        var record = await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Try(), Drop()), Pass(Try(), Drop()), Pass(Try(), Drop()));

        Assert.Equal(["Proof", "Catalog", "OrderStateLog"], Outcomes(record).Select(o => o.Split(' ')[1].TrimEnd(':')));
    }

    [Theory]
    [InlineData("HEAD:db/Proof.sql:9: CONSTRAINT UK UNIQUE NONCLUSTERED ([ItemId] ASC, [Round] ASC)", true)]
    [InlineData("HEAD:db/Proof.sql:9: CREATE UNIQUE INDEX UK_Round ON dbo.Proof (Round)", true)]
    [InlineData("HEAD:src/a-database-project-with-a-long-path/of/several/folders/schema/tables/generated/Proof.sql:19:     CONSTRAINT [UK_Proof_WhichSpellsOutTheColumnsItIsOver_ItemId_Round] UNIQUE NONCLUSTERED ([ItemId] ASC, [Round] ASC)", true)]
    [InlineData("HEAD:src/Context.cs:9: Entity<Proof>().HasIndex(p => new { p.ItemId, p.Round }).IsUnique()", true)]
    [InlineData("HEAD:src/Context.cs:9: Entity<Proof>().HasIndex(p => p.Round).IsUnique()", true)]
    [InlineData("HEAD:src/Context.cs:9: Entity<Proof>().HasIndex(p => p.Round).IsUnique(false)", false)]
    [InlineData("HEAD:src/Context.cs:9: Entity<Proof>().HasIndex(p => p.Round)", false)]
    [InlineData("HEAD:db/Proof.sql:9: CREATE UNIQUE INDEX UK_Token ON dbo.Proof (ShareToken) WHERE ShareToken IS NOT NULL", false)]
    [InlineData("HEAD:db/Proof.sql:9: UNIQUE (ItemId, Round, SentAt)", false)]
    [InlineData("HEAD:db/Proof.sql:9: CREATE UNIQUE INDEX UK_Round ON dbo.Proof (Round) WHERE Round IS NOT NULL", false)]
    public async Task WhetherTheSchemaRefusesTheSecondOne_IsLookedUp(string constraint, bool holds)
    {
        Repository(constraint);
        _storedData = Pass(Records("Proof"), Identity("Proof", ["ItemId", "Round"]), Identity("Proof", ["ItemId", "Round"]));

        var record = await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Try(), Drop()));

        Assert.Equal(holds ? 0 : 1, Outcomes(record).Length);
        Assert.Contains(constraint["HEAD:".Length..], Answers());
    }

    [Fact]
    public async Task AnIdentityOfManyColumns_IsAskedForTheFewThatAPersonGoesBy()
    {
        _storedData = Pass(Records("Proof"), Identity("Proof", ["ItemId", "Round", "SentAt", "Note"]), Identity("Proof", ["ItemId", "Round"]), Identity("Proof", ["ItemId", "Round"]));

        var record = await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Try(), Drop()));

        Assert.Contains("These 4 columns describe Proof.", Answers());
        Assert.Equal(["SuspicionDropped Proof: nothing enforces that no two are stored with the same ItemId and Round True"], Outcomes(record));
    }

    [Theory]
    [InlineData("ItemId", "May two of them rightly have the same ItemId?")]
    [InlineData(null, "the first one entered again")]
    public async Task AnIdentityNothingHolds_IsAskedOnceMore_WithTheDefinitionAtHand(string? column, string asked)
    {
        _storedData = Pass(Records("Proof"), Identity("Proof", column is null ? [] : [column]));

        await InspectAsync(null, Pass(Area("a")), Pass());

        Assert.Contains(asked, Answers());
        Assert.Contains("This is what you gave as Proof:", Answers());
    }

    [Theory]
    [InlineData("CREATE TABLE [dbo].[Proof] (\n [Id] INT IDENTITY,\n [ItemId] INT NOT NULL,\n [Round] INT NOT NULL,\n [Note] NVARCHAR(9)\n) ON [PRIMARY]\nCREATE TABLE Other (\n Size INT\n)", "Round")]
    [InlineData("create table if not exists proof (\n  item_id uuid,\n  round smallint, weight integer,\n  printed text\n);", "round, weight")]
    [InlineData("CREATE TABLE Proof (\n ItemId INT,\n Note TEXT\n);", null)]
    public async Task ThatTwoAlikeMayStand_IsAskedAgain_WhenTheRecordHasANumberThatMayCountIt(string table, string? named)
    {
        Repository(table);
        _storedData = Pass(Records("Proof"), Identity("Proof", []), Identity("Proof", []), Identity("Proof", []));

        await InspectAsync(null, Pass(Area("a")), Pass());

        Assert.Equal(named is null ? 0 : 1, Answers().Split("has these whole numbers").Length - 1);
        Assert.Contains(named is null ? "Recorded." : $"Proof has these whole numbers: {named}. ", Answers());
        Assert.EndsWith("Recorded.", Answers().TrimEnd());
    }

    [Theory]
    [InlineData("Order.cs 9", 1)]
    [InlineData("Guard.cs 9", 0)]
    public async Task AnIndexOverOtherColumns_IsNoCheck(string checkedAt, int tried)
    {
        Repository("HEAD:Order.cs:9: CREATE UNIQUE INDEX UK_Token ON dbo.Proof (Token) WHERE Token IS NOT NULL");
        _storedData = Pass(Records("Proof"), Identity("Proof", ["ItemId", "Round"]), Identity("Proof", ["ItemId", "Round"], checkedAt: checkedAt), Identity("Proof", ["ItemId", "Round"]));

        Assert.Equal(tried, Outcomes(await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Try(), Drop()))).Length);
    }

    [Theory]
    [InlineData("CREATE NONCLUSTERED INDEX IX_Item ON Proof (ItemId);\nCREATE UNIQUE INDEX UK_Token ON Proof (Token);", 1)]
    [InlineData("CREATE TABLE Proof (\n Id INT PRIMARY KEY,\n ItemId INT,\n Round INT\n);", 1)]
    [InlineData("CREATE TABLE Proof (\n ItemId INT,\n Round INT,\n CONSTRAINT UK_Proof UNIQUE\n (\n  [ItemId] ASC,\n  [Round] ASC\n )\n);", 0)]
    [InlineData("CREATE TRIGGER OneRound ON Proof AFTER INSERT AS\nIF EXISTS (SELECT 1) ROLLBACK;", 0)]
    public async Task ACheckCitedInSql_HasToStandThere(string sql, int tried)
    {
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c is { Name: "git", Args: ["show", "HEAD:Proof.sql"] } ? new ExecutionCommandResult(true, sql, null, 1) : respond(c);
        static ChatResponse Cited() => Identity("Proof", ["ItemId", "Round"], checkedAt: "Proof.sql 1-9");
        _storedData = Pass(Records("Proof"), Cited(), Cited(), Identity("Proof", ["ItemId", "Round"]));

        Assert.Equal(tried, Outcomes(await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Try(), Drop()))).Length);
    }

    [Fact]
    public async Task AnIdentityWithoutAnActionOrHarm_IsNotTried()
    {
        _storedData = Pass(Records("Order"), Identity("Order", ["No"]), Identity("Order", ["No"], twiceBy: null), Identity("Order", ["No"], harm: null));

        Assert.Empty(Outcomes(await InspectAsync(null, Pass(Area("a")), Pass())));
    }

    [Fact]
    public async Task TablesTheSchemaDefinesAndNobodyNamed_AreShownOnce()
    {
        Repository("CREATE TABLE [dbo].[Order] (", "create table if not exists proof(", "public DbSet<Model.Memo> Memos => Set<Model.Memo>();");
        _storedData = Pass(Records("Order"), Records("proof"));

        await InspectAsync(null, Pass(Area("a")), Pass());

        Assert.Contains("The schema also defines: proof, Memo.", Answers());
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(Answers(), "also defines"));
    }

    [Fact]
    public async Task APassOverTheStoredDataThatWritesNothingDown_IsAskedOnce()
    {
        await InspectAsync(null, Pass(Area("a")), Pass());

        Assert.Contains(InspectionPrompts.StoredRulesNotBegun, Prompt(_storedData));
    }

    [Fact]
    public async Task ARuleSaidToBeHeldByNothing_IsHeldAgainstTheRepositorysConstraintsOnce()
    {
        const string index = "db/Order.sql:14:    CONSTRAINT UK_No UNIQUE (OrderNo)";
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c is { Name: "git", Args: ["grep", ..] } && !c.Args.Contains("Expected: 400")
            ? new ExecutionCommandResult(true, $"HEAD:{index}\nHEAD:db/OrderItem.sql:3: UNIQUE (LineNo)\nHEAD:src/Context.cs:9: Entity<Order>().HasIndex(o => o.No)\nHEAD:src/Other.cs:1: check(Ordering)\n", null, 1)
            : respond(c);
        _storedData = Pass(Records("Order"), Rule("numbers differ", on: "dbo.Order"), Rule("numbers differ", "db/Order.sql 14", on: "dbo.Order"), Rule("r2", on: "dbo.Order"));

        var record = await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Try(), Drop()));

        var shown = string.Join('\n', _storedData.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()));
        Assert.Contains(index, shown);
        Assert.Contains("src/Context.cs:9:", shown);
        Assert.DoesNotContain("LineNo", shown);
        Assert.DoesNotContain("Ordering", shown);
        Assert.Equal(["SuspicionDropped dbo.Order: nothing enforces that r2 True"], Outcomes(record));
    }

    [Fact]
    public async Task ARuleBeforeTheRecordsAreNamed_IsRejected()
    {
        _storedData = Pass(Rule("r1"));

        Assert.Empty(Outcomes(await InspectAsync(null, Pass(Area("a")), Pass())));
    }

    [Fact]
    public async Task ARuleWithNoPlace_NeedsAnActionThatBreaksIt_AndSomebodyWorseOff()
    {
        _storedData = Pass(Records("Order"), Rule("r1", brokenBy: null), Rule("r1", harm: null));

        Assert.Empty(Outcomes(await InspectAsync(null, Pass(Area("a")), Pass())));
    }

    [Theory]
    [InlineData("src/Order.cs 40-52", "src/Order.cs")]
    [InlineData("src/Order.cs:40", "src/Order.cs")]
    [InlineData("My App/Order.sql", "My App/Order.sql")]
    [InlineData("src/Order.cs 40-52; src/Import.cs 8", "src/Order.cs")]
    [InlineData("src/Order.cs L40-L52 (the unique index)", "src/Order.cs")]
    public async Task ThePlaceThatEnforcesARule_IsLookedUp(string enforcedAt, string file)
    {
        _storedData = Pass(Records("Order"), Rule("r1", enforcedAt));

        var record = await InspectAsync(null, Pass(Area("a")), Pass());

        Assert.Empty(Outcomes(record));
        Assert.Contains(_runtime.ExecutedCommands, c => c.Command.Name == "git" && c.Command.Args.Contains($"HEAD:{file}"));
    }

    [Fact]
    public async Task AServiceThatWasStarted_IsKnownToTheTestersAfterIt_EvenWithoutADatabaseInIt()
    {
        _services = new Database();
        var survey = Pass(Setup("dotnet test"), Area("ordering"));
        _database = Pass(Call("StartService", new() { ["service"] = "postgres" }), Call("GiveUpDatabase", new() { ["reason"] = "No schema in the repository." }));
        var area = Pass(Suspect("empty order"));
        var check = Pass(Try(), Drop());

        await InspectAsync(null, survey, area, check);

        Assert.DoesNotContain(survey.LastOptions!.Tools!, t => t.Name == "StartService");
        Assert.Contains("There are: postgres.", Prompt(_database));
        Assert.Contains("dotnet test", Prompt(_database));
        Assert.Contains("postgres: host postgres, connect with Host=postgres", Prompt(area));
        Assert.Contains("postgres: host postgres, connect with Host=postgres", Prompt(check));
        Assert.DoesNotContain(area.LastOptions!.Tools!, t => t.Name == "StartService");
        Assert.Contains(check.LastOptions!.Tools!, t => t.Name == "StartService");
        Assert.Contains("cannot start their own", Prompt(check));
    }

    [Fact]
    public async Task ADatabaseThatWasProvedToWork_IsWhatEveryTesterStartsFrom()
    {
        _services = new Database();
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c.Name == "sh" ? new ExecutionCommandResult(true, "stored 1", null, 1) : respond(c);
        _database = Pass(
            Call("StartService", new() { ["service"] = "postgres" }),
            Call("RecordDatabase", new() { ["resetCommand"] = "dotnet run --project /tmp/reset", ["connection"] = "Host=postgres;Database=shop" }));
        _databaseTest = Pass(Call("RecordDatabaseTest", new()
        {
            ["test"] = "tests/OrderOnDatabase.cs",
            ["command"] = "DB=Host=postgres dotnet test --filter OrderOnDatabase",
            ["storedBy"] = "Submit",
            ["notes"] = "An order needs a customer.",
        }));
        var cannot = Call("DropSuspicion", new() { ["reason"] = "Nobody can sign in.", ["cannotBeRun"] = true });
        var check = Pass(Try(), cannot, cannot);

        var record = await InspectAsync(null, Pass(Setup("dotnet build"), Area("ordering")), Pass(Suspect("empty order")), check);

        // Once: whoever still cannot run it then has another reason.
        Assert.Equal(["SuspicionNotRunnable empty order False"], Outcomes(record));
        Assert.Single(check.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => r.Result?.ToString()?.Contains("tests/OrderOnDatabase.cs ran here", StringComparison.Ordinal) == true);
        Assert.Contains("dotnet run --project /tmp/reset", Prompt(_databaseTest));
        var prompt = Prompt(check);
        Assert.Contains("dotnet run --project /tmp/reset", prompt);
        Assert.Contains("Host=postgres;Database=shop", prompt);
        Assert.Contains("DB=Host=postgres dotnet test --filter OrderOnDatabase", prompt);
        Assert.Contains("An order needs a customer.", prompt);
        Assert.Contains("run the reset command first", prompt);
        Assert.Contains("do not write that out again", prompt);
        Assert.Contains("dotnet build", prompt);
        Assert.DoesNotContain("tests/ExampleTest.cs", prompt);
        Assert.Contains("written before it was there", prompt);
        Assert.DoesNotContain("cannot start their own", prompt);
    }

    [Fact]
    public async Task ATesterWhoGetsOnWithTheTest_IsAskedForItAgain_AndOneWhoDoesNothingIsLetGo()
    {
        _services = new Database();
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c.Name == "sh" ? new ExecutionCommandResult(true, "stored 1", null, 1) : respond(c);
        static FakeChatClient Prepare() => Pass(
            Call("StartService", new() { ["service"] = "postgres" }),
            Call("RecordDatabase", new() { ["resetCommand"] = "dotnet run --project /tmp/reset", ["connection"] = "Host=postgres;Database=shop" }));
        ChatResponse HandOver(string storedBy) => Call("RecordDatabaseTest", new()
        {
            ["test"] = "tests/OrderOnDatabase.cs",
            ["command"] = "DB=Host=postgres dotnet test --filter OrderOnDatabase",
            ["storedBy"] = storedBy,
        });
        _database = Prepare();
        _databaseTest = Pass(HandOver("INSERT INTO orders"), Done(), Try(), Done(), HandOver("Submit"));
        var check = Pass(Try(), Drop());

        await InspectAsync(null, Pass(Area("ordering")), Pass(Suspect("empty order")), check);

        Assert.Contains("The example test, tests/OrderOnDatabase.cs", Prompt(check));
        Assert.Contains("the answer was:\nRejected: StoredBy must name", Prompt(_databaseTest));

        _database = Prepare();
        _databaseTest = Pass(Try(), Done(), Done(), HandOver("Submit"));
        check = Pass(Try(), Drop());

        await InspectAsync(null, Pass(Area("ordering")), Pass(Suspect("empty order")), check);

        Assert.DoesNotContain("tests/OrderOnDatabase.cs", Prompt(check));
    }

    [Fact]
    public async Task WhyThereIsNoDatabase_IsHandedOn()
    {
        _services = new Database();
        _database = Pass(
            Call("StartService", new() { ["service"] = "postgres" }), Call("GiveUpDatabase", new() { ["reason"] = "The view files are refused." }));
        var check = Pass(Try(), Drop());

        await InspectAsync(null, Pass(Area("ordering")), Pass(Suspect("empty order")), check);

        Assert.Contains("The view files are refused.", Prompt(check));
    }

    [Fact]
    public async Task ATestThatStoresTheRecordByItself_IsNotRun_ButNotForEver()
    {
        _storedData = Pass(Records("Order"), Rule("r1", ordinary: true));
        static ChatResponse Write() => Call("RunCommand", new() { ["command"] = "sh", ["args"] = new[] { "-c", "db-client 'INSERT INTO Order VALUES (1)'" } });

        var record = await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Write(), Write(), Write(), Drop()));

        Assert.Single(record.ToolCalls.Calls, c => c.Summary.Contains("INSERT INTO", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HowFarTheTestForTheDatabaseGot_IsHandedOn_WhenThereIsNone()
    {
        _services = new Database();
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c.Name == "sh" ? new ExecutionCommandResult(true, "ok", null, 1) : respond(c);
        _database = Pass(
            Call("StartService", new() { ["service"] = "postgres" }),
            Call("RecordDatabase", new() { ["resetCommand"] = "dotnet run --project /tmp/reset", ["connection"] = "Host=postgres;Database=shop" }));
        _databaseTest = Pass(Call("GiveUpDatabase", new() { ["reason"] = "Only the first user is missing." }));
        var check = Pass(Try(), Drop());

        await InspectAsync(null, Pass(Setup("dotnet build"), Area("ordering")), Pass(Suspect("empty order")), check);

        Assert.Contains("Only the first user is missing.", Prompt(check));
        Assert.Contains("tests/ExampleTest.cs", Prompt(check));
    }

    [Theory]
    [InlineData("Id")]
    [InlineData("ProofId")]
    public async Task AGeneratedId_TellsNobodyThatTheSecondIsTheFirstAgain(string column)
    {
        _storedData = Pass(Records("Proof"), Identity("Proof", [column]), Identity("Proof", [column]));

        await InspectAsync(null, Pass(Area("ordering")), Pass());

        Assert.Equal(2, _storedData.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Count(r => r.Result?.ToString()?.Contains("is the generated id", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task APassThatLeavesGiveUpDatabaseAndNoReason_IsAskedOnce()
    {
        _services = new Database();
        _database = Pass();

        await InspectAsync(null, Pass(Area("ordering")), Pass());

        Assert.Contains(InspectionPrompts.DatabaseWrapUp, Prompt(_database));
    }

    private static ChatResponse Screen(string name) =>
        Call("ProposeArea", new() { ["name"] = name, ["files"] = $"{name}.tsx", ["expectedBehavior"] = "it shows", ["isOnScreen"] = true });

    private FakeApp HasScreens()
    {
        var app = new FakeApp();
        _sandboxBrowser = app.Browser();
        var respond = _runtime.Respond!;
        _runtime.Respond = c => app.Respond(c) ?? (c is { Name: "git", Args: ["ls-files", ..] } ? new ExecutionCommandResult(true, "src/Orders.tsx", null, 1) : respond(c));
        return app;
    }

    private static ChatResponse Look() => Call("browser_snapshot", []);

    private static FakeChatClient Application() => Pass(
        Call("StartApp", new() { ["command"] = "npm run dev", ["address"] = FakeApp.Address }), Look(),
        Call("RecordApp", new() { ["notes"] = "Sign in as admin." }));

    private static FakeChatClient PutRecords() => Pass(
        Call("RecordRecords", new() { ["script"] = FakeApp.PutRecords, ["notes"] = "One calendar to order." }),
        Call("FinishRecords", new() { ["beginnings"] = Enumerable.Repeat("calendar 1", 20).ToArray() }));

    [Fact]
    public async Task WhatIsSuspectedOfAScreen_IsTriedInTheRunningApplication_AndTheRestWithoutIt()
    {
        var app = HasScreens();
        var survey = Pass(Area("ordering"), Screen("order list"));
        _application = Application();
        _records = PutRecords();
        var code = Pass(Suspect("empty order"));
        var screen = Pass(Look(), Suspect("title cut off"));
        var checkCode = Pass(Try(), Drop());
        var checkScreen = Pass(Look(), Report("Orders of today"));

        var record = await InspectAsync(null, survey, code, screen, checkCode, checkScreen);

        Assert.Equal(["SuspicionDropped empty order True", "SuspicionConfirmed title cut off True"], Outcomes(record));
        Assert.Contains("2 of them are for the project's screens", Prompt(survey));
        Assert.Contains("order list.tsx", Prompt(_application));
        Assert.All([screen, checkScreen], p =>
        {
            Assert.Contains("Sign in as admin.", Prompt(p));
            Assert.Contains("[calendar 1]", Prompt(p));
            Assert.Contains(p.LastOptions!.Tools!, t => t.Name == "browser_snapshot");
        });
        Assert.All([code, checkCode], p => Assert.DoesNotContain(p.LastOptions!.Tools!, t => t.Name == "browser_snapshot"));

        Assert.Contains("ordering.cs", Prompt(_records));

        // Twice to prove it, twice for the records, then once for each who uses it; it does not run while the others work.
        Assert.Equal(6, app.Log.Count(l => l.StartsWith("start", StringComparison.Ordinal)));
        Assert.False(app.IsUp);
        Assert.Equal(1, ((FakeWebRuntimeProvider)_sandboxBrowser!).Closed);
    }

    [Fact]
    public async Task WhatTheCodeSuspectsOfAScreen_IsTriedOnThatScreen()
    {
        HasScreens();
        _application = Application();
        _records = PutRecords();
        var check = Pass(Look(), Drop());

        await InspectAsync(null, Pass(Area("filters"), Screen("order list")), Pass(Suspect("the count shows 0", "src/Orders.tsx")), Pass(), check);

        Assert.Contains("Try one suspicion about the project's screens", Prompt(check));
        Assert.Contains(check.LastOptions!.Tools!, t => t.Name == "browser_snapshot");
    }

    [Fact]
    public async Task WithoutTheApplication_ATestIsWrittenForTheDatabase()
    {
        _services = new Database();
        var app = HasScreens();
        var respond = _runtime.Respond!;
        _runtime.Respond = c => app.Respond(c) ?? (c.Name == "sh" ? new ExecutionCommandResult(true, "stored 1", null, 1) : respond(c));
        _database = Pass(
            Call("StartService", new() { ["service"] = "postgres" }),
            Call("RecordDatabase", new() { ["resetCommand"] = "dotnet run --project /tmp/reset", ["connection"] = "Host=postgres;Database=shop" }));
        _application = Pass(Call("GiveUpApp", new() { ["reason"] = "It needs a licence." }));
        _databaseTest = Pass(Call("GiveUpDatabase", new() { ["reason"] = "Only the first user is missing." }));
        var check = Pass(Try(), Drop());

        await InspectAsync(null, Pass(Area("ordering"), Screen("order list")), Pass(Suspect("empty order")), Pass(), check);

        Assert.Contains("dotnet run --project /tmp/reset", Prompt(_databaseTest));
        Assert.Contains("Only the first user is missing.", Prompt(check));
    }

    [Fact]
    public async Task WithTheApplicationRunning_ItIsTheWayIn_AndNoTestIsWrittenForTheDatabase()
    {
        _services = new Database();
        var app = HasScreens();
        var respond = _runtime.Respond!;
        _runtime.Respond = c => app.Respond(c) ?? (c.Name == "sh" ? new ExecutionCommandResult(true, "ok", null, 1) : respond(c));
        _database = Pass(
            Call("StartService", new() { ["service"] = "postgres" }),
            Call("RecordDatabase", new() { ["resetCommand"] = "dotnet run --project /tmp/reset", ["connection"] = "Host=postgres;Database=shop" }));
        _application = Application();
        _records = PutRecords();
        var check = Pass(Call("RestartApp", []), Try(), Drop());

        await InspectAsync(null, Pass(Area("ordering"), Screen("order list")), Pass(Suspect("empty order")), Pass(), check);

        Assert.Contains($"runs at {FakeApp.Address}", Prompt(check));
        Assert.Contains("Sign in as admin.", Prompt(check));
        Assert.Contains(check.LastOptions!.Tools!, t => t.Name == "browser_snapshot");
        Assert.Contains("Started with: npm run dev", Prompt(check));
        Assert.False(app.IsUp);
    }

    [Fact]
    public async Task TheDatabaseIsNotBuiltAnew_UnderTheApplicationThatATesterUses()
    {
        const string reset = "dotnet run --project /tmp/reset";
        _services = new Database();
        var app = HasScreens();
        var respond = _runtime.Respond!;
        _runtime.Respond = c => app.Respond(c) ?? (c.Name == "sh" ? new ExecutionCommandResult(true, "ok", null, 1) : respond(c));
        _database = Pass(
            Call("StartService", new() { ["service"] = "postgres" }),
            Call("RecordDatabase", new() { ["resetCommand"] = reset, ["connection"] = "Host=postgres;Database=shop" }));
        _application = Application();
        _records = PutRecords();
        static ChatResponse Reset(string mark) => Call("RunCommand", new() { ["command"] = "sh", ["args"] = new[] { "-c", $"{reset} && echo {mark}" } });

        // The first area is read without the application: nobody uses the database then.
        var record = await InspectAsync(null, Pass(Area("ordering"), Screen("order list")),
            Pass(Reset("code"), Suspect("empty order")), Pass(Reset("screen")), Pass(Reset("check"), Try(), Drop()));

        Assert.Equal(["code"], record.ToolCalls.Calls.Where(c => c.Tool == "RunCommand" && c.Summary.Contains(reset, StringComparison.Ordinal)).Select(c => c.Summary.Split(' ')[^1]));
    }

    [Theory]
    [InlineData("POST http://localhost:5173/$data/Orders", 1)]
    [InlineData("/$data/Orders", 1)]
    [InlineData("GET /$data/Customers", 0)]
    public async Task ARuleForStoredData_IsTriedOnTheScreen_AndTheRequestThatThePageSentCounts(string storedBy, int findings)
    {
        HasScreens();
        _application = Application();
        _records = PutRecords();
        _storedData = Pass(Records("Order"), Rule("a number exists once", ordinary: true));
        var check = Pass(Enter("Number"), Look(), Call("browser_network_requests", []), Call("ReportFinding", new()
        {
            ["category"] = FindingCategory.FunctionalDefect,
            ["description"] = "The order is stored twice",
            ["steps"] = "Enter it twice",
            ["output"] = "Orders of today",
            ["storedBy"] = storedBy,
            ["storedRecords"] = new[] { "today" },
        }));

        var record = await InspectAsync(null, Pass(Area("ordering"), Screen("order list")), Pass(), Pass(), check);

        Assert.Equal(findings, record.Findings.Findings.Count);
        Assert.Equal(findings == 0, check.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any(r => $"{r.Result}".EndsWith("The pages sent: /$data/Orders", StringComparison.Ordinal)));
        Assert.Contains("a number exists once", Prompt(_records));
        Assert.Contains("Open the screen where its users enter this record", Prompt(check));
        Assert.Contains("Sign in as admin.", Prompt(check));
        Assert.Single(check.LastOptions!.Tools!, t => t.Name == "RestartApp");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    public async Task WhatWasStoredAgainstARule_IsTakenBackOnlyOnSecondThought(int withdrawals, int findings)
    {
        HasScreens();
        _application = Application();
        _records = PutRecords();
        _storedData = Pass(Records("Order"), Rule("a number exists once", ordinary: true));
        var check = Pass([Enter("Number"), Look(), Call("browser_network_requests", []), Call("ReportFinding", new()
        {
            ["category"] = FindingCategory.FunctionalDefect,
            ["description"] = "The order is stored twice",
            ["steps"] = "Enter it twice",
            ["output"] = "Orders of today",
            ["storedBy"] = "/$data/Orders",
            ["storedRecords"] = new[] { "today" },
        }), .. Enumerable.Range(0, withdrawals).Select(_ => Call("WithdrawFinding", new() { ["reason"] = "A customer has several orders." }))]);

        var record = await InspectAsync(null, Pass(Area("ordering"), Screen("order list")), Pass(), Pass(), check);

        Assert.Equal(findings, record.Findings.Findings.Count);
    }

    [Theory]
    [InlineData("a number exists once", 0, FindingCategory.OpenQuestion)]
    [InlineData("only one order per number", 1, FindingCategory.OpenQuestion)]
    [InlineData("only one order per number", 2, FindingCategory.FunctionalDefect)]
    [InlineData("words that stand nowhere", 2, FindingCategory.OpenQuestion)]
    public async Task WhatIsStoredAgainstARule_IsAQuestion_UntilTheRepositoryIsNamedAsSayingSo(string words, int citations, FindingCategory category)
    {
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c.Name == "git" && c.Args.Contains("HEAD:docs/orders.md")
            ? new ExecutionCommandResult(true, "There is only one order per number.", null, 0)
            : respond(c);
        _storedData = Pass(Records("Order"), Rule("a number exists once", ordinary: true));
        var check = Pass([Try(), Call("ReportFinding", new()
        {
            ["description"] = "The order is stored twice",
            ["steps"] = "Send it twice",
            ["output"] = "Expected: 400\nActual: 200",
            ["storedBy"] = "test",
            ["storedRecords"] = new[] { "Actual: 200" },
        }), .. Enumerable.Range(0, citations).Select(_ => Call("CiteRule", new() { ["file"] = "docs/orders.md", ["words"] = words }))]);

        var record = await InspectAsync(null, Pass(Area("a")), Pass(), check);

        var finding = Assert.Single(record.Findings.Findings);
        Assert.Equal(category, finding.Category);
        Assert.Equal(category == FindingCategory.FunctionalDefect, finding.Evidence.StartsWith("docs/orders.md says: \"only one order per number\"", StringComparison.Ordinal));
        Assert.EndsWith("Actual: 200", finding.Evidence);
        Assert.Contains("SuspicionConfirmed", Assert.Single(Outcomes(record)));
    }

    [Theory]
    [InlineData(0, FindingCategory.OpenQuestion)]
    [InlineData(2, FindingCategory.FunctionalDefect)]
    public async Task WhatATesterThinksShouldBeRefused_IsAQuestion_UntilTheRepositoryIsNamedAsSayingSo(int citations, FindingCategory category)
    {
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c.Name == "git" && c.Args.Contains("HEAD:docs/orders.md")
            ? new ExecutionCommandResult(true, "Nothing is shipped before it is paid for.", null, 0)
            : respond(c);
        var check = Pass([Try(), Call("ReportFinding", new()
        {
            ["category"] = FindingCategory.FunctionalDefect,
            ["description"] = "An order that is not paid for is shipped",
            ["steps"] = "Ship one",
            ["output"] = "Expected: 400\nActual: 200",
            ["shouldBeRefused"] = true,
        }), .. Enumerable.Range(0, citations).Select(_ => Call("CiteRule", new() { ["file"] = "docs/orders.md", ["words"] = "Nothing is shipped before it is paid for." }))]);

        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("s")), check);

        Assert.Equal(category, Assert.Single(record.Findings.Findings).Category);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AFindingThatNamesAnIndex_StandsOnlyIfThereIsOne(bool exists, int findings)
    {
        var respond = _runtime.Respond!;
        _runtime.Respond = c => exists && c.Name == "git" && c.Args.Contains("UX_Order_Number")
            ? new ExecutionCommandResult(true, "HEAD:db/Order.sql", null, 0)
            : respond(c);

        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("s")), Pass(Try(), Report(description: "The index UX_Order_Number is violated")));

        Assert.Equal(findings, record.Findings.Findings.Count);
    }

    private const string First = "0b304893-7425-4464-8501-af179eb17955";
    private const string Second = "03a76290-cd97-4d19-8c77-d92e0a70c902";

    [Theory]
    [InlineData(new[] { First }, new[] { First, Second }, true)]
    [InlineData(new[] { First, Second }, new[] { First, Second }, false)] // Another tester wrote both.
    [InlineData(new[] { First, Second }, new[] { First, Second, "another" }, false)] // This one stored something else.
    [InlineData(new[] { "0", "1" }, new[] { "0", "1" }, false)]
    [InlineData(new[] { First, Second }, null, false)] // Started again since; its ids still tell.
    [InlineData(new[] { "0", "1" }, null, true)]
    public async Task WhatStoodThereBefore_IsNotTheProjectsDoing(string[] stood, string[]? stands, bool isTaken)
    {
        var outputs = new RunOutputLedger(_runtime, new ExecutionSessionHandle("s"));
        var tools = new CheckTools(new FindingSink(), outputs, stored: true, twice: true, record: "Proof", stood: stood,
            stands: _ => Task.FromResult<IReadOnlyList<string>?>(stands), owner: "Staff take the steps in any order.");
        outputs.AddCommand("sh", ["-c", "curl -X POST http://localhost/proofs"], $"{First} round 1\n{Second} round 1", null);

        var answer = (await tools.All().Single(t => t.Name == "ReportFinding").InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["description"] = "Two proofs have the same round",
            ["steps"] = "Send it twice",
            ["output"] = $"{First} round 1\n{Second} round 1",
            ["storedBy"] = "POST http://localhost/proofs",
            ["storedRecords"] = new[] { First, Second },
        }), TestContext.Current.CancellationToken))!.ToString()!;

        Assert.Equal(isTaken, answer.Contains("Staff take the steps in any order.", StringComparison.Ordinal));
        Assert.Equal(!isTaken, answer.Contains("before you began", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatWasShownWithoutTheScreens_IsLookedUpThere(bool hasScreens)
    {
        var (sources, outputs) = (new SourceExcerpts(_runtime, new ExecutionSessionHandle("s")), new RunOutputLedger(_runtime, new ExecutionSessionHandle("s")));
        var tools = new CheckTools(new FindingSink(), outputs, sources, hasScreens: hasScreens);
        outputs.AddCommand("dotnet", ["test"], "Expected: 400\nActual: 200", null);

        var answer = await tools.All().Single(t => t.Name == "ReportFinding").InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["category"] = "FunctionalDefect",
            ["description"] = "A sum below zero is taken",
            ["steps"] = "Send one",
            ["output"] = "Expected: 400\nActual: 200",
            ["shouldBeRefused"] = true,
        }), TestContext.Current.CancellationToken);

        Assert.Equal(hasScreens, answer!.ToString()!.Contains("without the project's screens", StringComparison.Ordinal));
    }

    private static ChatResponse Enter(string field) => Call("browser_type", new() { ["element"] = field, ["text"] = "7" });

    private static ChatResponse Click(string what) => Call("browser_click", new() { ["element"] = what });

    private static ChatResponse Narrow() => Call("browser_resize", new() { ["width"] = 390, ["height"] = 844 });

    [Fact]
    public async Task WhoGoesThroughScreens_IsAskedToEnterSomething_AndToUseANarrowWindow_OnceEach()
    {
        HasScreens();
        _application = Application();
        _records = PutRecords();
        var idle = Pass(Look(), Enter("Name"), Enter("Password"), Click("Sign in"));
        var thorough = Pass(Enter("Amount"), Click("Save"), Narrow(), Click("Menu"));

        await InspectAsync(null, Pass(Screen("order list"), Screen("payments")), idle, thorough);

        Assert.Contains(InspectionPrompts.AreaNothingEntered, Prompt(idle));
        Assert.Contains(InspectionPrompts.AreaNotNarrow, Prompt(idle));
        Assert.DoesNotContain(InspectionPrompts.AreaNothingEntered, Prompt(thorough));
        Assert.DoesNotContain(InspectionPrompts.AreaNotNarrow, Prompt(thorough));
    }

    [Fact]
    public async Task WhatStandsAroundEveryScreen_BelongsToTheFirstAreaOfScreens_AndToNoOther()
    {
        HasScreens();
        _application = Application();
        _records = PutRecords();
        var first = Pass(Enter("Amount"), Narrow(), Click("Menu"));
        var second = Pass(Enter("Amount"), Narrow(), Click("Menu"));

        await InspectAsync(null, Pass(Screen("order list"), Screen("payments")), first, second);

        Assert.Contains("stands around all screens", Prompt(first));
        Assert.DoesNotContain("stands around all screens", Prompt(second));
    }

    [Fact]
    public async Task TheLastSuspicionsOfAScreen_WaitForTheNarrowWindow()
    {
        var outputs = new RunOutputLedger(_runtime, new ExecutionSessionHandle("s"));
        var tools = new SuspicionTools(3, [], null, onScreen: true, outputs);

        Assert.Equal("Recorded.", await SuspectAsync("a"));
        Assert.Contains("as narrow as a phone", await SuspectAsync("b"));
        outputs.AddAction("browser_resize", width: 390);
        Assert.Contains("as narrow as a phone", await SuspectAsync("b"));
        outputs.AddAction("browser_click");
        Assert.Equal("Recorded.", await SuspectAsync("b"));
        Assert.Contains("the last one", await SuspectAsync("c"));

        Task<string> SuspectAsync(string title) => tools.ProposeSuspicion(title, "/orders", "", "click", "it opens", TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("Customer statement omits payments on orders whose OrderDate is outside the requested period, understating TotalPaid", "Customer statement omits payments tied to orders outside the requested period, so paid totals are understated", true)]
    [InlineData("WorkItem allows duplicate (ParentId, PassNumber) records", "WorkItem: nothing enforces that no two are stored with the same ParentId and PassNumber", true)]
    [InlineData("Payment form accepts amount of 0 — no minimum validation on the amount field", "Payment: nothing enforces that no two are stored with the same PaymentDate and Direction and Amount", false)]
    [InlineData("Order list has no season filter", "Payment with negative amount passes validation but corrupts the settlement", false)]
    [InlineData("a", "a b", false)]
    public void TitlesAreClose_WhenMostOfTheirWordsAreTheSame(string one, string other, bool isClose)
    {
        Assert.Equal(isClose, TitleOverlap.IsClose(one, other));
        Assert.Equal(isClose, TitleOverlap.IsClose(other, one));
    }

    [Fact]
    public async Task ASuspicionCloseToAnEarlierOne_IsAskedAbout_AndTakenWhenItIsAnother()
    {
        var earlier = new Suspicion("Customer statement omits payments tied to orders outside the requested period", "src/Statement.cs 10-20", "ask for May", "all payments", null);
        var tools = new SuspicionTools(3, [earlier], null);

        var asked = await SuspectAsync("The customer statement omits payments of orders outside the period");
        Assert.Contains("Not written down yet", asked);
        Assert.Contains(earlier.Title, asked);
        Assert.Contains(earlier.Trigger, asked);
        Assert.Empty(tools.Suspicions);

        Assert.Equal("Recorded.", await SuspectAsync("The order list has no season filter"));
        Assert.Equal("Recorded.", await SuspectAsync("The customer statement omits payments of cancelled orders in the period"));
        Assert.Equal(2, tools.Suspicions.Count);

        Task<string> SuspectAsync(string title) => tools.ProposeSuspicion(title, "src/Statement.cs", "", "ask for May", "all payments", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WhoHasTheScreens_TriesThereFirst_WhatShouldBeRefused_ButNotForEver()
    {
        var (sources, outputs) = (new SourceExcerpts(_runtime, new ExecutionSessionHandle("s")), new RunOutputLedger(_runtime, new ExecutionSessionHandle("s")));
        outputs.AddCommand("dotnet", ["test"], "Expected: 400\nActual: 200", null);

        var findings = new FindingSink();
        var stubborn = new CheckTools(findings, outputs, sources, hasScreens: true, inBrowser: true);
        Assert.Contains("did nothing on the application's screens", await ReportAsync(stubborn));
        SignIn();
        Assert.Contains("did nothing on the application's screens", await ReportAsync(stubborn));
        Assert.Contains("without the project's screens", await ReportAsync(stubborn));
        Assert.Single(findings.Findings);

        var willing = new CheckTools(new FindingSink(), outputs, sources, hasScreens: true, inBrowser: true);
        SignIn();
        outputs.AddAction("browser_type");
        Assert.DoesNotContain("screens", await ReportAsync(willing));

        void SignIn()
        {
            outputs.AddAction("browser_navigate");
            outputs.AddAction("browser_type");
            outputs.AddAction("browser_type", password: true);
            outputs.AddAction("browser_click");
        }

        async Task<string> ReportAsync(CheckTools tools) => $"{await tools.All().Single(t => t.Name == "ReportFinding").InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["category"] = "FunctionalDefect",
            ["description"] = "A sum below zero is taken",
            ["steps"] = "Send one",
            ["output"] = "Expected: 400\nActual: 200",
            ["shouldBeRefused"] = true,
        }), TestContext.Current.CancellationToken)}";
    }

    [Fact]
    public async Task PartOfTheAreas_IsKeptForTheScreens()
    {
        HasScreens();
        _application = Application();
        _records = PutRecords();
        var survey = Pass(Area("a"), Area("b"), Area("c"), Done(), Screen("list"));

        await InspectAsync(null, survey, Pass(), Pass(), Pass());

        Assert.Contains("the remaining 2 are for what users see", string.Join('\n', survey.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString())));
        Assert.Contains(InspectionPrompts.SurveyWithoutScreens, Prompt(survey));
    }

    [Fact]
    public async Task WhoNamesAScreen_IsAskedOnceForThePageThatOutsidersOpen()
    {
        HasScreens();
        _application = Application();
        _records = PutRecords();
        var survey = Pass(Screen("order list"), Screen("payments"), Area("ordering"));

        await InspectAsync(null, survey, Pass(), Pass(), Pass());

        var answers = survey.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? "").ToList();
        Assert.Contains("without an account", answers[0]);
        Assert.Equal(1, answers.Count(t => t.Contains("without an account", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AnApplicationThatDoesNotStart_LeavesItsScreensToBeRead()
    {
        HasScreens().Starts = false;
        _application = Pass(Call("GiveUpApp", new() { ["reason"] = "It needs a licence." }));
        var screen = Pass(Suspect("title cut off"));
        var check = Pass(Try(), Drop());

        var record = await InspectAsync(null, Pass(Screen("order list")), screen, check);

        Assert.Single(Outcomes(record));
        Assert.DoesNotContain(check.LastOptions!.Tools!, t => t.Name == "browser_snapshot");
    }

    [Fact]
    public async Task WithoutScreensOrABrowser_NoAreaIsKeptForThem()
    {
        var survey = Pass(Area("a"), Area("b"), Area("c"));

        await InspectAsync(null, survey, Pass(), Pass(), Pass());

        Assert.DoesNotContain("IsOnScreen", Prompt(survey));
    }

    [Fact]
    public async Task WithoutServices_NobodyIsToldOfThem()
    {
        var survey = Pass(Area("ordering"));

        await InspectAsync(null, survey, Pass());

        Assert.DoesNotContain("StartService", Prompt(survey));
        Assert.DoesNotContain(survey.LastOptions!.Tools!, t => t.Name == "StartService");
    }

    [Fact]
    public async Task OnlyThePassThatTriesSomething_CanReport()
    {
        var survey = Pass(Area("ordering"));
        var area = Pass(Suspect("empty order"));
        var check = Pass(Try(), Drop());

        await InspectAsync(null, survey, area, check);

        Assert.DoesNotContain(survey.LastOptions!.Tools!, t => t.Name == "ReportFinding");
        Assert.DoesNotContain(area.LastOptions!.Tools!, t => t.Name == "ReportFinding");
        Assert.Contains(check.LastOptions!.Tools!, t => t.Name == "ReportFinding");
        Assert.DoesNotContain(check.LastOptions!.Tools!, t => t.Name == "ProposeSuspicion");
    }

    [Fact]
    public async Task ASuspicionNobodySettled_IsInTheTrace()
    {
        var record = await InspectAsync(null, Pass(Area("ordering")), Pass(Suspect("empty order")), Pass(Try(), Report("Code inspection reveals it is accepted")));

        Assert.Empty(record.Findings.Findings);
        Assert.Equal(["SuspicionUnsettled empty order False"], Outcomes(record));
    }

    [Fact]
    public async Task ATesterWhoStopsWithoutAVerdict_IsAskedForOneOnce()
    {
        var asked = Pass(Try(), Done(), Drop());
        var silent = Pass(Try());
        var settled = Pass(Try(), Drop());

        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2"), Suspect("a3")), asked, silent, settled);

        Assert.Equal(["SuspicionDropped a1 True", "SuspicionUnsettled a2 False", "SuspicionDropped a3 True"], Outcomes(record));
        Assert.Single(silent.LastMessages!, m => m.Text.Contains("without settling", StringComparison.Ordinal));
        Assert.DoesNotContain("without settling", Prompt(settled));
    }

    [Fact]
    public async Task ASuspicionThatWasOnlyReadAbout_IsNotDropped()
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")), Pass(Read(), Drop()));

        Assert.Equal(["SuspicionUnsettled a1 False"], Outcomes(record));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("first: 404 Not Found", true)]
    [InlineData("a line nobody printed", true)]
    [InlineData("Expected: 400", false)]
    public async Task DroppingASuspicion_TakesAnOutputThatShowsTheActionGoingThrough(string? wentThrough, bool questioned)
    {
        var drop = Drop(wentThrough);
        var tester = questioned ? Pass(Try(), drop, drop) : Pass(Try(), drop);

        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")), tester);

        var answers = tester.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? "").ToList();
        Assert.Equal(questioned ? 1 : 0, answers.Count(a => a.Contains("when everything about it is right", StringComparison.Ordinal)));
        Assert.Equal([questioned ? "SuspicionUnsettled a1 False" : "SuspicionDropped a1 True"], Outcomes(record));
    }

    [Theory]
    [InlineData("Order.cs", "class Order { Submit();", "SuspicionDropped a1 True")]
    [InlineData("Order.cs", "if (items.Count == 0) return 400;", "SuspicionUnsettled a1 False")]
    [InlineData("Order.cs", "Submit", "SuspicionUnsettled a1 False")]
    [InlineData(null, "    Submit();", "SuspicionUnsettled a1 False")]
    public async Task ASuspicionNobodyTried_IsDroppedOnlyOnWhatStandsInTheRepository(string? file, string answer, string outcome)
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")),
            Pass(Read(), Call("DropSuspicion", new() { ["reason"] = "It is checked.", ["answeredIn"] = file, ["answer"] = answer })));

        Assert.Equal([outcome], Outcomes(record));
    }

    [Fact]
    public async Task ASuspicionDroppedTooEarly_CanStillBecomeAFinding()
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")), Pass(Try(), Drop(null), Try(), Report()));

        Assert.Equal(["SuspicionConfirmed a1 True"], Outcomes(record));
    }

    [Fact]
    public async Task AReasonThatOnlyNamesTheOtherField_IsNoReason()
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")), Pass(Try(), Call("DropSuspicion", new() { ["reason"] = "cannotBeRun" })));

        Assert.Equal(["SuspicionUnsettled a1 False"], Outcomes(record));
    }

    [Fact]
    public async Task ASuspicionThatCannotBeRun_IsNotSettled()
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")),
            Pass(Try(), Call("DropSuspicion", new() { ["reason"] = "Needs a phone.", ["cannotBeRun"] = true })));

        Assert.Equal(["SuspicionNotRunnable a1 False"], Outcomes(record));
    }

    [Fact]
    public async Task ASuspicionNobodyTried_CannotBeCalledUnrunnable()
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")),
            Pass(Read(), Call("DropSuspicion", new() { ["reason"] = "Needs a database.", ["cannotBeRun"] = true })));

        Assert.Equal(["SuspicionUnsettled a1 False"], Outcomes(record));
    }

    [Fact]
    public async Task TheSameOutput_IsNotReportedTwice()
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2")), Pass(Try(), Report()), Pass(Report()));

        Assert.Single(record.Findings.Findings);
        Assert.Equal(["SuspicionConfirmed a1 True", "SuspicionUnsettled a2 False"], Outcomes(record));
    }

    [Fact]
    public async Task ASuspicionThatIsAlreadyAFinding_IsNotTriedAgain()
    {
        var second = Pass(Call("SameAsFinding", new() { ["number"] = 1 }));

        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2")), Pass(Try(), Report()), second);

        Assert.Contains("1. An empty order is accepted", Prompt(second));
        Assert.Equal(["SuspicionConfirmed a1 True", "SuspicionAlreadyReported a2 True"], Outcomes(record));
    }

    [Fact]
    public async Task WithNothingReported_ASuspicionCannotBeAlreadyReported()
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")),
            Pass(Call("SameAsFinding", new() { ["number"] = 1 })));

        Assert.Equal(["SuspicionUnsettled a1 False"], Outcomes(record));
    }

    [Fact]
    public async Task ASuspicionCanOnlyBeTheSameAsAFindingOfThisInspection()
    {
        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2")), Pass(Try(), Report()),
            Pass(Call("SameAsFinding", new() { ["number"] = 2 })));

        Assert.Equal(["SuspicionConfirmed a1 True", "SuspicionUnsettled a2 False"], Outcomes(record));
    }

    [Fact]
    public async Task ATesterWhoOnlyReads_IsStoppedReading_UntilSomethingRuns()
    {
        var check = Pass([.. Enumerable.Range(0, 12).Select(i => Read($"Order{i}.cs")), Try(), Read(), Drop()]);

        await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")), check);

        Assert.Equal(11, _runtime.ExecutedCommands.Count(c => c.Command is { Name: "cat", Args: [var file] } && file.StartsWith("Order", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ASuspicionAboutAFileThatIsNotThere_IsNotWrittenDown()
    {
        _runtime.Respond = _ => new ExecutionCommandResult(false, null, "exit code 128", 1);

        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")), Pass(Try(), Drop()));

        Assert.Empty(Outcomes(record));
    }

    [Theory]
    [InlineData("test", true)]
    [InlineData(null, false)]
    [InlineData("db.SaveChangesAsync()", false)]
    [InlineData("POST /never-sent", false)]
    public async Task ThatTheTestCouldWriteItIntoTheDatabase_IsNoFinding(string? storedBy, bool reported)
    {
        _storedData = Pass(Records("Order"), Rule("r1", ordinary: true));
        var report = Call("ReportFinding", new()
        {
            ["category"] = FindingCategory.FunctionalDefect,
            ["description"] = "The order is stored twice",
            ["steps"] = "Send it twice",
            ["output"] = "Expected: 400\nActual: 200",
            ["storedBy"] = storedBy,
            ["storedRecords"] = new[] { "Actual: 200" },
        });

        var record = await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Try(), report));

        Assert.Equal(reported ? 1 : 0, record.Findings.Findings.Count);
    }

    [Theory]
    [InlineData(false, true, "200")]
    [InlineData(false, false)]
    [InlineData(false, false, "order 7")]
    [InlineData(true, false, "200")]
    [InlineData(true, true, "400", "200")]
    public async Task ThatNothingPreventsIt_IsNoFinding_UntilTheStoredRecordsAreShown(bool onlyOnce, bool reported, params string[] stored)
    {
        _storedData = Pass(Records("Order"), Rule("r1", ordinary: true, onlyOnce: onlyOnce));
        var report = Call("ReportFinding", new()
        {
            ["category"] = FindingCategory.FunctionalDefect,
            ["description"] = "The order is stored",
            ["steps"] = "Send it",
            ["output"] = "Expected: 400\nActual: 200",
            ["storedBy"] = "test",
            ["storedRecords"] = stored,
        });

        var record = await InspectAsync(null, Pass(Area("a")), Pass(), Pass(Try(), report));

        Assert.Equal(reported ? 1 : 0, record.Findings.Findings.Count);
    }

    [Fact]
    public async Task OfTheRulesNothingEnforces_TwoAreTriedForOneOfEveryArea()
    {
        _storedData = Pass(Records("Order"), Rule("r1"), Rule("r2"), Rule("r3"));

        var record = await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2")),
            Pass(Try(), Drop()), Pass(Try(), Drop()), Pass(Try(), Drop()), Pass(Try(), Drop()), Pass(Try(), Drop()));

        Assert.Equal(["r1", "r2", "a1", "r3", "a2"], Outcomes(record).Select(o => o.Split(' ')[^2]));
    }

    [Fact]
    public async Task WhatEachAreaRankedFirst_IsTriedFirst()
    {
        var record = await InspectAsync(null,
            Pass(Area("a"), Area("b")), Pass(Suspect("a1"), Suspect("a2")), Pass(Suspect("b1")), Pass(Try(), Drop()), Pass(Try(), Drop()), Pass(Try(), Drop()));

        Assert.Equal(["SuspicionDropped a1 True", "SuspicionDropped b1 True", "SuspicionDropped a2 True"], Outcomes(record));
    }

    [Fact]
    public async Task WhenTimeRunsOut_WhatWasRankedLastIsNotTried_InsteadOfEveryCheckCutShort()
    {
        var clock = new FakeTimeProvider();
        // Every command takes four minutes, more than an even share of ten minutes among five.
        _clock = clock;
        var respond = _runtime.Respond!;
        _runtime.Respond = c =>
        {
            if (c.Name == "dotnet")
            {
                clock.Advance(TimeSpan.FromMinutes(4));
            }

            return respond(c);
        };

        var record = await InspectAsync(
            new() { MaxDuration = TimeSpan.FromMinutes(10), MinCheckDuration = TimeSpan.FromMinutes(5) },
            Pass(Area("ordering")), Pass(Suspect("a1"), Suspect("a2"), Suspect("a3"), Suspect("a4"), Suspect("a5")),
            Pass(Try(), Drop()), Pass(Try(), Drop()), Pass(Try(), Drop()));

        Assert.Equal(
            ["SuspicionDropped a1 True", "SuspicionDropped a2 True", "SuspicionUnsettled a3 False", "SuspicionNotTried a4 False", "SuspicionNotTried a5 False"],
            Outcomes(record));
    }

    [Theory]
    [InlineData(60, null)]
    [InlineData(30, "1 of 5 suspicions were not tried; 1 of 5 suspicions were cut off before an answer; the model took 10 s a call, where 5 s is usual")]
    public async Task ASlowModel_GetsMoreTime_AndWhatIsStillLeftOutIsSaid(int maxSlowMinutes, string? incomplete)
    {
        var clock = new FakeTimeProvider();
        _clock = clock;
        var respond = _runtime.Respond!;
        _runtime.Respond = c =>
        {
            if (c.Name == "dotnet")
            {
                clock.Advance(TimeSpan.FromMinutes(6));
            }

            return respond(c);
        };
        FakeChatClient Slow(params ChatResponse[] calls) => new(calls, Done()) { Clock = clock, Delay = TimeSpan.FromSeconds(10) };
        _storedData = Slow();

        var record = await InspectAsync(
            new() { MaxDuration = TimeSpan.FromMinutes(30), MinCheckDuration = TimeSpan.FromMinutes(7), MaxSlowDuration = TimeSpan.FromMinutes(maxSlowMinutes) },
            Slow([.. Enumerable.Range(0, 20).Select(i => Read($"File{i}.cs")), Area("ordering")]),
            Slow(Suspect("a1"), Suspect("a2"), Suspect("a3"), Suspect("a4"), Suspect("a5")),
            Slow(Try(), Drop()), Slow(Try(), Drop()), Slow(Try(), Drop()), Slow(Try(), Drop()), Slow(Try(), Drop()));

        Assert.Equal(incomplete, record.IncompleteReason);
        Assert.Equal(incomplete is null ? 5 : 3, Outcomes(record).Count(o => o.StartsWith("SuspicionDropped", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ATesterWhoStopsWithoutAVerdictJustBeforeItsTimeIsUp_StillGetsToAnswer()
    {
        var clock = new FakeTimeProvider();
        _clock = clock;
        var respond = _runtime.Respond!;
        _runtime.Respond = c =>
        {
            if (c.Name == "dotnet")
            {
                clock.Advance(TimeSpan.FromSeconds(260));
            }

            return respond(c);
        };
        // Runs its test, stops after 290 of 300 seconds, and answers the reminder fifteen seconds later.
        var check = new FakeChatClient([Try(), Done(), Drop()], Done()) { Clock = clock, Delay = TimeSpan.FromSeconds(15) };

        var record = await InspectAsync(
            new() { MaxDuration = TimeSpan.FromMinutes(10), MinCheckDuration = TimeSpan.FromMinutes(5) },
            Pass(Area("ordering")), Pass(Suspect("a1"), Suspect("a2"), Suspect("a3")), check, Pass(Try(), Drop()), Pass(Try(), Drop()));

        Assert.Equal("SuspicionDropped a1 True", Outcomes(record)[0]);
    }

    [Fact]
    public async Task ASurveyThatNamesNothing_LeavesTheWholeProjectAsTheArea()
    {
        var area = Pass(Suspect("empty order"));

        var record = await InspectAsync(null, Pass(), area, Pass(Try(), Drop()));

        Assert.Contains("The project as a whole", Prompt(area));
        Assert.Single(Outcomes(record));
    }

    [Fact]
    public async Task LimitsOnAreasAndSuspicions_AreKept()
    {
        var record = await InspectAsync(new InspectionOptions { MaxAreas = 1, MaxSuspicionsPerArea = 1 },
            Pass(Area("a"), Area("b")), Pass(Suspect("a1"), Suspect("a2")), Pass(Try(), Drop()));

        Assert.Equal(["SuspicionDropped a1 True"], Outcomes(record));
    }

    [Fact]
    public async Task APassCutByItsBudget_KeepsWhatItWroteDown_AndSaysItWasCut()
    {
        var record = await InspectAsync(new InspectionOptions { MaxAreaTokens = 100 },
            Pass(Area("a")), Pass(Call("ProposeSuspicion", new() { ["title"] = "a1", ["file"] = "Order.cs", ["lines"] = "1", ["trigger"] = "y", ["expected"] = "z" }, tokens: 500), Suspect("a2")),
            Pass(Try(), Drop()));

        Assert.Equal(["SuspicionDropped a1 True"], Outcomes(record));
        var cut = Assert.Single(record.ToolCalls.Calls, c => c.Tool == "PassEndedEarly");
        Assert.Equal("area: a — token budget reached", cut.Summary);
        Assert.Equal("ended early: area: a (token budget reached)", record.IncompleteReason);
        Assert.False(cut.Success);
    }

    [Fact]
    public async Task ATesterThatHasMadeMostOfItsCalls_IsToldToDecide()
    {
        var check = Pass([Try(), .. Enumerable.Range(0, 9).Select(i => Read($"File{i}.cs")), Drop()]);

        var record = await InspectAsync(new() { MaxCheckCalls = 10 }, Pass(Area("a")), Pass(Suspect("a1")), check);

        Assert.Equal(["SuspicionDropped a1 True"], Outcomes(record));
        Assert.Contains(check.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => r.Result?.ToString()?.Contains("of 10 answers are left. " + InspectionPrompts.CheckWrapUp, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task FailedModelCalls_FailARunThatFoundNothing()
    {
        var down = new HttpRequestException("endpoint down");

        await Assert.ThrowsAsync<HttpRequestException>(() => InspectAsync(null, new FakeChatClient([], down)));
        await Assert.ThrowsAsync<HttpRequestException>(() => InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1")), new FakeChatClient([], down)));
    }

    [Fact]
    public async Task FailedModelCalls_DoNotCostWhatWasAlreadyFound()
    {
        var record = await InspectAsync(null,
            Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2")), Pass(Try(), Report()), new FakeChatClient([], new HttpRequestException("endpoint down")));

        Assert.Single(record.Findings.Findings);
        Assert.Contains(record.ToolCalls.Calls, c => c.Tool == "PassEndedEarly" && !c.Success);
        Assert.Contains("SuspicionUnsettled a2 False", Outcomes(record));
    }

    [Fact]
    public async Task AFailedModelCall_DoesNotFailARunThatTriedAndDroppedItsSuspicions()
    {
        var down = new HttpRequestException("endpoint down");

        var record = await InspectAsync(null,
            Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2")), Pass(Try(), Drop()), new FakeChatClient([], down));

        Assert.Empty(record.Findings.Findings);
        Assert.Equal(["SuspicionDropped a1 True", "SuspicionUnsettled a2 False"], Outcomes(record));
        await Assert.ThrowsAsync<HttpRequestException>(() => InspectAsync(null,
            Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2"), Suspect("a3")), Pass(Try(), Drop()), new FakeChatClient([], down), new FakeChatClient([], down)));
    }

    [Fact]
    public async Task EachSuspicion_BeginsFromTheFilesAsTheyWerePrepared()
    {
        var respond = _runtime.Respond!;
        _runtime.Respond = c => c.Name == "sh" ? new ExecutionCommandResult(true, "", null, 1) : respond(c);

        await InspectAsync(null, Pass(Area("a")), Pass(Suspect("a1"), Suspect("a2")), Pass(Try(), Drop()), Pass(Try(), Drop()));

        var steps = _runtime.ExecutedCommands.Select(e => e.Command).Where(c => c.Name is "sh" or "dotnet").Select(c => c.Name == "dotnet" ? "try" : c.Args[1].Contains("checkout-index") ? "put back" : "remember");
        Assert.Equal(["remember", "put back", "try", "put back", "try"], steps);
    }
}
