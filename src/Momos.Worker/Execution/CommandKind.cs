using System.Text.RegularExpressions;

namespace Momos.Worker.Execution;

/// <summary>What a command does, as far as its program names tell. Ordered: a script is the last kind any of its parts is.</summary>
public enum CommandKind
{
    /// <summary>Shows what files or the history say.</summary>
    Reads,

    /// <summary>Changes files.</summary>
    Writes,

    /// <summary>Builds or installs, without running what was built.</summary>
    Prepares,

    /// <summary>Anything else: it may run the project.</summary>
    Runs,
}

/// <summary>Tells a command that runs something from one that only looks. It reads a shell line by its
/// separators and knows common programs by name, so it can be fooled; it keeps an agent that means well
/// from taking reading for trying.</summary>
public static partial class CommandKinds
{
    private static readonly HashSet<string> Readers = new(StringComparer.Ordinal)
    {
        "awk", "basename", "cat", "cd", "cut", "diff", "dirname", "done", "du", "echo", "egrep", "env", "fgrep", "fi", "file", "find", "for", "git",
        "grep", "head", "if", "less", "ls", "more", "nl", "printf", "pwd", "rg", "sed", "sort", "stat", "tail", "test", "tr", "tree", "true",
        "uniq", "wc", "which", "while", "xargs", "[",
    };

    private static readonly HashSet<string> Writers = new(StringComparer.Ordinal) { "chmod", "cp", "ln", "mkdir", "mv", "rm", "tee", "touch" };

    private static readonly HashSet<string> Builders = new(StringComparer.Ordinal) { "dotnet", "npm", "pnpm", "yarn", "pip", "cargo", "go", "mvn", "gradle", "make" };

    private static readonly HashSet<string> BuildVerbs = new(StringComparer.Ordinal)
    {
        "--info", "--list-sdks", "--version", "add", "build", "ci", "clean", "compile", "install", "list", "new", "reference", "restore", "sln",
    };

    public static CommandKind Of(string command, IReadOnlyList<string> args)
    {
        if (ProgramName(command) is not ("sh" or "bash"))
        {
            return OfProgram(command, args.Count > 0 ? args[0] : null);
        }

        if (args.Count < 2 || !args[0].StartsWith('-') || !args[0].EndsWith('c'))
        {
            return CommandKind.Runs;
        }

        var script = Quoted().Replace(HereDocument().Replace(args[1], "<\n"), "Q");
        var kind = WritesToFile().IsMatch(NoFile().Replace(script, string.Empty)) ? CommandKind.Writes : CommandKind.Reads;
        foreach (var part in Separators().Split(script))
        {
            var words = Prefixes().Replace(part.Trim(), string.Empty).Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 0)
            {
                var one = OfProgram(words[0], words.Length > 1 ? words[1] : null);
                kind = one > kind ? one : kind;
            }
        }

        return kind;
    }

    private static CommandKind OfProgram(string command, string? verb)
    {
        var program = ProgramName(command);
        return Readers.Contains(program) ? CommandKind.Reads
            : Writers.Contains(program) ? CommandKind.Writes
            : Builders.Contains(program) && verb is not null && BuildVerbs.Contains(verb) ? CommandKind.Prepares
            : CommandKind.Runs;
    }

    private static string ProgramName(string path) => path[(path.LastIndexOf('/') + 1)..];

    [GeneratedRegex(@"<<-?\s*(['""]?)(\w+)\1[^\n]*\n(?:[\s\S]*?\n)??[ \t]*\2(?=\s|$)")]
    private static partial Regex HereDocument();

    [GeneratedRegex(@"'[^']*'|""(?:\\.|[^""\\])*""")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\|\||&&|[;|\n]")]
    private static partial Regex Separators();

    // What may stand before the program: shell keywords, variable assignments and wrappers.
    [GeneratedRegex(@"^(?:(?:do|then|else|time|nohup|exec|timeout\s+\S+|[A-Za-z_][A-Za-z0-9_]*=\S*)\s+|[({]\s*)+")]
    private static partial Regex Prefixes();

    [GeneratedRegex(@"\d?>+\s*/dev/null|\d?>&\d|&>\s*/dev/null")]
    private static partial Regex NoFile();

    [GeneratedRegex(@">")]
    private static partial Regex WritesToFile();
}
