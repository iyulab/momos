using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>
/// Puts a program into the sandbox that builds a database out of a project's SQL files. Splitting them into
/// batches and finding an order in which they apply is the same work for every project, and a tester left to write
/// it spends most of its pass there. The driver is the one the project itself uses, at its version, so nothing is
/// brought in that the project does not have.
/// </summary>
public static partial class SchemaLoader
{
    private const string Folder = "/tmp/momos";

    private static readonly (string Package, string Engine)[] Drivers =
    [
        ("Microsoft.Data.SqlClient", "sqlserver"),
        ("Microsoft.EntityFrameworkCore.SqlServer", "sqlserver"),
        ("Npgsql", "postgres"),
        ("Npgsql.EntityFrameworkCore.PostgreSQL", "postgres"),
    ];

    /// <summary>The commands that are ready to use, one for each database engine the project has a driver for.
    /// Empty when it has none, or when the program does not build in this sandbox, which is logged with what the build said.</summary>
    public static async Task<IReadOnlyList<string>> PlaceAsync(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, ILogger logger, CancellationToken cancellationToken)
    {
        var references = await runtime.ExecuteAsync(session, new ExecutionCommand("git",
            ["grep", "-h", "-I", "-E", "<Package(Reference|Version) ", "HEAD", "--", "*.csproj", "*.fsproj", "*.vbproj", "*.props", "*.targets"]), cancellationToken);
        if (!references.Success)
        {
            return [];
        }

        var ready = new List<string>();
        foreach (var (engine, package, version) in DriversIn(references.Output ?? ""))
        {
            // Encoded, so that nothing in the program means anything to the shell.
            var path = $"{Folder}/apply-{engine}";
            var line = $"mkdir -p {Folder} && cd {Folder} && printf %s '{Encoded(Program(engine, package, version))}' | base64 -d > {path}.cs"
                + $" && printf %s '{Encoded(Script(engine))}' | base64 -d > {path} && chmod +x {path}"
                + $" && printf %s '{Encoded(Script(engine, "--query "))}' | base64 -d > {QueryBeside(path)} && chmod +x {QueryBeside(path)} && dotnet build {path}.cs --nologo -v q";
            var built = await runtime.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", line]), cancellationToken);
            if (built.Success)
            {
                ready.Add(path);
            }
            else
            {
                logger.LogWarning("The program that applies SQL files to {Engine} with {Package} {Version} does not build here, so testers go without it:\n{Output}\n{Error}",
                    engine, package, version, built.Output, built.Error);
            }
        }

        return ready;
    }

    /// <summary>The command that runs one piece of SQL, next to the one at <paramref name="loader"/>. The database's own client is not in the sandbox, and testers wrote one each time.</summary>
    internal static string QueryBeside(string loader) => loader.Replace("/apply-", "/query-", StringComparison.Ordinal);

    /// <summary>Whether <paramref name="output"/> is that of a run that got everything in it was given.</summary>
    internal static bool AppliedAll(string output) => Applied().Matches(output) is { Count: > 0 } runs && runs[^1] is var last && last.Groups["done"].Value == last.Groups["all"].Value;

    /// <summary>The call of the program that applies SQL files in <paramref name="line"/>, without what stands around it.</summary>
    internal static (string Command, string Connection)? CallIn(string line) =>
        Call().Match(line) is { Success: true } call ? (call.Value, call.Groups["connection"].Value) : null;

    /// <summary>The first driver of each engine that is referenced with a plain version.</summary>
    internal static IEnumerable<(string Engine, string Package, string Version)> DriversIn(string references)
    {
        var versions = PackageItem().Matches(references)
            .GroupBy(m => m.Groups["id"].Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Groups["version"].Value, StringComparer.OrdinalIgnoreCase);
        return Drivers.Where(d => versions.ContainsKey(d.Package)).DistinctBy(d => d.Engine).Select(d => (d.Engine, d.Package, versions[d.Package]));
    }

