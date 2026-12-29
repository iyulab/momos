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

        if (args is [_, "--needs", var described, ..])
        {
            try
            {
                using var on = new __CONNECTION__(described);
                on.Open();
                List<string[]> Ask(string sql)
                {
                    using var ask = on.CreateCommand();
                    ask.CommandText = sql;
                    using var answer = ask.ExecuteReader();
                    var all = new List<string[]>();
                    while (answer.Read())
                    {
                        all.Add([.. Enumerable.Range(0, answer.FieldCount).Select(i => answer.IsDBNull(i) ? "" : Convert.ToString(answer.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!)]);
                    }

                    return all;
                }

                // Table, its bare name, column, type, whether a row cannot be stored without a value for it.
                var columns = Ask(sqlServer
                    ? "SELECT QUOTENAME(s.name) + '.' + QUOTENAME(t.name), t.name, c.name, TYPE_NAME(c.user_type_id) + CASE WHEN TYPE_NAME(c.system_type_id) IN ('nvarchar', 'nchar') AND c.max_length > 0 "
                        + "THEN CONCAT('(', c.max_length / 2, ')') WHEN TYPE_NAME(c.system_type_id) IN ('varchar', 'char') AND c.max_length > 0 THEN CONCAT('(', c.max_length, ')') ELSE '' END, "
                        + "CASE WHEN c.is_nullable = 0 AND c.is_identity = 0 AND c.is_computed = 0 AND c.default_object_id = 0 AND c.generated_always_type = 0 AND TYPE_NAME(c.system_type_id) <> 'timestamp' THEN 1 ELSE 0 END "
                        + "FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.columns c ON c.object_id = t.object_id ORDER BY t.name, c.column_id"
                    : "SELECT format('%I.%I', n.nspname, t.relname), t.relname, c.attname, format_type(c.atttypid, c.atttypmod), CASE WHEN c.attnotnull AND NOT c.atthasdef AND c.attidentity = '' THEN 1 ELSE 0 END "
                        + "FROM pg_class t JOIN pg_namespace n ON n.oid = t.relnamespace JOIN pg_attribute c ON c.attrelid = t.oid AND c.attnum > 0 AND NOT c.attisdropped "
                        + "WHERE t.relkind IN ('r', 'p') AND n.nspname NOT IN ('pg_catalog', 'information_schema') ORDER BY t.relname, c.attnum");
                // Constraint, table, column, the table it refers to, the column there.
                var references = Ask(sqlServer
                    ? "SELECT CONCAT(f.constraint_object_id, ''), QUOTENAME(OBJECT_SCHEMA_NAME(f.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(f.parent_object_id)), COL_NAME(f.parent_object_id, f.parent_column_id), "
                        + "QUOTENAME(OBJECT_SCHEMA_NAME(f.referenced_object_id)) + '.' + QUOTENAME(OBJECT_NAME(f.referenced_object_id)), COL_NAME(f.referenced_object_id, f.referenced_column_id) "
                        + "FROM sys.foreign_key_columns f ORDER BY f.constraint_object_id, f.constraint_column_id"
                    : "SELECT f.oid::text, format('%I.%I', n.nspname, t.relname), a.attname, format('%I.%I', m.nspname, r.relname), b.attname "
                        + "FROM pg_constraint f JOIN pg_class t ON t.oid = f.conrelid JOIN pg_namespace n ON n.oid = t.relnamespace JOIN pg_class r ON r.oid = f.confrelid JOIN pg_namespace m ON m.oid = r.relnamespace "
                        + "CROSS JOIN LATERAL unnest(f.conkey, f.confkey) WITH ORDINALITY AS k(own, other, n) JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.own "
                        + "JOIN pg_attribute b ON b.attrelid = r.oid AND b.attnum = k.other WHERE f.contype = 'f' ORDER BY f.oid, k.n");
                // Table, what the database holds every row to.
                var rules = Ask(sqlServer
                    ? "SELECT QUOTENAME(OBJECT_SCHEMA_NAME(i.object_id)) + '.' + QUOTENAME(OBJECT_NAME(i.object_id)), 'no two rows with the same ' + STRING_AGG(COL_NAME(k.object_id, k.column_id), ', ') WITHIN GROUP (ORDER BY k.key_ordinal) + ISNULL(' where ' + i.filter_definition, '') "
                        + "FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id AND k.is_included_column = 0 "
                        + "WHERE i.is_unique = 1 AND i.is_primary_key = 0 GROUP BY i.object_id, i.index_id, i.filter_definition "
                        + "UNION ALL SELECT QUOTENAME(OBJECT_SCHEMA_NAME(c.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(c.parent_object_id)), c.definition FROM sys.check_constraints c WHERE c.is_disabled = 0"
                    : "SELECT format('%I.%I', n.nspname, t.relname), 'no two rows with the same ' || regexp_replace(pg_get_indexdef(i.indexrelid), '^.*? USING \\w+ ', '') "
                        + "FROM pg_index i JOIN pg_class t ON t.oid = i.indrelid JOIN pg_namespace n ON n.oid = t.relnamespace WHERE i.indisunique AND NOT i.indisprimary AND n.nspname NOT IN ('pg_catalog', 'pg_toast') "
                        + "UNION ALL SELECT format('%I.%I', n.nspname, t.relname), pg_get_constraintdef(c.oid) FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid JOIN pg_namespace n ON n.oid = t.relnamespace WHERE c.contype = 'c'");

                var tables = columns.GroupBy(c => c[0]).ToDictionary(g => g.Key, g => g.ToList());
                string Bare(string given) => Regex.Replace(given, @"[\[\]""`\s]", "").ToLowerInvariant();
                var order = new List<string>();
                var visiting = new HashSet<string>();
                var unknown = new List<string>();
                bool MustHave(string table, string column) => tables[table].Any(c => c[2] == column && c[4] == "1");
                void Visit(string table)
                {
                    if (!tables.ContainsKey(table) || !visiting.Add(table))
                    {
                        return;
                    }

                    foreach (var other in references.Where(r => r[1] == table && MustHave(table, r[2])).Select(r => r[3]).Distinct())
                    {
                        Visit(other);
                    }

                    order.Add(table);
                }

                foreach (var wanted in args[3..].Select(Bare))
                {
                    if (tables.Where(t => Bare(t.Key) == wanted || Bare(t.Value[0][1]) == wanted).Select(t => t.Key).FirstOrDefault() is { } found)
                    {
                        Visit(found);
                    }
                    else
                    {
                        unknown.Add(wanted);
                    }
                }

                var place = 0;
                foreach (var table in order)
                {
                    Console.WriteLine($"{++place}. {table}");
                    Console.WriteLine($"   must have: {string.Join(", ", tables[table].Where(c => c[4] == "1").Select(c => $"{c[2]} {c[3]}").DefaultIfEmpty("nothing"))}");
                    foreach (var key in references.Where(r => r[1] == table).GroupBy(r => r[0]))
                    {
                        var must = key.All(k => MustHave(table, k[2]));
                        Console.WriteLine($"   {(must ? "refers to" : "may refer to")}: {string.Join(", ", key.Select(k => k[2]))} -> {key.First()[3]} ({string.Join(", ", key.Select(k => k[4]))})");
                    }

                    foreach (var rule in rules.Where(r => r[0] == table).Select(r => r[1]))
                    {
                        Console.WriteLine($"   holds: {(rule.Length > 300 ? rule[..300] + " ..." : rule)}");
                    }

                    var free = tables[table].Where(c => c[4] != "1").Select(c => c[2]).ToList();
                    if (free.Count > 0)
                    {
                        Console.WriteLine($"   may be left out: {string.Join(", ", free)}");
                    }
                }

                if (unknown.Count > 0)
                {
                    Console.WriteLine($"No table is named {string.Join(", ", unknown)}. There are: {string.Join(", ", tables.Values.Select(c => c[0][1]).Distinct())}");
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
