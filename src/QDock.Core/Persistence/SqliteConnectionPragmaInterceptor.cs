using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace QDock.Core.Persistence;

/// <summary>
/// Applies per-connection SQLite PRAGMAs that are not persisted in the database file.
/// WAL journal mode itself is persistent and is enabled once by <see cref="QDockDbSeeder"/> at startup.
/// </summary>
public sealed class SqliteConnectionPragmaInterceptor : DbConnectionInterceptor
{
    private const string SynchronousNormalPragma = "PRAGMA synchronous=NORMAL;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = SynchronousNormalPragma;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = SynchronousNormalPragma;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
