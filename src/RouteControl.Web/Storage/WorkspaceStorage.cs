using System.Data.Common;
using Microsoft.Data.Sqlite;
using RouteControl.Domain;

namespace RouteControl.Storage;

internal interface IWorkspaceStorage
{
    void Provision(WorkspaceId id);
    DbConnection Open(WorkspaceId id);
}

internal sealed class SqliteWorkspaceStorage(string root, string centralPath, string marketplacePath) : IWorkspaceStorage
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

    public DbConnection Open(WorkspaceId id) => Open(id, SqliteOpenMode.ReadWrite);

    private DbConnection Open(WorkspaceId id, SqliteOpenMode mode)
    {
        var connection = Connect(DatabasePath(id), mode);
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

    internal void AddFixtureNote(WorkspaceId id, string note)
    {
        using var connection = Open(id);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE demo_note (id INTEGER PRIMARY KEY CHECK (id = 1), note TEXT NOT NULL);
            INSERT INTO demo_note (id, note) VALUES (1, $note);
            """;
        var value = command.CreateParameter();
        value.ParameterName = "$note";
        value.Value = note;
        command.Parameters.Add(value);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal string? ReadFixtureNote(WorkspaceId id)
    {
        using var connection = Open(id, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT note FROM demo_note WHERE id = 1";
        return command.ExecuteScalar() as string;
    }

    internal string DatabasePath(WorkspaceId id)
    {
        var path = Path.Combine(root, id.ToString(), DatabaseName);
        try
        {
            SqliteStoragePaths.RequireSeparate(path, centralPath);
            SqliteStoragePaths.RequireSeparate(path, marketplacePath);
        }
        catch (InvalidOperationException error)
        {
            throw new IOException("Workspace storage overlaps a global SQLite store.", error);
        }
        return path;
    }

    private static SqliteConnection Connect(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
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
