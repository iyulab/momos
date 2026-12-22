using System.Data.Common;
using Npgsql;

namespace Momos.Host.Data;

/// <summary>
/// Npgsql's connection pool defaults to 100 connections. The Host opens two pools: one for the
/// application database and one for the project knowledge store. A shared PostgreSQL server serves
/// several applications, so an unset ceiling is a way to exhaust it; with this default one Host
/// holds at most 4 + 4 = 8 connections. A ceiling the operator set in the connection string is left
/// alone, and applies to each pool.
/// </summary>
public static class ConnectionPoolDefaults
{
    /// <summary>Connections one pool may hold when the connection string does not say.</summary>
    public const int DefaultMaximumPoolSize = 4;

    public static string WithMaximumPoolSize(string connectionString)
    {
        // NpgsqlConnectionStringBuilder reports every known keyword as present, so whether the
        // operator wrote one is read from a plain builder that only holds what was given.
        var given = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (given.ContainsKey("Maximum Pool Size") || given.ContainsKey("MaxPoolSize"))
        {
            return connectionString;
        }

        return new NpgsqlConnectionStringBuilder(connectionString) { MaxPoolSize = DefaultMaximumPoolSize }.ConnectionString;
    }
}
