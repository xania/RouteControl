using System.Data.Common;
using Microsoft.Data.Sqlite;
using RouteControl.Domain;

namespace RouteControl.Storage;

internal interface IWorkspaceStorage
{
    void Provision(WorkspaceId id);
    DbConnection Open(WorkspaceId id);
}

internal sealed class SqliteWorkspaceStorage(string root) : IWorkspaceStorage
{
    private const string DatabaseName = "workspace.db";

    public void Provision(WorkspaceId id)
    {
        var path = DatabasePath(id);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(root);
        if (Path.Exists(directory))
        {
            throw new IOException("The workspace directory already exists.");
        }
        Directory.CreateDirectory(directory);
        path = DatabasePath(id);
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        using var connection = Connect(path);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE workspace_identity (id TEXT PRIMARY KEY NOT NULL);
            INSERT INTO workspace_identity (id) VALUES ($id);
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public DbConnection Open(WorkspaceId id)
    {
        var connection = Connect(DatabasePath(id));
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id FROM workspace_identity";
            if (!Equals(command.ExecuteScalar(), id.ToString()))
            {
                throw new IOException("The database belongs to a different workspace.");
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private string DatabasePath(WorkspaceId id)
    {
        var directory = Path.Combine(root, id.ToString());
        RejectDirectoryLinks(new DirectoryInfo(directory));
        var path = Path.Combine(directory, DatabaseName);
        RejectLink(path);
        RejectLink(path + "-journal");
        RejectLink(path + "-wal");
        RejectLink(path + "-shm");
        return path;
    }

    private static void RejectDirectoryLinks(DirectoryInfo directory)
    {
        if (directory.Parent is { } parent)
        {
            RejectDirectoryLinks(parent);
        }
        RejectLink(directory.FullName);
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Links are forbidden in workspace storage paths.");
            }
        }
        catch (FileNotFoundException)
        {
            // Provisioning may start with a missing directory or database.
        }
        catch (DirectoryNotFoundException)
        {
            // SQLite sidecar files and their parent directory may not exist yet.
        }
    }

    private static SqliteConnection Connect(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