    private static string Encoded(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")));

    // It runs from its own folder: a global.json of the project may ask for an SDK that knows no single-file programs.
    private static string Script(string engine, string mode = "") => string.Create(CultureInfo.InvariantCulture, $"""
        #!/bin/sh
        root=$(pwd)
        cd {Folder} && exec dotnet run apply-{engine}.cs -- "$root" {mode}"$@"

        """);

    internal static string Program(string engine, string package, string version) => Source
        .Replace("__PACKAGE__", $"{package}@{version}", StringComparison.Ordinal)
        .Replace("__NAMESPACE__", engine == "sqlserver" ? "Microsoft.Data.SqlClient" : "Npgsql", StringComparison.Ordinal)
        .Replace("__CONNECTION__", engine == "sqlserver" ? "SqlConnection" : "NpgsqlConnection", StringComparison.Ordinal)
        .Replace("__SQLSERVER__", engine == "sqlserver" ? "true" : "false", StringComparison.Ordinal);

    private const string Source = """
        #:package __PACKAGE__
        #:property PublishAot=false
        #:property NuGetAudit=false
        using System.Data.Common;
        using System.Text.RegularExpressions;
        using __NAMESPACE__;

        const bool sqlServer = __SQLSERVER__;
        const string separator = @"^[ \t]*GO(?:[ \t]+\d+)?[ \t]*;?[ \t]*(?:--.*)?\r?$";
        if (args is [_, "--query", var target, var asked])
        {
            try
            {
                using var on = new __CONNECTION__(target);
                on.Open();
                var given = Path.Combine(args[0], asked);
                var text = File.Exists(given) ? File.ReadAllText(given) : asked;
                foreach (var part in sqlServer ? Regex.Split(text, separator, RegexOptions.Multiline | RegexOptions.IgnoreCase).Where(p => !string.IsNullOrWhiteSpace(p)) : [text])
                {
                    using var query = on.CreateCommand();

                    // Without the N before it SQL Server stores '김' as '?', and the screens then seem to be what spoils it.
                    query.CommandText = !sqlServer ? part : Regex.Replace(part, @"--[^\n]*|/\*.*?\*/|\[[^\]]*\]|""[^""]*""|\w*'(?:[^']|'')*'",
                        m => m.Value[0] == '\'' && m.Value.Any(c => c > 127) ? "N" + m.Value : m.Value, RegexOptions.Singleline);
                    using var rows = query.ExecuteReader();
                    do
                    {
                        if (rows.FieldCount > 0)
                        {
                            Console.WriteLine(string.Join('\t', Enumerable.Range(0, rows.FieldCount).Select(rows.GetName)));
                        }

                        for (var row = 0; rows.Read(); row++)
                        {
                            if (row == 200)
                            {
                                Console.WriteLine("... more rows");
                                break;
                            }

                            Console.WriteLine(string.Join('\t', Enumerable.Range(0, rows.FieldCount).Select(i => rows.IsDBNull(i) ? "NULL" : rows.GetValue(i))));
                        }
                    }
                    while (rows.NextResult());
                    if (rows.RecordsAffected >= 0)
                    {
                        Console.WriteLine($"{rows.RecordsAffected} row(s) written");
                    }
                }

                return 0;
            }
            catch (DbException e)
            {
                Console.Error.WriteLine(e.Message);
                return 1;
            }
        }

        if (args is [_, "--rows" or "--keep" or "--bring-back", var whole])
        {
            try
            {
                var at = new DbConnectionStringBuilder { ConnectionString = whole };
                var name = new[] { "Database", "Initial Catalog" }.Where(at.ContainsKey).Select(k => (string)at[k]).FirstOrDefault() ?? "";
                var original = sqlServer ? $"[{name.Replace("]", "]]")}]" : $"\"{name.Replace("\"", "\"\"")}\"";
                if (args[1] != "--bring-back")
                {
                    using var inside = new __CONNECTION__(whole);
                    inside.Open();
                    using var tables = inside.CreateCommand();
                    tables.CommandText = sqlServer
                        ? "SELECT t.name, SUM(p.rows) FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1) GROUP BY t.name ORDER BY t.name"
                        : "SELECT table_name, (xpath('/row/n/text()', query_to_xml(format('SELECT count(*) AS n FROM %I.%I', table_schema, table_name), false, true, '')))[1]::text "
                            + "FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog', 'information_schema') ORDER BY 1";
                    using var counted = tables.ExecuteReader();
                    while (counted.Read())
                    {
                        Console.WriteLine($"{counted.GetValue(0)}\t{counted.GetValue(1)}");
                    }
                }

                if (args[1] == "--rows")
                {
                    return 0;
                }

                __CONNECTION__.ClearAllPools();
                at.Remove("Initial Catalog");
                at["Database"] = sqlServer ? "master" : "postgres";
                using var outside = new __CONNECTION__(at.ConnectionString);
                outside.Open();
                var literal = name.Replace("'", "''");
                string[] steps = (args[1], sqlServer) switch
                {
                    ("--keep", true) => [$"BACKUP DATABASE {original} TO DISK = N'momos-kept.bak' WITH INIT, COPY_ONLY"],
                    ("--keep", false) => ["DROP DATABASE IF EXISTS momos_kept WITH (FORCE)",
                        $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{literal}' AND pid <> pg_backend_pid()",
                        $"CREATE DATABASE momos_kept TEMPLATE {original}"],
                    (_, true) => [$"IF DB_ID(N'{literal}') IS NOT NULL ALTER DATABASE {original} SET SINGLE_USER WITH ROLLBACK IMMEDIATE",
                        $"RESTORE DATABASE {original} FROM DISK = N'momos-kept.bak' WITH REPLACE"],
                    _ => [$"DROP DATABASE IF EXISTS {original} WITH (FORCE)", $"CREATE DATABASE {original} TEMPLATE momos_kept"],
                };
                foreach (var step in steps)
                {
                    Run(outside, null, step);
                }

                return 0;
            }
            catch (DbException e)
            {
                Console.Error.WriteLine(e.Message);
                return 1;
            }
        }

        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: <connection with Database=...> <file or folder> ...");
            return 2;
        }

        var settings = new DbConnectionStringBuilder { ConnectionString = args[1] };
        var database = new[] { "Database", "Initial Catalog" }.Where(settings.ContainsKey).Select(k => (string)settings[k]).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(database) || database.ToLowerInvariant() is "master" or "postgres")
        {
            Console.Error.WriteLine("The connection must name the database to create, as Database=...");
            return 2;
        }

        var files = new List<string>();
        foreach (var given in args[2..])
        {
            var path = Path.Combine(args[0], given);
            if (Directory.Exists(path))
            {
                files.AddRange(Directory.EnumerateFiles(path, "*.sql", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
            }
            else if (File.Exists(path))
            {
                files.Add(path);
            }
            else
            {
                Console.Error.WriteLine($"There is no '{given}'.");
                return 2;
            }
        }

        var batches = new List<(string File, string Sql)>();
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            if (sqlServer)
            {
                // What only the command-line client understands.
                text = Regex.Replace(text, @"^[ \t]*:.*$", "", RegexOptions.Multiline).Replace("$(DatabaseName)", database);
            }

            batches.AddRange((sqlServer ? Regex.Split(text, separator, RegexOptions.Multiline | RegexOptions.IgnoreCase) : [text])
                .Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => (Path.GetRelativePath(args[0], file), b)));
        }

        if (batches.Count == 0)
        {
            Console.Error.WriteLine("There is no SQL in these files.");
            return 2;
        }

        settings["Database"] = sqlServer ? "master" : "postgres";
        using (var server = Open())
        {
            var quoted = sqlServer ? $"[{database.Replace("]", "]]")}]" : $"\"{database.Replace("\"", "\"\"")}\"";
            Run(server, null, sqlServer
                ? $"IF DB_ID(N'{database.Replace("'", "''")}') IS NOT NULL BEGIN ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quoted}; END"
                : $"DROP DATABASE IF EXISTS {quoted} WITH (FORCE)");
            Run(server, null, $"CREATE DATABASE {quoted}");
        }

        settings["Database"] = database;
        using var connection = Open();
        var refused = new List<(string File, string Sql, string Error)>();
        for (var left = batches; left.Count > 0; left = [.. refused.Select(r => (r.File, r.Sql))])
        {
            refused.Clear();
            foreach (var (file, sql) in left)
            {
                if (Apply(sql) is { } error)
                {
                    refused.Add((file, sql, error));
                }
            }

            if (refused.Count == left.Count)
            {
                break;
            }
        }

        using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT table_type, COUNT(*) FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog', 'information_schema') GROUP BY table_type";
            if (sqlServer)
            {
                count.CommandText = count.CommandText.Replace("information_schema.tables", "INFORMATION_SCHEMA.TABLES").Replace("table_type", "TABLE_TYPE").Replace("table_schema", "TABLE_SCHEMA");
            }

            using var kinds = count.ExecuteReader();
            while (kinds.Read())
            {
                Console.WriteLine($"{kinds.GetValue(0)}: {kinds.GetValue(1)}");
            }
        }

        Console.WriteLine($"{batches.Count - refused.Count} of {batches.Count} batches from {files.Count} files were applied to {database}.");
        foreach (var (file, _, error) in refused.Take(20))
        {
            Console.Error.WriteLine($"Refused: {file}: {error.ReplaceLineEndings(" ")}");
        }

        return refused.Count == 0 ? 0 : 1;

        DbConnection Open()
        {
            var opened = new __CONNECTION__(settings.ConnectionString);
            opened.Open();
            return opened;
        }

        // In a transaction, so that a batch refused half-way leaves nothing behind that its next try would trip over.
        string? Apply(string sql)
        {
            for (var alone = false; ; alone = true)
            {
                using var transaction = alone ? null : connection.BeginTransaction();
                try
                {
                    Run(connection, transaction, sql);
                    transaction?.Commit();
                    return null;
                }
                catch (DbException e)
                {
                    try
                    {
                        transaction?.Rollback();
                    }
                    catch (Exception)
                    {
                        // The server already did.
                    }

                    if (alone || !e.Message.Contains("transaction", StringComparison.OrdinalIgnoreCase))
                    {
                        return e.Message;
                    }
                }
            }
        }

        static void Run(DbConnection on, DbTransaction? transaction, string sql)
        {
            using var command = on.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.CommandTimeout = 120;
            command.ExecuteNonQuery();
        }

        """;

    [GeneratedRegex(@"(?<done>\d+) of (?<all>\d+) batches from \d+ files were applied", RegexOptions.CultureInvariant)]
    private static partial Regex Applied();

    // Up to where the shell would do something else with it: a pipe, a redirection, the next command.
    [GeneratedRegex(@"/tmp/momos/apply-\w+\s+(?<quote>['""])(?<connection>[^'""]+)\k<quote>(?:\s+(?!\d?>)[^\s;&|<>()]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex Call();

    [GeneratedRegex(@"Include\s*=\s*""(?<id>[^""]+)""[^>]*?\bVersion\s*=\s*""(?<version>\d[\w.+-]*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PackageItem();
}
