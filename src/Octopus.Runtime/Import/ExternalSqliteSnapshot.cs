using Microsoft.Data.Sqlite;

namespace Octopus.Runtime.Import;

/// <summary>
/// Opens a read-only SQLite connection against a short-lived temporary copy of the target database (including any
/// sibling <c>-wal</c> and <c>-shm</c> files) so scanning never locks or stalls a live Orca or T3 Code process.
/// </summary>
internal sealed class ExternalSqliteSnapshot : IDisposable
{
    private readonly string _tempDirectory;
    private bool _disposed;

    private ExternalSqliteSnapshot(string tempDirectory, SqliteConnection connection)
    {
        _tempDirectory = tempDirectory;
        Connection = connection;
    }

    public SqliteConnection Connection { get; }

    public static ExternalSqliteSnapshot Open(string sourceDatabasePath)
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"octopus-import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var fileName = Path.GetFileName(sourceDatabasePath);
            var targetPath = Path.Combine(tempDirectory, fileName);
            File.Copy(sourceDatabasePath, targetPath, overwrite: true);

            CopyOptionalSidecar(sourceDatabasePath + "-wal", targetPath + "-wal");
            CopyOptionalSidecar(sourceDatabasePath + "-shm", targetPath + "-shm");

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = targetPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 2,
            }.ToString();

            var connection = new SqliteConnection(connectionString);
            connection.Open();
            return new ExternalSqliteSnapshot(tempDirectory, connection);
        }
        catch
        {
            TryDeleteDirectory(tempDirectory);
            throw;
        }
    }

    public bool TableExists(string name)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is not null;
    }

    public bool ColumnExists(string table, string column)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\")";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1) && string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            Connection.Close();
            Connection.Dispose();
        }
        catch (SqliteException)
        {
            // Ignore shutdown errors on read-only temp copy.
        }
        TryDeleteDirectory(_tempDirectory);
    }

    private static void CopyOptionalSidecar(string source, string destination)
    {
        if (!File.Exists(source))
        {
            return;
        }
        try
        {
            File.Copy(source, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sidecar may disappear after a checkpoint between File.Exists and File.Copy; continue best-effort.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp snapshot.
        }
    }
}
