using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Momos.Worker.Execution;

namespace Momos.Worker.Quality;

/// <summary>
/// The axes the .NET SDK answers: known vulnerabilities and deprecations of the packages, the build, the tests and
/// the security rules of the SDK's analyzers. They share one restore, which is why they are one check.
/// </summary>
/// <remarks>
/// A failed restore is no verdict: a private feed the sandbox may not read is not the repository's fault. When only
/// some of the solutions could be read, what was found in them stands, but nothing is called normal.
/// </remarks>
public sealed partial class DotNetCheck(IExecutionRuntimeProvider runtime, IOptions<StaticQualityOptions> options, TimeProvider time) : IQualityCheck
{
    public const string Vulnerable = "dependencies.vulnerable";
    public const string Deprecated = "dependencies.deprecated";
    public const string Build = "build";
    public const string Tests = "tests";
    public const string Security = "security.code";

    private const int MaxTargets = 10;
    private const int MaxDiagnosticBytes = 4_000_000;
    private const string Directory = "/tmp/momos-quality";
    private const string SdkDirectory = $"{Directory}/dotnet";

    private const string InstallSdk = $"""
        mkdir -p {Directory} && curl -fsSL --retry 2 --max-time 60 -o {Directory}/dotnet-install.sh https://dot.net/v1/dotnet-install.sh \
          && bash {Directory}/dotnet-install.sh --version "$1" --install-dir {SdkDirectory} --no-path
        """;

    // $1 is the solution or project, $2 the option that names it, $3 the seconds the tests may take, $4 where the
    // output goes. The runner is chosen by the global.json the SDK finds, and the two take different arguments.
    private const string RunTests = $$"""
        d=$PWD; while [ "$d" != / ] && [ ! -f "$d/global.json" ]; do d=$(dirname "$d"); done
        out=$4; limit=$3
        if grep -qs 'Microsoft.Testing.Platform' "$d/global.json"; then set -- "$2" "$1" --no-build; else set -- "$1" --no-build -nologo -tl:off; fi
        guard=; if command -v timeout > /dev/null; then guard="timeout -k 10 $limit"; fi
        mkdir -p {{Directory}} && $guard dotnet test "$@" > "$out" 2>&1
        case $? in 0) echo ended;; 124|137) echo out of time;; *) echo failed;; esac
        """;

    private const string UseOwnSdk = $"export DOTNET_ROOT={SdkDirectory} PATH=\"{SdkDirectory}:$PATH\" && ";

    private static readonly Dictionary<string, string> Environment = new()
    {
        ["DOTNET_CLI_UI_LANGUAGE"] = "en",
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["DOTNET_NOLOGO"] = "1",
        // A build node that stays behind holds memory the next command needs.
        ["MSBUILDDISABLENODEREUSE"] = "1",
    };

    public IReadOnlyList<string> Axes => [Vulnerable, Deprecated, Build, Tests, Security];

