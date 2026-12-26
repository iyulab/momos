using Microsoft.Extensions.AI;
using Momos.Worker.Analysis;
using Momos.Worker.Analysis.Synthesis;
using Momos.Worker.Execution;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Analysis.Synthesis;

public sealed class SynthesisToolsTests
{
    private const string Base = "abc123";

    private static readonly ProposedEvidence QueueCode = new(ProposedEvidenceKind.Code, Path: "src/App/Queue.cs", Symbol: "sealed class Queue");

    private static (SynthesisTools Tools, DraftStage Stage) Tools(DraftSection? section = null, SynthesisDraft? draft = null, int maxChapters = 12, string language = "en")
    {
        draft ??= new SynthesisDraft(SynthesisDraftTests.Skeleton());
        var runtime = new FakeExecutionRuntimeProvider
        {
            Respond = command => command.Args switch
            {
                ["cat-file", "-t", "abc123:src/App/Queue.cs"] => new(true, "blob\n", null, 1),
                ["show", "abc123:src/App/Queue.cs"] => new(true, "public sealed class Queue { public void Claim() { } }\n", null, 1),
                ["cat-file", "-t", "abc123:docs/RULES.md"] => new(true, "blob\n", null, 1),
                ["show", "abc123:docs/RULES.md"] => new(true, "# Rules\n" + string.Concat(Enumerable.Range(1, 12).Select(n => $"{n}. Rule {n}\r\n   more\n")), null, 1),
                ["ls-tree", "-r", "-z", "--name-only", "abc123", "--", "src/App/"] => new(true, "src/App/Queue.cs\0src/App/a.sql\0src/App/b.sql\0", null, 1),
                _ => new(false, "", "exit 1", 1),
            },
        };
        var stage = draft.Stage(section);
        return (new SynthesisTools(stage, new EvidenceVerifier(runtime, new ExecutionSessionHandle("s"), Base), maxChapters, language: language), stage);
    }

    [Fact]
    public async Task AGroundedFact_IsRecordedUnderItsTopicKey()
    {
        var (tools, stage) = Tools();

        var answer = await tools.ProposeClaim("the queue type", ClaimTier.Fact, "Requests queue in the Queue type.", ClaimConfidence.High, [QueueCode], CancellationToken.None);

        var key = ModelIds.SynthesizedClaim("the queue type");
        Assert.Equal($"Recorded as {key}.", answer);
        var claim = stage.FindClaim(key)!;
        Assert.Equal(ClaimOrigin.Synthesized, claim.Origin);
        Assert.Equal("src/App/Queue.cs", Assert.Single(claim.Evidence).Path);
    }

    [Fact]
    public async Task KoreanProseWithChineseWords_IsSentBackTwice_AndNotCountedAsARejection()
    {
        var (tools, stage) = Tools(language: "ko");
        Task<string> ProposeAsync(string statement) => tools.ProposeClaim("queue", ClaimTier.Fact, statement, ClaimConfidence.High, [QueueCode], CancellationToken.None);

        var first = await ProposeAsync("요청은 自己在 큐에 쌓인다.");

        Assert.StartsWith("Not recorded yet: ", first);
        Assert.Contains("(自己在)", first);
        Assert.Equal(0, stage.StagedClaimCount);
        Assert.Empty(stage.Draft.Rejections);
        Assert.StartsWith("Not recorded yet: ", await ProposeAsync("요청은 完成后 큐에 쌓인다."));
        Assert.StartsWith("Recorded as ", await ProposeAsync("요청은 因此 큐에 쌓인다."));
    }

    [Theory]
    [InlineData("ko", "상태 이름은 `完了`와 «待機»이다.")]
    [InlineData("en", "The queue holds 待機 requests.")]
    public async Task WordsQuotedFromTheRepository_OrInAnotherReportLanguage_AreLeftAlone(string language, string statement)
    {
        var (tools, _) = Tools(language: language);

        Assert.StartsWith("Recorded as ", await tools.ProposeClaim("queue", ClaimTier.Fact, statement, ClaimConfidence.High, [QueueCode], CancellationToken.None));
    }

