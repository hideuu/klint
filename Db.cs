using System.IO;
using Microsoft.Data.Sqlite;

namespace PCAssistant;

public record FileEntry(string Rel, long Size, long Disk, string? FileId);
public record RootInfo(int Skipped, bool Completed, DateTime? LastScanLocal);

public static class Db
{
    static readonly string DbPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCAssistant", "index.db");

    public static SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        return conn;
    }

    public static void Init()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS Roots (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    Path TEXT NOT NULL UNIQUE
);
CREATE TABLE IF NOT EXISTS Files (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    RootId INTEGER NOT NULL,
    RelPath TEXT NOT NULL,
    Name TEXT NOT NULL,
    Ext TEXT NOT NULL,
    Size INTEGER NOT NULL,
    SizeOnDisk INTEGER NOT NULL,
    ModifiedUtc TEXT NOT NULL,
    Generation INTEGER NOT NULL,
    UNIQUE (RootId, RelPath)
);
CREATE INDEX IF NOT EXISTS idx_files_ext ON Files(Ext);
CREATE INDEX IF NOT EXISTS idx_files_size ON Files(Size);
CREATE INDEX IF NOT EXISTS idx_files_mod ON Files(ModifiedUtc);";
            cmd.ExecuteNonQuery();
        }

        // Milestone 2 columns. Safe to run on a database created by Milestone 1.
        AddColumnIfMissing(conn, tx, "Files", "FileId", "TEXT");
        AddColumnIfMissing(conn, tx, "Files", "MoveIdentity", "TEXT");
        AddColumnIfMissing(conn, tx, "Roots", "LastScanUtc", "TEXT");
        AddColumnIfMissing(conn, tx, "Roots", "Skipped", "INTEGER");
        AddColumnIfMissing(conn, tx, "Roots", "ScanCompleted", "INTEGER");
        tx.Commit();
    }

    static void AddColumnIfMissing(SqliteConnection conn, SqliteTransaction tx, string table, string column, string type)
    {
        using var chk = conn.CreateCommand();
        chk.Transaction = tx;
        chk.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}'";
        if ((long)chk.ExecuteScalar()! > 0) return;

        using var alter = conn.CreateCommand();
        alter.Transaction = tx;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
        alter.ExecuteNonQuery();
    }

    public static long GetOrCreateRoot(string path)
    {
        using var conn = Open();
        using (var ins = conn.CreateCommand())
        {
            ins.CommandText = "INSERT OR IGNORE INTO Roots(Path) VALUES($p)";
            ins.Parameters.AddWithValue("$p", path);
            ins.ExecuteNonQuery();
        }
        using var sel = conn.CreateCommand();
        sel.CommandText = "SELECT Id FROM Roots WHERE Path=$p";
        sel.Parameters.AddWithValue("$p", path);
        return (long)sel.ExecuteScalar()!;
    }

    public static long NextGeneration(SqliteConnection conn, long rootId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(Generation),0)+1 FROM Files WHERE RootId=$r";
        cmd.Parameters.AddWithValue("$r", rootId);
        return (long)cmd.ExecuteScalar()!;
    }

    public static void SaveScanInfo(long rootId, int skipped, bool completed)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Roots SET LastScanUtc=$t, Skipped=$s, ScanCompleted=$c WHERE Id=$r";
        cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$s", skipped);
        cmd.Parameters.AddWithValue("$c", completed ? 1 : 0);
        cmd.Parameters.AddWithValue("$r", rootId);
        cmd.ExecuteNonQuery();
    }

    public static RootInfo GetScanInfo(long rootId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT LastScanUtc, Skipped, ScanCompleted FROM Roots WHERE Id=$r";
        cmd.Parameters.AddWithValue("$r", rootId);
        using var rd = cmd.ExecuteReader();
        if (!rd.Read()) return new RootInfo(0, true, null);

        DateTime? when = rd.IsDBNull(0)
            ? null
            : DateTime.Parse(rd.GetString(0), null, System.Globalization.DateTimeStyles.RoundtripKind).ToLocalTime();
        int skipped = rd.IsDBNull(1) ? 0 : rd.GetInt32(1);
        bool completed = rd.IsDBNull(2) || rd.GetInt32(2) == 1;
        return new RootInfo(skipped, completed, when);
    }

    internal static long CountIndexedFiles(long rootId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Files WHERE RootId=$r";
        cmd.Parameters.AddWithValue("$r", rootId);
        return (long)cmd.ExecuteScalar()!;
    }

    public static List<FileEntry> GetAllFiles(long rootId)
    {
        var list = new List<FileEntry>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT RelPath, Size, SizeOnDisk, FileId FROM Files WHERE RootId=$r";
        cmd.Parameters.AddWithValue("$r", rootId);
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
            list.Add(new FileEntry(rd.GetString(0), rd.GetInt64(1), rd.GetInt64(2),
                                   rd.IsDBNull(3) ? null : rd.GetString(3)));
        return list;
    }

    internal static List<FileRow> GetIndexedRows(long rootId, string rootPath) =>
        ReadRows(rootId, rootPath, null, null);

    public static List<FileRow> Search(long rootId, string rootPath, string text, string[]? exts) =>
        ReadRows(rootId, rootPath, text, exts);

    static List<FileRow> ReadRows(long rootId, string rootPath, string? text, string[]? exts)
    {
        var list = new List<FileRow>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();

        var sql = "SELECT RelPath, Name, Ext, Size, SizeOnDisk, ModifiedUtc, MoveIdentity FROM Files WHERE RootId=$r";
        cmd.Parameters.AddWithValue("$r", rootId);
        if (text != null)
        {
            string escaped = text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            sql += " AND Name LIKE $q ESCAPE '\\'";
            cmd.Parameters.AddWithValue("$q", "%" + escaped + "%");
        }

        if (exts != null && exts.Length > 0)
        {
            var names = new List<string>();
            for (int i = 0; i < exts.Length; i++)
            {
                names.Add("$e" + i);
                cmd.Parameters.AddWithValue("$e" + i, exts[i]);
            }
            sql += " AND Ext IN (" + string.Join(",", names) + ")";
        }
        sql += text == null ? " ORDER BY RelPath" : " ORDER BY Size DESC LIMIT 5000";
        cmd.CommandText = sql;

        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            string rel = rd.GetString(0);
            list.Add(new FileRow
            {
                FullPath = Path.Combine(rootPath, rel),
                Folder = Path.GetDirectoryName(rel) ?? "",
                Name = rd.GetString(1),
                Ext = rd.GetString(2),
                Size = rd.GetInt64(3),
                SizeOnDisk = rd.GetInt64(4),
                MoveIdentity = rd.IsDBNull(6) ? null : rd.GetString(6),
                ModifiedLocal = DateTime.Parse(rd.GetString(5), null,
                    System.Globalization.DateTimeStyles.RoundtripKind).ToLocalTime()
            });
        }
        return list;
    }
}
