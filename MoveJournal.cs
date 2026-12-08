using System.IO;
using System.Security.Principal;
using Microsoft.Data.Sqlite;

namespace PCAssistant;

internal sealed record MovePlan(string Id, long RootId, string Root, string Source,
                                string Destination, string Identity, string? UndoOf);
internal sealed record MoveOutcome(bool Completed, string Message);

internal static class MoveJournal
{
    internal static T Exclusive<T>(Func<T> operation)
    {
        using var user = WindowsIdentity.GetCurrent();
        using var mutex = new Mutex(false, $@"Global\PCAssistant.IndexWriter.{user.User!.Value}");
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
            throw new IOException("Another Klint window is scanning or updating the index. Try again when it finishes.");

        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    internal static void Init()
    {
        using var conn = Db.Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Actions (
                Sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                PlanId TEXT NOT NULL UNIQUE,
                RootId INTEGER NOT NULL,
                SourcePath TEXT NOT NULL,
                DestPath TEXT NOT NULL,
                FileIdentity TEXT NOT NULL,
                UndoOf TEXT,
                BatchId TEXT,
                Status TEXT NOT NULL,
                CreatedUtc TEXT NOT NULL,
                Error TEXT,
                FinishedUtc TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_actions_root_status ON Actions(RootId, Status, Sequence);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Actions') WHERE name='BatchId'";
        if ((long)cmd.ExecuteScalar()! == 0)
        {
            cmd.CommandText = "ALTER TABLE Actions ADD COLUMN BatchId TEXT";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    internal static MovePlan PreviewMove(long rootId, string root, FileRow row, string directory)
    {
        if (row.MoveIdentity is not { } identity)
            throw new IOException("Scan this folder again to record the selected file's identity.");

        string destination = Path.Combine(directory, Path.GetFileName(row.FullPath));
        MoveFileSystem.Validate(root, row.FullPath, destination, identity);
        return new MovePlan(NewId(), rootId, root, row.FullPath, destination, identity, null);
    }

    internal static MovePlan PreviewUndo(long rootId, string root) => Exclusive(() =>
    {
        using var conn = Db.Open();
        Reconcile(conn, rootId, root);
        var last = LastMove(conn, rootId, root) ?? throw new IOException("There is no completed move to undo for this folder.");
        MoveFileSystem.Validate(root, last.Destination, last.Source, last.Identity);
        return new MovePlan(NewId(), rootId, root, last.Destination, last.Source, last.Identity, last.Id);
    });

    internal static List<string> Recover(long rootId, string root) => Exclusive(() =>
    {
        using var conn = Db.Open();
        Reconcile(conn, rootId, root);
        return ReadActions(conn, rootId, root, "review")
            .Select(a => $"From {a.Source}{Environment.NewLine}To {a.Destination}")
            .ToList();
    });

    internal static MoveOutcome Execute(MovePlan plan) => Exclusive(() =>
    {
        using var conn = Db.Open();
        Reconcile(conn, plan.RootId, plan.Root);
        if (plan.UndoOf != null && LastMove(conn, plan.RootId, plan.Root)?.Id != plan.UndoOf)
            throw new IOException("The latest completed move changed. Open a new undo preview.");

        MoveFileSystem.Validate(plan.Root, plan.Source, plan.Destination, plan.Identity);
        InsertPending(conn, plan, null, null);
        return ExecutePending(conn, plan, createMissingFolders: false);
    });

    internal static List<OrganizeResult> ExecuteBatch(IReadOnlyList<MovePlan> selected) => Exclusive(() =>
    {
        if (selected.Count == 0)
            return new List<OrganizeResult>();

        var first = selected[0];
        if (selected.Any(plan => plan.RootId != first.RootId || plan.Root != first.Root || plan.UndoOf != null))
            throw new IOException("An organize batch must use one scanned folder.");

        using var conn = Db.Open();
        Reconcile(conn, first.RootId, first.Root);
        var errors = new Dictionary<MovePlan, string>();
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var destinations = new HashSet<string>(selected.Select(plan => plan.Destination),
            StringComparer.OrdinalIgnoreCase);
        if (destinations.Count != selected.Count)
            throw new IOException("More than one selected file has the same destination. Edit the preview.");

        foreach (var plan in selected)
        {
            try
            {
                if (!sources.Add(plan.Source))
                    throw new IOException("A file can only be selected once per batch.");
                for (string? parent = Path.GetDirectoryName(plan.Destination);
                     parent != null; parent = Path.GetDirectoryName(parent))
                {
                    if (destinations.Contains(parent))
                        throw new IOException("A selected destination would occupy this file's destination folder.");
                }
                MoveFileSystem.Validate(plan.Root, plan.Source, plan.Destination, plan.Identity, allowMissingFolders: true);
            }
            catch (IOException ex)
            {
                errors[plan] = ex.Message;
            }
        }
        if (errors.Count != 0)
            return selected.Select(plan => new OrganizeResult(plan,
                new MoveOutcome(false, errors.GetValueOrDefault(plan, "Batch stopped during preflight. Refresh the preview."))))
                .ToList();

        string batchId = NewId();
        using (var tx = conn.BeginTransaction())
        {
            foreach (var plan in selected)
                InsertPending(conn, plan, batchId, tx);
            tx.Commit();
        }

        return selected.Select(plan => new OrganizeResult(plan, ExecutePending(conn, plan, createMissingFolders: true)))
            .ToList();
    });

    static void InsertPending(SqliteConnection conn, MovePlan plan, string? batchId, SqliteTransaction? tx)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Actions(PlanId, RootId, SourcePath, DestPath, FileIdentity, UndoOf, BatchId, Status, CreatedUtc)
                VALUES($id, $root, $source, $dest, $identity, $undo, $batch, 'pending', $now)
                """;
            cmd.Parameters.AddWithValue("$id", plan.Id);
            cmd.Parameters.AddWithValue("$root", plan.RootId);
            cmd.Parameters.AddWithValue("$source", plan.Source);
            cmd.Parameters.AddWithValue("$dest", plan.Destination);
            cmd.Parameters.AddWithValue("$identity", plan.Identity);
            cmd.Parameters.AddWithValue("$undo", (object?)plan.UndoOf ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$batch", (object?)batchId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    static MoveOutcome ExecutePending(SqliteConnection conn, MovePlan plan, bool createMissingFolders)
    {
        try
        {
            MoveFileSystem.Move(plan.Root, plan.Source, plan.Destination, plan.Identity, createMissingFolders);
        }
        catch (IOException ex)
        {
            string status = ReconcileAction(conn, plan, ex.Message);
            if (status == "review")
                return new MoveOutcome(false, ex.Message + " Check both paths in the recovery notice.");
            if (status == "failed")
                return new MoveOutcome(false, ex.Message);
            return new MoveOutcome(true, CompletedMessage(plan));
        }

        Finish(conn, plan, "done", null);
        return new MoveOutcome(true, CompletedMessage(plan));
    }

    static string NewId() => Guid.NewGuid().ToString("N");

    static string CompletedMessage(MovePlan plan) =>
        plan.UndoOf == null ? $"Moved to {plan.Destination}" : $"Restored to {plan.Destination}";

    static MovePlan? LastMove(SqliteConnection conn, long rootId, string root)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT PlanId, SourcePath, DestPath, FileIdentity, UndoOf
            FROM Actions
            WHERE RootId=$root AND Status='done' AND UndoOf IS NULL
            ORDER BY Sequence DESC LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$root", rootId);
        MovePlan? last;
        using (var reader = cmd.ExecuteReader())
            last = reader.Read() ? ReadPlan(reader, rootId, root) : null;
        if (last == null) return null;

        cmd.CommandText = "SELECT COUNT(*) FROM Actions WHERE UndoOf=$id AND Status='review'";
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$id", last.Id);
        if ((long)cmd.ExecuteScalar()! > 0)
            throw new IOException("The last undo needs review. Check both paths in the recovery notice.");
        return last;
    }

    static List<MovePlan> ReadActions(SqliteConnection conn, long rootId, string root, string status)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT PlanId, SourcePath, DestPath, FileIdentity, UndoOf
            FROM Actions WHERE RootId=$root AND Status=$status ORDER BY Sequence
            """;
        cmd.Parameters.AddWithValue("$root", rootId);
        cmd.Parameters.AddWithValue("$status", status);
        using var reader = cmd.ExecuteReader();
        var actions = new List<MovePlan>();
        while (reader.Read())
            actions.Add(ReadPlan(reader, rootId, root));
        return actions;
    }

    static MovePlan ReadPlan(SqliteDataReader reader, long rootId, string root) =>
        new(reader.GetString(0), rootId, root, reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));

    static void Reconcile(SqliteConnection conn, long rootId, string root)
    {
        foreach (var action in ReadActions(conn, rootId, root, "pending"))
            ReconcileAction(conn, action, null);
    }

    static string ReconcileAction(SqliteConnection conn, MovePlan plan, string? error)
    {
        var source = MoveFileSystem.Probe(plan.Root, plan.Source, plan.Identity);
        var destination = MoveFileSystem.Probe(plan.Root, plan.Destination, plan.Identity);
        string status = (source, destination) switch
        {
            (MovePathState.Missing, MovePathState.Match) => "done",
            (MovePathState.Match, MovePathState.Missing or MovePathState.Other) => "failed",
            _ => "review"
        };
        Finish(conn, plan, status, status switch
        {
            "done" => null,
            "failed" => error ?? "The file is still at its source.",
            _ => error ?? "The file location could not be determined safely."
        });
        return status;
    }

    static void Finish(SqliteConnection conn, MovePlan plan, string status, string? error)
    {
        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        if (status == "done")
        {
            cmd.CommandText = """
                DELETE FROM Files
                    WHERE RootId=$root AND RelPath=$dest
                    AND EXISTS (SELECT 1 FROM Files WHERE RootId=$root AND RelPath=$source AND MoveIdentity=$identity);
                UPDATE Files SET RelPath=$dest, Name=$name, Ext=$ext
                    WHERE RootId=$root AND RelPath=$source AND MoveIdentity=$identity;
                """;
            cmd.Parameters.AddWithValue("$root", plan.RootId);
            cmd.Parameters.AddWithValue("$source", Path.GetRelativePath(plan.Root, plan.Source));
            cmd.Parameters.AddWithValue("$dest", Path.GetRelativePath(plan.Root, plan.Destination));
            cmd.Parameters.AddWithValue("$identity", plan.Identity);
            cmd.Parameters.AddWithValue("$name", Path.GetFileName(plan.Destination));
            cmd.Parameters.AddWithValue("$ext", Path.GetExtension(plan.Destination).ToLowerInvariant());
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
        }

        cmd.CommandText = "UPDATE Actions SET Status=$status, Error=$error, FinishedUtc=$now WHERE PlanId=$id";
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$id", plan.Id);
        cmd.ExecuteNonQuery();

        if (status == "done" && plan.UndoOf != null)
        {
            cmd.CommandText = "UPDATE Actions SET Status='undone' WHERE PlanId=$id";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", plan.UndoOf);
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