    public async Task ExamineAsync(ExecutionSessionHandle session, Action<string, AxisOutcome> judged, CancellationToken cancellationToken)
    {
        void None(string reason)
        {
            foreach (var axis in Axes)
            {
                judged(axis, AxisOutcome.NotExamined(reason));
            }
        }

        var root = await runtime.ExecuteAsync(session, new ExecutionCommand("git", ["rev-parse", "--show-toplevel"]), cancellationToken);
        var projects = await runtime.ExecuteAsync(session, new ExecutionCommand("git", ["ls-files", "-z", "*.csproj", "*.fsproj", "*.vbproj"]), cancellationToken);
        // A solution may hold only projects of another kind, such as a database's, which the SDK alone cannot build.
        var solutions = await runtime.ExecuteAsync(session, new ExecutionCommand("git", ["grep", "-lziE", @"\.(cs|fs|vb)proj", "--", "*.slnx", "*.sln"]), cancellationToken);
        if (!root.Success || !projects.Success)
        {
            None("the files of the commit could not be listed");
            return;
        }

        var all = Targets($"{projects.Output}{solutions.Output}".Split('\0', StringSplitOptions.RemoveEmptyEntries));
        if (all.Count == 0)
        {
            None("the repository has no .NET solution or project");
            return;
        }

        var run = new Run(session, (root.Output ?? "").Trim(), [.. all.Take(MaxTargets).Select(t => new Target(t))]);
        if (all.Count > MaxTargets)
        {
            run.Unread.Add(new(null, $"only the first {MaxTargets} of {all.Count} solutions and projects were read"));
        }

        var measured = new List<ExamMeasurementPayload> { new("dotnet-targets", $"{run.Targets.Count} of {all.Count}") };
        foreach (var target in run.Targets)
        {
            var sdk = await SdkAsync(run, target, cancellationToken);
            target.Unread = !sdk.Success
                ? "the .NET SDK the repository asks for could not be had"
                // The audit is off because it makes a restore fail when warnings are errors; the axis below asks for it.
                : !(await DotNetAsync(run, target, ["restore", target.File, "-p:NuGetAudit=false"], cancellationToken)).Success
                    ? "the packages could not be restored"
                    : null;
            if (sdk.Success)
            {
                measured.Add(new($"dotnet-sdk {target.Path}", (sdk.Output ?? "").Trim()));
            }
        }

        run.Unread.AddRange(run.Targets.Where(t => t.Unread is not null).Select(t => run.About(t, t.Unread!)));
        var restored = run.Targets.FindAll(t => t.Unread is null);
        if (restored.Count == 0)
        {
            None(Reason(run.Unread)!);
            return;
        }

        judged(Vulnerable, await PackagesAsync(run, restored, Vulnerable, ["--vulnerable", "--include-transitive"], cancellationToken));
        judged(Deprecated, await PackagesAsync(run, restored, Deprecated, ["--deprecated"], cancellationToken));

        var (outdated, _, _) = await ReportAsync(run, restored, ["--outdated"], cancellationToken);
        measured.Add(new("packages-behind-latest", Number(outdated.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count())));
        judged(Build, await BuildAsync(run, restored, measured, cancellationToken));
        judged(Tests, await TestsAsync(run, restored, cancellationToken));
        // Last: it compiles again with settings that are not the repository's, over the output the tests ran on.
        judged(Security, projects.Output!.Split('\0').Any(f => !f.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) && f.Length > 0)
            ? await SecurityAsync(run, restored, cancellationToken)
            : AxisOutcome.NotExamined("the security rules read C# and Visual Basic only"));
    }

    /// <summary>The SDK's version, after fetching the one the repository pins when the sandbox has no match.</summary>
    private async Task<ExecutionCommandResult> SdkAsync(Run run, Target target, CancellationToken cancellationToken)
    {
        var sdk = await DotNetAsync(run, target, ["--version"], cancellationToken);
        if (sdk.Success || AskedFor().Match($"{sdk.Output}\n{sdk.Error}") is not { Success: true } asked)
        {
            return sdk;
        }

        target.HasOwnSdk = (await ShellAsync(run, target, InstallSdk, [asked.Groups["version"].Value], cancellationToken)).Success;
        return target.HasOwnSdk ? await DotNetAsync(run, target, ["--version"], cancellationToken) : sdk;
    }

    /// <summary>The solutions no other solution lies above, or the projects when there is none. Where a
    /// directory has a solution in both formats, one is a copy of the other.</summary>
    internal static IReadOnlyList<string> Targets(IReadOnlyCollection<string> files)
    {
        static string DirectoryOf(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..(i + 1)] : "";

        var solutions = files.Where(f => f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)).ToList();
        var newer = solutions.Select(DirectoryOf).ToHashSet(StringComparer.Ordinal);
        solutions.AddRange(files.Where(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) && !newer.Contains(DirectoryOf(f))));

        var directories = solutions.Select(DirectoryOf).ToHashSet(StringComparer.Ordinal);
        var chosen = solutions.Count > 0
            ? solutions.Where(s => !directories.Any(d => d != DirectoryOf(s) && DirectoryOf(s).StartsWith(d, StringComparison.Ordinal)))
            : files;
        return [.. chosen.Order(StringComparer.Ordinal)];
    }

    private async Task<AxisOutcome> PackagesAsync(Run run, List<Target> targets, string axis, string[] question, CancellationToken cancellationToken)
    {
        var (entries, sources, unread) = await ReportAsync(run, targets, question, cancellationToken);
        var packages = entries.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Id: g.Key, Severity: Worst(g), Entries: g.ToList()))
            .OrderBy(p => p.Severity).ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToList();
        if (packages.Count == 0 && unread.Count == run.Unread.Count && !sources.Any(s => Uri.TryCreate(s, UriKind.Absolute, out var uri) && (uri.Host == "nuget.org" || uri.Host.EndsWith(".nuget.org", StringComparison.OrdinalIgnoreCase))))
        {
            // The tool says nothing of a source that has no such data, and its answer looks like a clean one.
            unread.Add(new(null, "nuget.org is not among the package sources, and it is where the answer comes from"));
        }

        var excerpt = packages.Count == 0 ? "no packages" : Lines(packages.Select(p =>
            $"{string.Concat(p.Entries.SelectMany(e => e.Advisories).Select(a => a.Severity).Distinct().Select(s => $"{s} "))}{p.Id} {string.Join(", ", p.Entries.Select(e => e.Version).Distinct())}"));
        return Judged(
            packages.Count == 0 ? ExamVerdict.Normal
                : axis == Vulnerable && packages[0].Severity <= FollowUpSeverity.Major ? ExamVerdict.Abnormal : ExamVerdict.Watch,
            packages.Count,
            unread,
            [new ExamEvidencePayload(Said("dotnet list", targets, ["package", .. question, "--no-restore", "--format", "json"]), excerpt)],
            [.. packages.Select(p => FollowUp(run, axis, p.Id, p.Severity, Statement(p.Entries), p.Entries.DistinctBy(e => (e.Project, e.Version)).Select(e => (e.Project, (int?)null, e.Project, (string?)(e.Transitive ? $"{e.Version} (transitive)" : e.Version))))).OfType<FollowUpPayload>()],
            []);
    }

    private async Task<(List<PackageReport.Entry> Entries, List<string> Sources, List<Gap> Unread)> ReportAsync(
        Run run, List<Target> targets, string[] question, CancellationToken cancellationToken)
    {
        var entries = new List<PackageReport.Entry>();
        var sources = new List<string>();
        var unread = new List<Gap>(run.Unread);
        foreach (var target in targets)
        {
            var answer = await DotNetAsync(run, target, ["list", target.File, "package", .. question, "--no-restore", "--format", "json"], cancellationToken);
            if (!answer.Success || PackageReport.Parse(answer.Output) is not { } report)
            {
                unread.Add(run.About(target, "the package report could not be read"));
                continue;
            }

            entries.AddRange(report.Entries);
            sources.AddRange(report.Sources);
        }

        return (entries, sources, unread);
    }

    private async Task<AxisOutcome> BuildAsync(Run run, List<Target> targets, List<ExamMeasurementPayload> measured, CancellationToken cancellationToken)
    {
        string[] options = ["--no-restore", "-nologo", "-tl:off"];
        var diagnostics = new List<BuildDiagnostic>();
        var unread = new List<Gap>(run.Unread);
        foreach (var target in targets)
        {
            var (built, said) = await CompileAsync(run, target, options, "[A-Za-z]+[0-9]+", cancellationToken);
            diagnostics.AddRange(said ?? []);
            target.Builds = built;
            if (said is null || (!built && !said.Any(d => d.IsError && d.IsAboutCode)))
            {
                unread.Add(run.About(target, "the build did not finish"));
            }
        }

        // An error of the build around the compiler is told by the reason above; it says nothing about the code.
        var counted = diagnostics.Distinct().Where(d => !d.IsError || d.IsAboutCode).ToList();
        var errors = counted.Count(d => d.IsError);
        var rules = counted.GroupBy(d => d.Rule, StringComparer.Ordinal)
            .Select(g => (Rule: g.Key, Severity: g.Min(SeverityOf), Places: g.OrderBy(d => !d.IsError).ThenBy(d => d.Path, StringComparer.Ordinal).ThenBy(d => d.Line).ToList()))
            .OrderBy(r => r.Severity).ThenByDescending(r => r.Places.Count).ThenBy(r => r.Rule, StringComparer.Ordinal).ToList();
        return Judged(
            errors > 0 ? ExamVerdict.Abnormal : counted.Count > 0 ? ExamVerdict.Watch : ExamVerdict.Normal,
            counted.Count,
            unread,
            [
                new ExamEvidencePayload(
                    Said("dotnet build", targets, options),
                    Lines([$"{Number(errors)} {(errors == 1 ? "error" : "errors")}, {Number(counted.Count - errors)} {(counted.Count - errors == 1 ? "warning" : "warnings")}", .. rules.Select(r => $"{Number(r.Places.Count)} {r.Rule}")])),
            ],
            // What a security rule warns of is a follow-up of the axis that asks for all of those rules.
            [.. rules.Where(r => r.Places[0].IsError || !SecurityRule().IsMatch(r.Rule))
                .Select(r => FollowUp(run, Build, r.Rule, r.Severity, r.Places[0].Message, r.Places.Select(d => (d.Path, d.Line, d.Project, (string?)null)))).OfType<FollowUpPayload>()],
            measured);
    }

    /// <summary>
    /// The security rules that come with the SDK and that a project has off unless it asks for them. What they find is
    /// something to watch and never abnormal: they follow a value through the code and do not know what it can hold.
    /// </summary>
    private async Task<AxisOutcome> SecurityAsync(Run run, List<Target> targets, CancellationToken cancellationToken)
    {
        // The project's own .editorconfig still decides: a rule it turns off stays off.
        string[] options =
        [
            "--no-restore", "--no-incremental", "-nologo", "-tl:off", "-p:AnalysisLevelSecurity=latest-all", "-p:EnableNETAnalyzers=true",
            "-p:RunAnalyzers=true", "-p:TreatWarningsAsErrors=false", "-p:CodeAnalysisTreatWarningsAsErrors=false",
        ];
        var found = new List<BuildDiagnostic>();
        var unread = new List<Gap>(run.Unread);
        var read = new List<Target>();
        foreach (var target in targets)
        {
            if (!target.Builds)
            {
                unread.Add(run.About(target, "the code does not build here"));
                continue;
            }

            read.Add(target);
            var (built, said) = await CompileAsync(run, target, options, "CA[0-9]+", cancellationToken);
            if (!built || said is null)
            {
                unread.Add(run.About(target, "the build did not finish"));
            }

            foreach (var project in (said ?? []).Where(d => SecurityRule().IsMatch(d.Rule)).GroupBy(d => d.Project, StringComparer.Ordinal))
            {
                // What only the tests do reaches nobody who could misuse it. Each of the two test platforms marks its projects its own way.
                var isTest = await DotNetAsync(run, target, ["msbuild", project.Key, "-getProperty:IsTestProject,IsTestingPlatformApplication"], cancellationToken);
                if (isTest.Output?.Contains(": \"true\"", StringComparison.OrdinalIgnoreCase) != true)
                {
                    found.AddRange(project);
                }
            }
        }

        var places = found.DistinctBy(d => (d.Path, d.Line, d.Rule)).ToList();
        var rules = places.GroupBy(d => d.Rule, StringComparer.Ordinal)
            .Select(g => (Rule: g.Key, Severity: GraveRule().IsMatch(g.Key) ? FollowUpSeverity.Major : FollowUpSeverity.Minor, Places: g.OrderBy(d => d.Path, StringComparer.Ordinal).ThenBy(d => d.Line).ToList()))
            .OrderBy(r => r.Severity).ThenBy(r => r.Rule, StringComparer.Ordinal).ToList();
        return Judged(
            places.Count > 0 ? ExamVerdict.Watch : ExamVerdict.Normal,
            places.Count,
            unread,
            read.Count == 0
                ? []
                : [new ExamEvidencePayload(Said("dotnet build", read, options), rules.Count == 0 ? "no security rule reports anything outside the tests" : Lines(rules.Select(r => $"{Number(r.Places.Count)} {r.Rule}")))],
            [.. rules.Select(r => FollowUp(run, Security, r.Rule, r.Severity, r.Places[0].Message, r.Places.Select(d => (d.Path, d.Line, d.Project, (string?)null)))).OfType<FollowUpPayload>()],
            []);
    }

    /// <summary>Whether the build succeeded, and what it says of the rules asked for; null when that could not be read.</summary>
    private async Task<(bool Built, IReadOnlyList<BuildDiagnostic>? Said)> CompileAsync(Run run, Target target, string[] options, string rules, CancellationToken cancellationToken)
    {
        // The output goes to a file first, so that however much a build says, only its diagnostics are carried over.
        var file = $"{Directory}/build-{Guid.NewGuid():N}.txt";
        var built = await ShellAsync(run, target, $"mkdir -p {Directory} && dotnet \"$@\" > {file} 2>&1", ["build", target.File, .. options], cancellationToken);
        var log = await runtime.ExecuteAsync(
            run.Session,
            new ExecutionCommand("sh", ["-c", $"grep -aE ': (error|warning) {rules}: ' {file} | sort -u | head -c {MaxDiagnosticBytes}"]),
            cancellationToken);
        return (built.Success, log.Success ? BuildDiagnostic.Parse(log.Output) : null);
    }

    /// <summary>A failing test is something to watch and no follow-up: what it needs, such as a database, may be
    /// missing in the sandbox, and nothing here can tell that from a defect.</summary>
    private async Task<AxisOutcome> TestsAsync(Run run, List<Target> targets, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var reports = new List<TestReport>();
        var unread = new List<Gap>(run.Unread);
        var tried = new List<Target>();
        foreach (var target in targets)
        {
            var left = options.Value.MaxTestDuration - time.GetElapsedTime(started);
            if (!target.Builds || left < TimeSpan.FromSeconds(1))
            {
                unread.Add(run.About(target, target.Builds ? "no time was left for the tests" : "the code does not build here"));
                continue;
            }

            tried.Add(target);
            var file = $"{Directory}/tests-{Guid.NewGuid():N}.txt";
            var option = target.File.EndsWith("proj", StringComparison.OrdinalIgnoreCase) ? "--project" : "--solution";
            var ended = (await ShellAsync(run, target, RunTests, [target.File, option, Number((int)left.TotalSeconds), file], cancellationToken)).Output?.Trim();
            // On Linux the runner colors its summary even in a file when it takes the machine for a CI server; the colors go first.
            var log = await runtime.ExecuteAsync(
                run.Session,
                new ExecutionCommand("sh", ["-c", $"LC_ALL=C sed \"s/$(printf '\\033')\\[[0-9;]*m//g\" {file} | grep -aE '{TestReport.Lines}' | head -c {MaxDiagnosticBytes}"]),
                cancellationToken);
            var report = TestReport.Parse(log.Output);
            reports.Add(report);
            if (ended == "out of time")
            {
                unread.Add(run.About(target, "the tests did not end in the time they have"));
            }
            else if (report.Aborted)
            {
                unread.Add(run.About(target, "a test run was aborted"));
            }
            else if (report.Total == 0 && ended != "ended")
            {
                unread.Add(run.About(target, "the tests could not be run"));
            }
        }

        var failed = reports.Sum(r => r.Failed);
        var total = reports.Sum(r => r.Total);
        if (total == 0 && unread.Count == 0)
        {
            unread.Add(new(null, "no test ran"));
        }

        return Judged(
            failed > 0 ? ExamVerdict.Watch : ExamVerdict.Normal,
            failed,
            unread,
            tried.Count == 0
                ? []
                : [new ExamEvidencePayload(
                    Said("dotnet test", tried, ["--no-build"]),
                    Lines([$"{Number(failed)} failed, {Number(reports.Sum(r => r.Passed))} passed, {Number(reports.Sum(r => r.Skipped))} skipped", .. reports.SelectMany(r => r.FailedTests).Distinct(StringComparer.Ordinal).Select(n => Cut(n, 200))]))],
            [],
            []);
    }

    /// <summary>What was found stands, with the reason why it may not be all; that nothing was found counts only
    /// when everything was read.</summary>
    private static AxisOutcome Judged(
        ExamVerdict verdict, int count, List<Gap> unread, IReadOnlyList<ExamEvidencePayload> evidence, IReadOnlyList<FollowUpPayload> followUps, IReadOnlyList<ExamMeasurementPayload> measured) =>
        new(verdict == ExamVerdict.Normal && unread.Count > 0 ? ExamVerdict.NotExamined : verdict, count, Reason(unread), evidence, followUps, measured);

    private static string? Reason(List<Gap> unread) => unread.Count == 0 ? null : Cut(string.Join("; ", unread.Distinct().GroupBy(g => g.Why, StringComparer.Ordinal).Select(g =>
        g.Any(gap => gap.Target is null) ? g.Key : $"{string.Join(", ", g.Select(gap => gap.Target))}: {g.Key}")), 1000);

    /// <summary>Something that was not read, and the solution or project it is about when there is more than one.</summary>
    private sealed record Gap(string? Target, string Why);

    private static FollowUpPayload? FollowUp(
        Run run, string axis, string rule, FollowUpSeverity severity, string statement, IEnumerable<(string Path, int? Line, string Project, string? Note)> places)
    {
        var all = places.Select(p => run.Relative(p.Path) is { } path && !path.Split('/').Contains("obj")
            ? new FollowUpLocationPayload(path, p.Line, p.Line, p.Note)
            // Generated, or outside the repository: the project it was built for is the place to look at.
            : new FollowUpLocationPayload(run.Relative(p.Project) ?? "", Note: p.Note)).ToList();
        var shown = Locations.Shown(all.Distinct());
        return shown.Count == 0 || !RuleName().IsMatch(rule)
            ? null
            : new FollowUpPayload(axis, rule, severity, FollowUpGrade.Observed, Cut(statement, 500), shown, all.Count);
    }

    private static string Statement(List<PackageReport.Entry> entries)
    {
        var said = entries.SelectMany(e => e.Advisories).Distinct().Select(a => $"{a.Severity}: {a.Url}").ToList();
        said.AddRange(entries.SelectMany(e => e.DeprecationReasons).Distinct(StringComparer.Ordinal));
        said.AddRange(entries.Select(e => e.Alternative).OfType<string>().Distinct(StringComparer.Ordinal).Select(a => $"Alternative: {a}"));
        return string.Join("; ", said);
    }

    private static FollowUpSeverity Worst(IEnumerable<PackageReport.Entry> entries) =>
        entries.SelectMany(e => e.Advisories).Select(a => a.Severity.ToUpperInvariant() switch
        {
            "CRITICAL" => FollowUpSeverity.Critical,
            "HIGH" => FollowUpSeverity.Major,
            _ => FollowUpSeverity.Minor,
        }).DefaultIfEmpty(FollowUpSeverity.Minor).Min();

    private static FollowUpSeverity SeverityOf(BuildDiagnostic d) => d.IsError ? FollowUpSeverity.Major : FollowUpSeverity.Minor;

    private Task<ExecutionCommandResult> DotNetAsync(Run run, Target target, string[] args, CancellationToken cancellationToken) =>
        ShellAsync(run, target, "exec dotnet \"$@\"", args, cancellationToken);

    // From the target's own directory: that is where the SDK looks for the version to use.
    private async Task<ExecutionCommandResult> ShellAsync(Run run, Target target, string script, string[] args, CancellationToken cancellationToken)
    {
        var result = await runtime.ExecuteAsync(
            run.Session,
            new ExecutionCommand("sh", ["-c", $"cd \"$1\" && shift && {(target.HasOwnSdk ? UseOwnSdk : "")}{script}", "sh", $"{run.Root}/{target.Directory}", .. args], Environment: Environment),
            cancellationToken);
        // A command cut off by the time limit must not read as one that failed.
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static string Said(string command, List<Target> targets, string[] options) =>
        Lines(targets.Select(t => $"{command} {t.Path} {string.Join(' ', options)}"));

    /// <summary>As many whole lines as the Host takes in one text.</summary>
    private static string Lines(IEnumerable<string> lines)
    {
        var text = string.Join('\n', lines.Take(50));
        return text.Length <= 1800 ? text : text[..Math.Max(text.LastIndexOf('\n', 1800), 0)] is { Length: > 0 } whole ? whole : text[..1800];
    }

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length];

    private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^Requested SDK version: (?<version>[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?)\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex AskedFor();

    // CA5392 and CA5393 ask for an attribute on every native call and say nothing of a weakness.
    [GeneratedRegex("^(?!CA539[23]$)(?:CA2100|CA23[0-9]{2}|CA3[0-9]{3}|CA5[0-9]{3})$", RegexOptions.CultureInvariant)]
    private static partial Regex SecurityRule();

    // Input of a request that reaches a query, a command, a path or a page; objects made from untrusted data; broken
    // cryptography and a certificate check that is switched off.
    [GeneratedRegex("^(?:CA23[0-9]{2}|CA30[0-9]{2}|CA535[0-9])$", RegexOptions.CultureInvariant)]
    private static partial Regex GraveRule();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex RuleName();

    private sealed record Run(ExecutionSessionHandle Session, string Root, List<Target> Targets)
    {
        /// <summary>Why the answer does not cover the whole repository.</summary>
        public List<Gap> Unread { get; } = [];

        public Gap About(Target target, string reason) => new(Targets.Count == 1 ? null : target.Path, reason);

        public string? Relative(string path) => path.StartsWith($"{Root}/", StringComparison.Ordinal) ? path[(Root.Length + 1)..] : null;
    }

    private sealed class Target(string path)
    {
        public string Path => path;
        public string File => path[(path.LastIndexOf('/') + 1)..];
        public string Directory => path[..(path.LastIndexOf('/') + 1)];
        public string? Unread { get; set; }
        public bool Builds { get; set; }

        /// <summary>Whether it runs on an SDK fetched for it instead of the sandbox's.</summary>
        public bool HasOwnSdk { get; set; }
    }
}
