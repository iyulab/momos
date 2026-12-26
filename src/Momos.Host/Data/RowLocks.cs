using Microsoft.EntityFrameworkCore;
using Momos.Host.Domain;

namespace Momos.Host.Data;

/// <summary>
/// Reads a row and keeps others from changing it until the current transaction ends. Work that
/// reads a row, decides on what it says and then writes takes the row this way first, so a second
/// caller waits and then decides on the outcome of the first. Only meaningful inside a
/// transaction; without one the lock is gone as soon as the read returns.
/// </summary>
/// <remarks>Lock order, to keep callers from waiting on each other in a circle: request, then
/// project, then checkup.</remarks>
public static class RowLocks
{
    public static async Task<InspectionRequest?> LockInspectionRequestAsync(this MomosDbContext db, Guid id, CancellationToken cancellationToken) =>
        (await db.InspectionRequests
            .FromSql($"""SELECT * FROM "InspectionRequests" WHERE "Id" = {id} FOR UPDATE""")
            .ToListAsync(cancellationToken)).SingleOrDefault();

    public static Task LockProjectAsync(this MomosDbContext db, Guid id, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Projects" WHERE "Id" = {id} FOR NO KEY UPDATE""", cancellationToken);

    public static Task LockCheckupAsync(this MomosDbContext db, Guid id, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Checkups" WHERE "Id" = {id} FOR NO KEY UPDATE""", cancellationToken);

    /// <summary>Taken alone, never together with the locks above.</summary>
    public static Task LockProjectModelAsync(this MomosDbContext db, Guid id, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "ProjectModels" WHERE "Id" = {id} FOR NO KEY UPDATE""", cancellationToken);
}
