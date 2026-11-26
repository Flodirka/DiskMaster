using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DiskMaster;

record ReportEntry(long Id, string Kind, DateTimeOffset Created, string Title, string Status);
record PlanApplicationAction(string Operation, string Source, string? Destination, string State, string? Result = null);
record PlanApplication(long PlanId, string Operation, PlanApplicationAction[] Actions);
record SavedFolder(int Parent, string Path, long Logical, long Allocated, bool AllocationUnknown, bool Partial, bool Cloud, List<FileItem> Files);
record SavedScan(List<SavedFolder> Folders, List<ScanIssue> Issues, string Status)
{
    public static SavedScan Capture(Folder root, List<ScanIssue> issues, string status)
    {
        var entries = new List<SavedFolder>();
        var pending = new Stack<(Folder Folder, int Parent)>();
        pending.Push((root, -1));
        while (pending.TryPop(out var item))
        {
            var folder = item.Folder;
            int index = entries.Count;
            entries.Add(new(item.Parent, folder.Path, folder.Logical, folder.Allocated, folder.AllocationUnknown, folder.Partial, folder.Cloud, folder.LargestFiles));
            for (int i = folder.Children.Count - 1; i >= 0; i--) pending.Push((folder.Children[i], index));
        }
        return new(entries, issues, status);
    }

    public Folder Restore()
    {
        var restored = new List<Folder>(Folders.Count);
        foreach (var saved in Folders)
        {
            var folder = new Folder(saved.Path)
            {
                Logical = saved.Logical, Allocated = saved.Allocated, AllocationUnknown = saved.AllocationUnknown,
                Partial = saved.Partial, Cloud = saved.Cloud
            };
            folder.LargestFiles.AddRange(saved.Files);
            if (saved.Parent >= 0) restored[saved.Parent].Children.Add(folder);
            restored.Add(folder);
        }
        return restored[0];
    }
}

sealed class ReportArchive(string path)
{
    public const int PageSize = 30;
    public const string ChatKind = "agent-chat";
    public const string ApplicationKind = "plan-application";
    public const string ScanHistory = "scan-history";
    const string CurrentPrefix = "current:";
    readonly object initialization = new();
    volatile bool initialized;

    SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 10 }.ToString());
        try
        {
            db.Open();
            if (!initialized)
            {
                lock (initialization)
                    if (!initialized)
                    {
                        Initialize(db);
                        initialized = true;
                    }
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    static void Initialize(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        if (Convert.ToInt64(command.ExecuteScalar()) >= 1) return;
        command.CommandText = "PRAGMA journal_mode=WAL";
        command.ExecuteScalar();
        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS reports (
              id INTEGER PRIMARY KEY, kind TEXT NOT NULL, created TEXT NOT NULL,
              title TEXT NOT NULL, status TEXT NOT NULL, payload BLOB NOT NULL
            );
            CREATE INDEX IF NOT EXISTS reports_by_kind ON reports(kind,id);
            PRAGMA user_version=1;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public long Save<T>(string kind, string title, string status, T report)
    {
        using var db = Open();
        return Insert(db, null, kind, title, status, Pack(report));
    }

    static long Insert(SqliteConnection db, SqliteTransaction? transaction, string kind, string title, string status, byte[] payload)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO reports(kind,created,title,status,payload) VALUES ($kind,$created,$title,$status,$payload)
            RETURNING id
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$payload", payload);
        return (long)command.ExecuteScalar()!;
    }

    public FileStream LockPlan()
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        return new FileStream(Path.Combine(directory, "agent-move.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public long SaveCurrentPlan<T>(string kind, string title, T plan)
    {
        using var lease = LockPlan();
        byte[] payload = Pack(plan);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE reports SET id=(SELECT COALESCE(MAX(id),0)+1 FROM reports),
                kind=$kind, title=$title, created=$created, status='Draft', payload=$payload
            WHERE kind LIKE 'current:%' RETURNING id
            """;
        command.Parameters.AddWithValue("$kind", CurrentPrefix + kind);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$payload", payload);
        long id = command.ExecuteScalar() is long existing
            ? existing : Insert(db, transaction, CurrentPrefix + kind, title, "Draft", payload);
        transaction.Commit();
        return id;
    }

    public ReportEntry? CurrentPlan()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT id,kind,created,title,status FROM reports
            WHERE kind LIKE 'current:%' OR kind IN ('agent-plan','health-plan','plan')
            ORDER BY id DESC LIMIT 1
            """;
        using var reader = command.ExecuteReader();
        return reader.Read() ? Entry(reader) : null;
    }

    public long BeginApplication<T>(long id, string kind, T plan, PlanApplication application)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        Update(db, transaction, id, kind, "InProgress", Pack(plan));
        long run = Insert(db, transaction, ApplicationKind, application.Operation, "Running", Pack(application));
        transaction.Commit();
        return run;
    }

    public void UpdateApplication<T>(long id, string kind, T plan, long run, string status, PlanApplication application)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        Update(db, transaction, id, kind, "InProgress", Pack(plan));
        Update(db, transaction, run, ApplicationKind, status, Pack(application));
        transaction.Commit();
    }

    public void RecoverApplications()
    {
        FileStream lease;
        try { lease = LockPlan(); }
        catch (IOException) { return; }
        using (lease)
        using (var db = Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "UPDATE reports SET status='Interrupted' WHERE kind=$kind AND status='Running'";
            command.Parameters.AddWithValue("$kind", ApplicationKind);
            command.ExecuteNonQuery();
        }
    }

    public List<ReportEntry> List(int offset, string? kind = null)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        string filter = kind switch
        {
            null => "kind<>$kind",
            ScanHistory => "kind IN ('scan','duplicates')",
            _ => "kind=$kind"
        };
        command.CommandText = "SELECT id,kind,created,title,status FROM reports WHERE " + filter + " ORDER BY id DESC LIMIT $limit OFFSET $offset";
        if (kind != ScanHistory) command.Parameters.AddWithValue("$kind", kind ?? ChatKind);
        command.Parameters.AddWithValue("$limit", PageSize + 1);
        command.Parameters.AddWithValue("$offset", offset);
        using var reader = command.ExecuteReader();
        var rows = new List<ReportEntry>();
        while (reader.Read()) rows.Add(Entry(reader));
        return rows;
    }

    public ReportEntry? Find(long id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id,kind,created,title,status FROM reports WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Entry(reader) : null;
    }

    public ReportEntry? Latest(string kind)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id,kind,created,title,status FROM reports WHERE kind=$kind ORDER BY id DESC LIMIT 1";
        command.Parameters.AddWithValue("$kind", kind);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Entry(reader) : null;
    }

    public T Load<T>(long id, string kind)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT payload FROM reports WHERE id=$id AND kind IN ($kind,$current)";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$current", CurrentPrefix + kind);
        if (command.ExecuteScalar() is not byte[] payload) throw new IOException("Отчёт не найден.");
        return Unpack<T>(payload);
    }

    public (long Id, AgentPlan Plan)? FindScanDraft(string requestId, long after)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id,payload FROM reports WHERE kind IN ($kind,$current) AND id>$after ORDER BY id DESC";
        command.Parameters.AddWithValue("$kind", AgentPlans.Kind);
        command.Parameters.AddWithValue("$current", CurrentPrefix + AgentPlans.Kind);
        command.Parameters.AddWithValue("$after", after);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var plan = Unpack<AgentPlan>((byte[])rows[1]);
            if (plan.Request?.ScanRequestId == requestId) return (rows.GetInt64(0), plan);
        }
        return null;
    }

    public void Update<T>(long id, string kind, string status, T report)
    {
        using var db = Open();
        Update(db, null, id, kind, status, Pack(report));
    }

    static void Update(SqliteConnection db, SqliteTransaction? transaction, long id, string kind, string status, byte[] payload)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE reports SET payload=$payload,status=$status WHERE id=$id AND kind IN ($kind,$current)";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$current", CurrentPrefix + kind);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$payload", payload);
        if (command.ExecuteNonQuery() == 0) throw new IOException("Отчёт не найден.");
    }

    static ReportEntry Entry(SqliteDataReader row)
    {
        string kind = row.GetString(1);
        if (kind.StartsWith(CurrentPrefix, StringComparison.Ordinal)) kind = kind[CurrentPrefix.Length..];
        return new(row.GetInt64(0), kind, DateTimeOffset.Parse(row.GetString(2), System.Globalization.CultureInfo.InvariantCulture),
            row.GetString(3), row.GetString(4));
    }

    static byte[] Pack<T>(T value)
    {
        using var bytes = new MemoryStream();
        using (var compressed = new GZipStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(compressed, value);
        return bytes.ToArray();
    }

    static T Unpack<T>(byte[] payload)
    {
        using var buffer = new MemoryStream(payload);
        using var compressed = new GZipStream(buffer, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<T>(compressed) ?? throw new IOException("Не удалось прочитать отчёт.");
    }
}
