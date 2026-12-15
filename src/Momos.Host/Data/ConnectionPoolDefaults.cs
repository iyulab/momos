using System.Data.Common;
using Npgsql;

namespace Momos.Host.Data;

/// <summary>
/// Npgsql's connection pool defaults to 100 connections. The Host opens three pools: one for the
/// application database and two for the project knowledge store, where FluxIndex keeps its vector
/// store and its keyword index on separate pools. A shared PostgreSQL server serves several
/// applications, so an unset ceiling is a way to exhaust it; with these defaults one Host holds at
/// most 4 + 2 x 2 = 8 connections. A ceiling the operator set in the connection string is left
/// alone, and applies to each pool.
/// </summary>
public static class ConnectionPoolDefaults
{
    /// <summary>Connections one pool may hold when the connection string does not say.</summary>
    public const int DefaultMaximumPoolSize = 4;

    /// <summary>The same for each of the knowledge store's two pools. Two is also the least that
    /// works: a write takes a second connection while it holds the first, which is why the
    /// knowledge index lets only one write run at a time.</summary>
    public const int KnowledgeMaximumPoolSize = 2;

    public static string WithMaximumPoolSize(string connectionString, int maximum = DefaultMaximumPoolSize)
    {
        // NpgsqlConnectionStringBuilder reports every known keyword as present, so whether the
        // operator wrote one is read from a plain builder that only holds what was given.
        var given = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (given.ContainsKey("Maximum Pool Size") || given.ContainsKey("MaxPoolSize"))
        {
            return connectionString;
        }

        return new NpgsqlConnectionStringBuilder(connectionString) { MaxPoolSize = maximum }.ConnectionString;
    }
}
