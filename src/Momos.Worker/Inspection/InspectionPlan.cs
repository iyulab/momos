namespace Momos.Worker.Inspection;

/// <summary>How to run the project in the sandbox, as the survey left it.</summary>
/// <param name="Notes">The commands that work, and what does not.</param>
/// <param name="Example">A small test that ran, with its path in the first line; null when there is none.</param>
/// <param name="Queries">The commands that run SQL on the database.</param>
public sealed record SandboxSetup(string Notes, string? Example, PreparedDatabase? Database = null, IReadOnlyList<string>? Queries = null);

/// <summary>The project's own database in a service next to the sandbox, handed on after its commands ran.</summary>
/// <param name="ResetCommand">Makes it clean again, with the schema.</param>
/// <param name="Test">Runs the project against it; null when none could be made to run.</param>
/// <param name="WithoutTest">How far the tester got who could not make one run, in its own words.</param>
public sealed record PreparedDatabase(string ResetCommand, string Connection, DatabaseTest? Test, string? WithoutTest = null);

public sealed record DatabaseTest(string Path, string Content, string Command, string? Notes);

/// <summary>A part of the project worth testing, as the survey named it.</summary>
/// <param name="OnScreen">Whether it is about what a user sees and does on the project's screens.</param>
public sealed record InspectionArea(string Name, string Files, string ExpectedBehavior, bool OnScreen = false);

/// <summary>The project's application as it runs in the sandbox, handed on after it was started twice.</summary>
/// <param name="Address">The page that opens first.</param>
/// <param name="Notes">How to sign in and what is there to work with.</param>
/// <param name="Records">What is put into it after every start; null when nobody got that to work.</param>
public sealed record RunningApp(string Command, string Address, string Notes, AppRecords? Records = null);

/// <summary>The records that testers find in the application.</summary>
/// <param name="Script">Puts them in from the page that opens first; null when the database is kept with them in it.</param>
/// <param name="Command">Run before it, for what the application itself does not create.</param>
/// <param name="Notes">What they are, with what was read back.</param>
public sealed record AppRecords(string? Script, string? Command, string Notes);

/// <summary>Something that may be wrong and has not been tried yet.</summary>
/// <param name="Title">The suspected defect in one line.</param>
/// <param name="Location">The file, and the lines when known.</param>
/// <param name="Trigger">The input or the sequence of steps that should show it.</param>
/// <param name="Expected">What should happen, and where that expectation comes from.</param>
/// <param name="Code">The code at <paramref name="Location"/>; null when the project has no repository.</param>
/// <param name="Stored">Whether it says that the project stores something it must not; then it is the project that has to store it.</param>
/// <param name="OnScreen">Whether it is tried on the project's screens.</param>
/// <param name="Twice">Whether a second one is what must not be stored.</param>
/// <param name="Record">What is stored, as the code names it, when <paramref name="Stored"/>.</param>
public sealed record Suspicion(string Title, string Location, string Trigger, string Expected, string? Code, bool Stored = false, bool OnScreen = false, bool Twice = false, string? Record = null);

/// <summary>How the try of one suspicion ended.</summary>
public enum SuspicionOutcome
{
    /// <summary>Not tried, or neither confirmed nor refuted before the pass ended.</summary>
    Unsettled,
    /// <summary>The tester said that this sandbox has no way to try it.</summary>
    NotRunnable,
    /// <summary>The same defect as a finding this inspection already has.</summary>
    AlreadyReported,
    Confirmed,
    Dropped,
}