    [Fact]
    public async Task EnglishInAKoreanManual_IsSentBack()
    {
        var (tools, stage) = Tools(language: "ko");

        Assert.Contains("written in Korean", await tools.ProposeClaim("queue", ClaimTier.Fact, "Requests queue in `Queue`.", ClaimConfidence.High, [QueueCode], CancellationToken.None));
        Assert.Contains("written in Korean", tools.ProposeChapter("System Architecture", "구성 요소를 설명한다."));
        Assert.Contains("written in Korean", tools.ProposeChapter("Core Workflows", "흐름을 설명한다."));
        Assert.Contains("written in Korean", tools.ProposeIntent("goal", "Ship safely.", IntentSource.Document, ["clm.fact"]));

        Assert.StartsWith("Recorded as ", await tools.ProposeClaim("queue", ClaimTier.Fact, "요청은 Queue에 쌓인다.", ClaimConfidence.High, [QueueCode], CancellationToken.None));
        Assert.StartsWith("Recorded as ", tools.ProposePattern("types", "Momos.Host / WebApplicationFactory", [], ["clm.fact"]));
        Assert.Empty(stage.Draft.Rejections);
    }

    [Fact]
    public void TheIntentsOfAModel_AreLimited_AcrossItsPasses()
    {
        var (tools, stage) = Tools();
        for (var i = 1; i < DraftRules.MaxIntents; i++)
        {
            Assert.DoesNotContain("no more", tools.ProposeIntent($"goal {i}", $"Goal {i}.", IntentSource.Document, ["clm.fact"]), StringComparison.Ordinal);
        }

        stage.Commit();
        var (chapter, _) = Tools(new DraftSection("sec.a", "a.md", "A", "a", null), stage.Draft);

        Assert.Contains("Propose no more", chapter.ProposeIntent("last", "The last goal.", IntentSource.Document, ["clm.fact"]));
        Assert.StartsWith("Rejected: ", chapter.ProposeIntent("extra", "One goal too many.", IntentSource.Document, ["clm.fact"]));
        Assert.Equal(1, stage.Draft.Rejections[RejectionReason.IntentLimit]);
    }

    [Fact]
    public void AnElementUnderATopicOfItsOwn_IsAskedOnce_WhetherItIsAnEarlierOne()
    {
        var earlier = new EarlierModel(new([], [], [new("int.1", "Never lose work.", IntentSource.Document, []), new("int.2", "Stay small.", IntentSource.Document, [])], [], [], [], []));
        var (_, stage) = Tools();
        var tools = new SynthesisTools(stage, new EvidenceVerifier(new FakeExecutionRuntimeProvider(), new ExecutionSessionHandle("s"), Base), 12, earlier: earlier);
        string Propose(string topic, string statement) => tools.ProposeIntent(topic, statement, IntentSource.Document, ["clm.fact"]);

        Assert.Equal("Recorded as int.2.", Propose("size", "Stay small."));
        var asked = Propose("durability", "No work is lost.");
        Assert.Contains("int.1 intent: Never lose work.", asked);
        Assert.DoesNotContain("int.2", asked);
        Assert.Equal("Recorded as int.1.", Propose("int.1", "No work is lost."));
        Assert.Equal($"Recorded as {ModelIds.Element(ModelIds.IntentPrefix, "speed")}.", Propose("speed", "Answer fast."));
        Assert.Empty(stage.Draft.Rejections);
    }

    [Fact]
    public void AnElementThatSaysWhatAnotherSays_IsRejected()
    {
        var (tools, stage) = Tools();
        Assert.StartsWith("Recorded as ", tools.ProposeIntent("goal", "Ship safely.", IntentSource.Document, ["clm.fact"]));

        Assert.Contains("already says exactly this", tools.ProposeIntent("safety", "Ship  safely.", IntentSource.Document, ["clm.fact"]));
        stage.Commit();
        Assert.Contains("already says exactly this", Tools(draft: stage.Draft).Tools.ProposeIntent("safety", "Ship safely.", IntentSource.Document, ["clm.fact"]));
        Assert.StartsWith("Recorded as ", tools.ProposeInvariant("safety", "Ship safely.", "contract", [], ["clm.fact"]));
    }

