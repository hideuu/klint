using System.IO;
using Microsoft.Data.Sqlite;

namespace PCAssistant;

internal sealed record RecycleAction(string Id, string Source, string Stage, string Identity);

internal sealed class RecycleJournal : IDisposable
{
    readonly long rootId;
    readonly string root;
    readonly SqliteConnection conn;

    internal RecycleJournal(long rootId, string root)
    {
        this.rootId = rootId;
        this.root = root;
        conn = Db.Open();
        CreateSchema(conn);
    }

    static void CreateSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS RecycleActions (
                Sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                ActionId TEXT NOT NULL UNIQUE,
                RootId INTEGER NOT NULL,
                SourcePath TEXT NOT NULL,
                StagePath TEXT NOT NULL,
                FileIdentity TEXT NOT NULL,
                Status TEXT NOT NULL,
                CreatedUtc TEXT NOT NULL,
                FinishedUtc TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_recycle_root_status ON RecycleActions(RootId, Status, Sequence);
            """;
        cmd.ExecuteNonQuery();
    }

    internal static IReadOnlyList<string> RecentJunkActions()
    {
        using var conn = Db.Open();
        CreateSchema(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Status, SourcePath, StagePath FROM RecycleActions
            WHERE RootId IN (-1, -2, -3)
            ORDER BY Sequence DESC LIMIT 100
            """;
        using var reader = cmd.ExecuteReader();
        var actions = new List<string>();
        while (reader.Read())
        {
            string source = reader.GetString(1);
            string stage = reader.GetString(2);
            actions.Add(reader.GetString(0) switch
            {
                "done" => $"Recycled {source}\nRecycle Bin restore path {stage}",
                "failed" => $"Recycle failed for {source}. The file remained at its original path.",
                _ => $"Needs review. Check {source} and {stage} or the Recycle Bin."
            });
        }
        return actions.AsReadOnly();
    }

    internal IReadOnlyList<string> Recover()
    {
        var pending = new List<RecycleAction>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT ActionId, SourcePath, StagePath, FileIdentity
                FROM RecycleActions
                WHERE RootId=$root AND Status='pending'
                ORDER BY Sequence
                """;
            cmd.Parameters.AddWithValue("$root", rootId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                pending.Add(new RecycleAction(reader.GetString(0), reader.GetString(1),
                    reader.GetString(2), reader.GetString(3)));
        }

        var review = new List<string>();
        foreach (var action in pending)
        {
            if (Reconcile(action) == "review")
                review.Add($"Check {action.Source} and {action.Stage} or the Recycle Bin.");
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT SourcePath, StagePath
                FROM RecycleActions
                WHERE RootId=$root AND Status='review'
                ORDER BY Sequence
                """;
            cmd.Parameters.AddWithValue("$root", rootId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string message = $"Check {reader.GetString(0)} and {reader.GetString(1)} or the Recycle Bin.";
                if (!review.Contains(message))
                    review.Add(message);
            }
        }
        return review;
    }

    internal RecycleAction Begin(DuplicateCandidate copy)
    {
        string id = Guid.NewGuid().ToString("N")[..12];
        string stage = Path.Combine(root, DuplicateService.StagePrefix + id, Path.GetFileName(copy.FullPath));
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO RecycleActions (ActionId, RootId, SourcePath, StagePath, FileIdentity, Status, CreatedUtc)
            VALUES ($id, $root, $source, $stage, $identity, 'pending', $now)
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$root", rootId);
        cmd.Parameters.AddWithValue("$source", copy.FullPath);
        cmd.Parameters.AddWithValue("$stage", stage);
        cmd.Parameters.AddWithValue("$identity", copy.Identity);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
        return new RecycleAction(id, copy.FullPath, stage, copy.Identity);
    }

    internal void Finish(RecycleAction action, string status)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (status == "done" && rootId > 0)
        {
            cmd.CommandText = "DELETE FROM Files WHERE RootId=$root AND RelPath=$source AND MoveIdentity=$identity";
            cmd.Parameters.AddWithValue("$root", rootId);
            cmd.Parameters.AddWithValue("$source", Path.GetRelativePath(root, action.Source));
            cmd.Parameters.AddWithValue("$identity", action.Identity);
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
        }

        cmd.CommandText = "UPDATE RecycleActions SET Status=$status, FinishedUtc=$now WHERE ActionId=$id";
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$id", action.Id);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    internal string Reconcile(RecycleAction action)
    {
        var source = MoveFileSystem.Probe(root, action.Source, action.Identity);
        var stage = MoveFileSystem.Probe(root, action.Stage, action.Identity);
        string status = (source, stage) switch
        {
            (MovePathState.Missing, MovePathState.Missing) when rootId > 0 => "done",
            (MovePathState.Match, MovePathState.Missing or MovePathState.Other) => "failed",
            _ => "review"
        };
        Finish(action, status);
        return status;
    }

    public void Dispose() => conn.Dispose();
}
