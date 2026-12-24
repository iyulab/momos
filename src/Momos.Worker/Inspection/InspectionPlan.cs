namespace Momos.Worker.Inspection;

/// <summary>How to run the project in the sandbox, as the survey left it.</summary>
/// <param name="Notes">The commands that work, and what does not.</param>
/// <param name="Example">A small test that ran, with its path in the first line; null when there is none.</param>
public sealed record SandboxSetup(string Notes, string? Example, PreparedDatabase? Database = null);

/// <summary>The project's own database in a service next to the sandbox, handed on after both commands ran.</summary>
/// <param name="ResetCommand">Makes it clean again, with the schema.</param>
/// <param name="ExampleTest">The path of a test that runs the project against it.</param>
/// <param name="Example">What is in that test.</param>
/// <param name="ExampleCommand">Runs that test alone.</param>
public sealed record PreparedDatabase(string ResetCommand, string ExampleTest, string Example, string ExampleCommand, string? Notes);

/// <summary>A part of the project worth testing, as the survey named it.</summary>
public sealed record InspectionArea(string Name, string Files, string ExpectedBehavior);

/// <summary>Something that may be wrong and has not been tried yet.</summary>
/// <param name="Title">The suspected defect in one line.</param>
/// <param name="Location">The file, and the lines when known.</param>
/// <param name="Trigger">The input or the sequence of steps that should show it.</param>
/// <param name="Expected">What should happen, and where that expectation comes from.</param>
/// <param name="Code">The code at <paramref name="Location"/>; null when the project has no repository.</param>
public sealed record Suspicion(string Title, string Location, string Trigger, string Expected, string? Code);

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