    [Fact]
    public async Task ACountNobodyCounted_IsSentBackOnce_AndThenHeldLessCertain()
    {
        var (tools, stage) = Tools();
        var rules = new ProposedEvidence(ProposedEvidenceKind.Code, Path: "docs/RULES.md", Symbol: "# Rules");
        Task<string> ProposeAsync(string topic, int n) =>
            tools.ProposeClaim(topic, ClaimTier.Fact, $"There are {n} rules.", ClaimConfidence.High, [rules], CancellationToken.None);

        Assert.Contains("Count it with CountMatches", await ProposeAsync("guessed", 10));
        Assert.Contains("lowered to Medium", await ProposeAsync("guessed", 10));

        Assert.StartsWith("Not recorded yet", await ProposeAsync("counted", 9));
        Assert.StartsWith("12 line(s) of 'docs/RULES.md' match, within lines 2-24.", await tools.CountMatches("docs/RULES.md", @"^\d+\. .*\d$", CancellationToken.None));
        Assert.Equal($"Recorded as {ModelIds.SynthesizedClaim("counted")}.", await ProposeAsync("counted", 12));
        Assert.Equal(ClaimConfidence.High, stage.FindClaim(ModelIds.SynthesizedClaim("counted"))!.Confidence);
    }

    [Theory]
    [InlineData("src/App/", @"\.sql$", "2 file(s) below 'src/App/' match.")]
    [InlineData("src/None/", "x", "Not counted: 'src/None/' is neither")]
    [InlineData("../etc", "x", "Not counted: '../etc' is neither")]
    [InlineData("docs/RULES.md", "(", "Not counted: that pattern cannot be used")]
    [InlineData("docs/RULES.md", @"(a)\1", "Not counted: that pattern cannot be used")]
    [InlineData("docs/RULES.md", "", "Not counted: path and pattern")]
    public async Task WhatCanBeCounted_AndWhatCannot(string path, string pattern, string answer)
    {
        var (tools, _) = Tools();

        Assert.StartsWith(answer, await tools.CountMatches(path, pattern, CancellationToken.None));
    }

    [Fact]
    public async Task AFabricatedCitation_IsRejectedAndCounted()
    {
        var (tools, stage) = Tools();

        var answer = await tools.ProposeClaim("made up", ClaimTier.Fact, "There is a cache.", ClaimConfidence.High,
            [new(ProposedEvidenceKind.Code, Path: "src/App/Cache.cs", Symbol: "Cache")], CancellationToken.None);

        Assert.StartsWith("Rejected: ", answer);
        Assert.Equal(0, stage.StagedClaimCount);
        Assert.Equal(1, stage.Draft.Rejections[RejectionReason.EvidenceNotFound]);
    }

    [Fact]
    public void TheClaimToolsSchema_RequiresThePathAndSymbolOfEvidence()
    {
        // A model fills in what the schema requires. While the symbol was an optional field with
        // a null default, leaving it out was a valid call that the rules then rejected.
        var (tools, _) = Tools();
        var schema = tools.ForChapter().Single(t => t.Name == "ProposeClaim").JsonSchema;

        var evidence = schema.GetProperty("properties").GetProperty("evidence").GetProperty("items");

        Assert.Equal(["kind", "path", "symbol"], evidence.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        foreach (var field in new[] { "path", "symbol" })
        {
            var property = evidence.GetProperty("properties").GetProperty(field);
            Assert.Equal("string", property.GetProperty("type").GetString());
            Assert.False(property.TryGetProperty("default", out _));
        }
    }

    [Fact]
    public async Task CodeEvidenceWithoutASymbol_IsAnsweredWithAnExample()
    {
        var (tools, _) = Tools();

        var answer = await tools.ProposeClaim("no symbol", ClaimTier.Fact, "There is a queue.", ClaimConfidence.High,
            [new(ProposedEvidenceKind.Code, Path: "src/App/Queue.cs")], CancellationToken.None);

        Assert.StartsWith("Rejected: Evidence 1 (Code) has no symbol.", answer, StringComparison.Ordinal);
        Assert.EndsWith(SynthesisTools.CodeEvidenceExample, answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameRejectionTwiceInARow_SaysToChangeOrDrop_AndARecordedProposalResetsIt()
    {
        var (tools, _) = Tools();
        Task<string> Fabricated(string topic) => tools.ProposeClaim(topic, ClaimTier.Fact, "There is a cache.", ClaimConfidence.High,
            [new(ProposedEvidenceKind.Code, Path: "src/App/Cache.cs", Symbol: "Cache")], CancellationToken.None);

        Assert.DoesNotContain("in a row", await Fabricated("one"), StringComparison.Ordinal);
        Assert.Contains("rejection 2 in a row for the same reason", await Fabricated("two"), StringComparison.Ordinal);
        Assert.Contains("rejection 3 in a row", await Fabricated("three"), StringComparison.Ordinal);

        await tools.ProposeClaim("the queue type", ClaimTier.Fact, "Requests queue in the Queue type.", ClaimConfidence.High, [QueueCode], CancellationToken.None);
        Assert.DoesNotContain("in a row", await Fabricated("four"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameRejectionFiveTimesInARow_GivesUpThePass_AndAProposalAfterwardsIsTurnedAway()
    {
        var (tools, _) = Tools();
        var stuckSignals = 0;
        tools.OnStuck = () => stuckSignals++;
        Task<string> NoSymbol(string topic) => tools.ProposeClaim(topic, ClaimTier.Fact, "There is a queue.", ClaimConfidence.High,
            [new(ProposedEvidenceKind.Code, Path: "src/App/Queue.cs")], CancellationToken.None);

        for (var i = 1; i <= 4; i++)
        {
            await NoSymbol($"try {i}");
        }

        Assert.Null(tools.StuckReason);
        Assert.Equal(0, stuckSignals);

        await NoSymbol("try 5");

        Assert.Equal(1, stuckSignals);
        Assert.StartsWith("stopped after 5 rejections in a row from ProposeClaim for ", tools.StuckReason, StringComparison.Ordinal);
        Assert.Contains("pass is closed", await NoSymbol("try 6"), StringComparison.Ordinal);
        Assert.Equal(1, stuckSignals);
    }

    [Fact]
    public async Task ARecordedProposal_StartsTheCountAgain_SoRejectionsBetweenAcceptancesNeverGiveUp()
    {
        var (tools, _) = Tools();
        Task<string> NoSymbol(string topic) => tools.ProposeClaim(topic, ClaimTier.Fact, "There is a queue.", ClaimConfidence.High,
            [new(ProposedEvidenceKind.Code, Path: "src/App/Queue.cs")], CancellationToken.None);

        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 4; i++)
            {
                await NoSymbol($"try {round}-{i}");
            }

            await tools.ProposeClaim($"good {round}", ClaimTier.Fact, "Requests queue in the Queue type.", ClaimConfidence.High, [QueueCode], CancellationToken.None);
        }

        Assert.Null(tools.StuckReason);
    }

    [Fact]
    public async Task ARejectedProposal_LogsWhichEvidenceFieldsWereFilledIn_NeverTheirValues()
    {
        var logger = new ListLogger();
        var draft = new SynthesisDraft(SynthesisDraftTests.Skeleton());
        var runtime = new FakeExecutionRuntimeProvider { Respond = _ => new(true, "", "", 0) };
        var tools = new SynthesisTools(draft.Stage(null), new EvidenceVerifier(runtime, new ExecutionSessionHandle("s"), Base), 12, logger);

        await tools.ProposeClaim("no symbol", ClaimTier.Fact, "There is a queue.", ClaimConfidence.High,
            [new(ProposedEvidenceKind.Code, Path: "src/App/SecretQueue.cs")], CancellationToken.None);

        var line = Assert.Single(logger.Messages);
        Assert.Contains("[0] Code: path=set symbol=empty lines=empty sha=empty url=empty claimKey=empty", line, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretQueue", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectionThatWouldQuoteTheRepository_LogsItsCauseInstead()
    {
        var logger = new ListLogger();
        var draft = new SynthesisDraft(SynthesisDraftTests.Skeleton());
        var runtime = new FakeExecutionRuntimeProvider { Respond = _ => new(false, "", "exit 1", 1) };
        var tools = new SynthesisTools(draft.Stage(null), new EvidenceVerifier(runtime, new ExecutionSessionHandle("s"), Base), 12, logger);

        await tools.ProposeClaim("made up", ClaimTier.Fact, "There is a cache.", ClaimConfidence.High,
            [new(ProposedEvidenceKind.Code, Path: "src/App/Cache.cs", Symbol: "SecretCache")], CancellationToken.None);

        var line = Assert.Single(logger.Messages);
        Assert.Contains("no file at the analyzed commit", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Cache", line, StringComparison.Ordinal);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task ARepeatedTopic_IsRejected()
    {
        var (tools, _) = Tools();
        await tools.ProposeClaim("queue", ClaimTier.Fact, "One.", ClaimConfidence.High, [QueueCode], CancellationToken.None);

        var answer = await tools.ProposeClaim("Queue", ClaimTier.Fact, "Two.", ClaimConfidence.High, [QueueCode], CancellationToken.None);

        Assert.StartsWith("Rejected: ", answer);
    }

    [Fact]
    public async Task AClaimThatSaysExactlyWhatAnotherClaimSays_IsRejected_EvenUnderAnotherTopic()
    {
        var (tools, _) = Tools();
        await tools.ProposeClaim("queue type", ClaimTier.Fact, "Requests queue in the Queue type.", ClaimConfidence.High, [QueueCode], CancellationToken.None);

        var answer = await tools.ProposeClaim("the request queue", ClaimTier.Fact, "  requests queue in the  QUEUE type. ", ClaimConfidence.High, [QueueCode], CancellationToken.None);

        Assert.StartsWith("Rejected: Another claim already says exactly this (", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAssessmentAboveLow_IsRejectedWithTheReason()
    {
        var (tools, _) = Tools();

        var answer = await tools.ProposeClaim("thin host", ClaimTier.Assessment, "App is a thin host.", ClaimConfidence.High,
            [new(ProposedEvidenceKind.Claim, ClaimKey: "clm.fact")], CancellationToken.None);

        Assert.Contains("Low confidence", answer);
    }

    [Fact]
    public void AChapterBeforeTheLimit_IsRecordedPlainly()
    {
        var (tools, _) = Tools(maxChapters: 2);

        Assert.Equal("Recorded as system-map.md.", tools.ProposeChapter("System map", "The parts.", "system-map"));
    }

    [Fact]
    public void TheChapterThatFillsThePlan_SaysThePlanIsFull_AndOneBeyondIsRejectedWithTheSameAdvice()
    {
        var (tools, _) = Tools(maxChapters: 1);

        var filled = tools.ProposeChapter("System map", "The parts.", "system-map");
        Assert.StartsWith("Recorded as system-map.md.", filled, StringComparison.Ordinal);
        Assert.Contains("plan is now full (1 of 1)", filled, StringComparison.Ordinal);

        var beyond = tools.ProposeChapter("Risks", "What could go wrong.", null);
        Assert.StartsWith("Rejected: ", beyond, StringComparison.Ordinal);
        Assert.Contains("plan is full", beyond, StringComparison.Ordinal);
        Assert.Contains("finish the overview", beyond, StringComparison.Ordinal);
    }

    [Fact]
    public void ASecondChapterForOneGuideChapter_IsAskedAboutOnce()
    {
        var (tools, stage) = Tools();
        tools.ProposeChapter("Overview", "What it is for.", "purpose-and-boundaries");

        var asked = tools.ProposeChapter("Identity", "What it is.", "purpose-and-boundaries");
        Assert.StartsWith("Not recorded yet: \"Overview\" already follows", asked, StringComparison.Ordinal);
        Assert.StartsWith("Recorded as ", tools.ProposeChapter("Limits", "What it refuses to do.", "purpose-and-boundaries"), StringComparison.Ordinal);
        Assert.StartsWith("Recorded as ", tools.ProposeChapter("Commands", "Each command.", null), StringComparison.Ordinal);
        Assert.StartsWith("Recorded as ", tools.ProposeChapter("Settings", "Each setting.", ""), StringComparison.Ordinal);
        Assert.Empty(stage.Draft.Rejections);
    }

    [Fact]
    public void AnOverlongChapterTitleOrPurpose_IsRejected()
    {
        var (tools, _) = Tools();

        Assert.StartsWith("Rejected: ", tools.ProposeChapter(new string('t', 81), "p", null));
        Assert.StartsWith("Rejected: ", tools.ProposeChapter("Title", new string('p', 201), null));
    }

    [Fact]
    public void ADecisionWithAnInventedReason_IsRejected_ButUnrecordedIsFine()
    {
        var (tools, _) = Tools();

        Assert.StartsWith("Rejected: ", tools.ProposeDecision("queue in db", "Queue lives in the database.", ["a broker"], "Brokers were too costly.", ["clm.fact"]));
        Assert.Equal($"Recorded as {ModelIds.Element(ModelIds.DecisionPrefix, "queue in db 2")}.",
            tools.ProposeDecision("queue in db 2", "Queue lives in the database.", ["a broker"], "unrecorded", ["clm.fact"]));
    }

    [Fact]
    public void AnIntentClaimingADeveloperSource_IsRejected()
    {
        var (tools, _) = Tools();

        Assert.StartsWith("Rejected: ", tools.ProposeIntent("goal", "Ship safely.", IntentSource.Developer, ["clm.fact"]));
    }

    [Fact]
    public void AFlowStep_MustResolve()
    {
        var (tools, _) = Tools();

        Assert.StartsWith("Rejected: ", tools.ProposeFlow("claim", "Claiming work", [new("cmp.nope", "clm.fact")], ["clm.fact"]));
        Assert.StartsWith("Rejected: ", tools.ProposeFlow("claim", "Claiming work", [], ["clm.fact"]));
        Assert.StartsWith("Recorded as flw.", tools.ProposeFlow("claim", "Claiming work", [new("cmp.app", "clm.fact")], ["clm.fact"]));
    }

    [Fact]
    public void AnInvariant_NeedsAKindAndKnownComponents()
    {
        var (tools, _) = Tools();

        Assert.StartsWith("Rejected: ", tools.ProposeInvariant("state", "Only Running completes.", " ", ["cmp.app"], ["clm.fact"]));
        Assert.StartsWith("Rejected: ", tools.ProposeInvariant("state", "Only Running completes.", "state-machine", ["cmp.nope"], ["clm.fact"]));
        Assert.StartsWith("Recorded as inv.", tools.ProposeInvariant("state", "Only Running completes.", "state-machine", ["cmp.app"], ["clm.fact"]));
    }

    [Fact]
    public void BlocksAndOwnerSummaries_BelongToAChapterPass()
    {
        var (overview, _) = Tools();
        Assert.StartsWith("Rejected: ", overview.AddBlock(OutlineBlockKind.Map, "*"));

        var draft = new SynthesisDraft(SynthesisDraftTests.Skeleton());
        var open = draft.Stage(null);
        var section = open.AddSection("System map", "The parts.", "system-map");
        open.Commit();
        var (chapter, stage) = Tools(section, draft);

        Assert.Equal("Recorded as *.", chapter.AddBlock(OutlineBlockKind.Map, "*"));
        Assert.StartsWith("Rejected: ", chapter.AddBlock(OutlineBlockKind.Flow, "flw.nope"));
        Assert.Equal("Recorded as system-map.md.", chapter.SetOwnerSummary(["clm.fact"]));
        stage.Commit();
        Assert.Single(section.Blocks);
        Assert.Equal(["clm.fact"], section.OwnerSummaryClaims);
    }

    [Fact]
    public void TheOverviewAndChapterToolSets_Differ()
    {
        var (tools, _) = Tools();

        Assert.Equal(["CountMatches", "ProposeChapter", "ProposeClaim", "ProposeIntent"], tools.ForOverview().Select(f => f.Name).Order());
        Assert.DoesNotContain("ProposeChapter", tools.ForChapter().Select(f => f.Name));
        Assert.Contains("AddBlock", tools.ForChapter().Select(f => f.Name));
    }

    [Fact]
    public async Task Tools_AcceptEnumArgumentsAsNames()
    {
        var (tools, stage) = Tools();
        var propose = tools.ForOverview().Single(f => f.Name == "ProposeClaim");

        var answer = await propose.InvokeAsync(new AIFunctionArguments
        {
            ["topic"] = "queue by name",
            ["tier"] = "Fact",
            ["statement"] = "Requests queue in the Queue type.",
            ["confidence"] = "High",
            ["evidence"] = new[] { new Dictionary<string, object?> { ["kind"] = "Code", ["path"] = "src/App/Queue.cs", ["symbol"] = "Queue" } },
        }, TestContext.Current.CancellationToken);

        Assert.Equal($"Recorded as {ModelIds.SynthesizedClaim("queue by name")}.", answer?.ToString());
        Assert.Equal(1, stage.StagedClaimCount);
    }
}
