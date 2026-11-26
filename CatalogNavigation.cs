using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DiskMaster;

record CatalogPage(string Revision, List<CatalogFile> Files, long? Next);
record FolderKey(string Source, string Root, string Path, bool Cloud, bool Partial, string Revision);
record FolderIndex(FolderKey Folder, long Files, long Size, long? Allocated, string[] Children, bool Exists = true);
record FolderPage(FolderKey Folder, long Files, long Size, long? Allocated, string[] Folders, string? Next);

sealed partial class Catalog
{
    static string Revision(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SummaryVersionQuery;
        return (string)command.ExecuteScalar()!;
    }

    public CatalogPage Page(string? expectedRevision, long after, string source = "", string folder = "",
        string category = "", string query = "", CancellationToken token = default)
    {
        if (after < 0 || after > 0 && expectedRevision is null || folder.Length > 0 && source.Length == 0)
            throw new IOException("A cursor requires its original index revision and folder queries require a source.");
        if (query.Length > 200 || category.Length > 40) throw new IOException("Shorten the catalog query.");
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        string revision = Revision(connection, transaction);
        if (expectedRevision is not null && expectedRevision != revision)
            throw new IOException("The catalog revision changed. Start the query again.");
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        using var interrupt = Interrupt(command, token);
        command.CommandText = Select + "WHERE f.id>$after";
        command.Parameters.AddWithValue("$after", after);
        if (source.Length > 0)
        {
            command.CommandText += " AND f.source=$source";
            command.Parameters.AddWithValue("$source", source);
        }
        if (folder.Length > 0)
        {
            var scope = GetFolderKey(connection, transaction, source, folder);
            command.CommandText += " AND f.path>=$folder AND f.path<$end";
            command.Parameters.AddWithValue("$folder", scope.Path);
            command.Parameters.AddWithValue("$end", End(scope.Path));
        }
        if (category.Length > 0)
        {
            command.CommandText += " AND f.category=$category";
            command.Parameters.AddWithValue("$category", category);
        }
        if (query.Length > 0)
        {
            connection.CreateFunction("contains_name", (string value, string term) => value.Contains(term, StringComparison.OrdinalIgnoreCase));
            command.CommandText += " AND contains_name(f.path,$query)";
            command.Parameters.AddWithValue("$query", query);
        }
        const int pageSize = 50;
        command.CommandText += " ORDER BY f.id LIMIT " + (pageSize + 1);
        var files = new List<CatalogFile>(pageSize);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (files.Count == pageSize) return new(revision, files, files[^1].Id);
            files.Add(Read(rows));
        }
        return new(revision, files, null);
    }

    public CatalogFile? FindPath(string source, string path)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = Select + "WHERE f.source=$source AND f.path=$path ORDER BY f.id LIMIT 1";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$path", path);
        using var row = command.ExecuteReader();
        return row.Read() ? Read(row) : null;
    }

    public FolderKey GetFolderKey(string source, string path)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return GetFolderKey(connection, transaction, source, path);
    }

    static FolderKey GetFolderKey(SqliteConnection connection, SqliteTransaction transaction, string source, string path)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name,cloud,partial,updated FROM sources WHERE id=$source";
        command.Parameters.AddWithValue("$source", source);
        string root, updated;
        bool cloud, partial;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) throw new IOException("The source is not in the catalog.");
            cloud = row.GetBoolean(1);
            root = FolderPath(row.GetString(0), cloud);
            partial = row.GetBoolean(2);
            updated = row.GetString(3);
        }
        path = path.Length == 0 ? root : FolderPath(path, cloud);
        if (!path.StartsWith(root, StringComparison.Ordinal) ||
            path[root.Length..].Split(cloud ? '/' : '\\').Any(part => part is "." or ".."))
            throw new IOException("Use the folder path returned by the catalog.");
        command.CommandText = """
            SELECT coalesce((SELECT revision FROM folder_revisions WHERE source=$source AND path=$path),'')
                || CASE WHEN $path=$root
                    OR EXISTS(SELECT 1 FROM directories WHERE source=$source AND path >= $path AND path < $end)
                    OR EXISTS(SELECT 1 FROM files WHERE source=$source AND path >= $path AND path < $end)
                   THEN '' ELSE ':missing' END
            """;
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$end", End(path));
        return new(source, root, path, cloud, partial, updated + ":" + (command.ExecuteScalar() as string ?? ""));
    }

    public FolderIndex DescribeFolder(FolderKey key, CancellationToken token)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (GetFolderKey(connection, transaction, key.Source, key.Path) != key)
            throw new IOException("The indexed folder changed. Open it again.");
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        using var interrupt = Interrupt(command, token);
        command.Parameters.AddWithValue("$source", key.Source);
        command.Parameters.AddWithValue("$path", key.Path);
        command.Parameters.AddWithValue("$end", End(key.Path));
        command.Parameters.AddWithValue("$separator", key.Cloud ? "/" : "\\");
        command.Parameters.AddWithValue("$root", key.Root);
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM browse_versions b JOIN sources s ON s.id=b.source
                WHERE b.source=$source AND b.filtered=0 AND b.version=s.updated AND s.name=$root)
            """;
        if (Convert.ToBoolean(command.ExecuteScalar()))
        {
            command.CommandText = """
                SELECT path,files,size,allocated FROM browse_folders INDEXED BY browse_by_parent
                WHERE source=$source AND filtered=0 AND parent=$path ORDER BY path
                """;
            var cachedChildren = new List<string>();
            long cachedFiles = 0, cachedSize = 0;
            long? cachedAllocation = null;
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    cachedChildren.Add(rows.GetString(0));
                    cachedFiles += rows.GetInt64(1);
                    if (!rows.IsDBNull(2)) cachedSize += rows.GetInt64(2);
                    if (!rows.IsDBNull(3)) cachedAllocation = (cachedAllocation ?? 0) + rows.GetInt64(3);
                }
            }
            command.CommandText = """
                SELECT count(*),coalesce(sum(size),0),sum(allocated)
                FROM files INDEXED BY by_parent WHERE source=$source AND substr(path,1,length(path)-length(name))=$path
                """;
            using (var row = command.ExecuteReader())
            {
                row.Read();
                cachedFiles += row.GetInt64(0);
                cachedSize += row.GetInt64(1);
                if (!row.IsDBNull(2)) cachedAllocation = (cachedAllocation ?? 0) + row.GetInt64(2);
            }
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM browse_folders WHERE source=$source AND filtered=0 AND path=$path)";
            bool existsInCache = key.Path == key.Root || cachedFiles > 0 || cachedChildren.Count > 0 || Convert.ToBoolean(command.ExecuteScalar());
            return new(key, cachedFiles, cachedSize, cachedAllocation, cachedChildren.ToArray(), existsInCache);
        }
        command.CommandText = """
            SELECT count(*),coalesce(sum(size),0),sum(allocated)
            FROM files WHERE source=$source AND path >= $path AND path < $end
            """;
        long files, size;
        long? allocated;
        using (var row = command.ExecuteReader())
        {
            row.Read();
            files = row.GetInt64(0);
            size = row.GetInt64(1);
            allocated = row.IsDBNull(2) ? null : row.GetInt64(2);
        }
        command.CommandText = """
            WITH descendants AS (
                SELECT path FROM directories WHERE source=$source AND path>$path AND path<$end
                UNION ALL
                SELECT path FROM files WHERE source=$source AND path>=$path AND path<$end
            ), relative AS (
                SELECT substr(path,length($path)+1) AS suffix FROM descendants
            )
            SELECT DISTINCT $path||substr(suffix,1,instr(suffix,$separator)) AS child
            FROM relative WHERE instr(suffix,$separator)>0 ORDER BY child
            """;
        var children = new List<string>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                children.Add(rows.GetString(0));
            }
        }
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM directories WHERE source=$source AND path=$path)";
        bool exists = key.Path == key.Root || files > 0 || children.Count > 0 || Convert.ToBoolean(command.ExecuteScalar());
        return new(key, files, size, allocated, children.ToArray(), exists);
    }

    static string FolderPath(string path, bool cloud)
    {
        if (cloud && path.EndsWith(':')) return path;
        char separator = cloud ? '/' : '\\';
        return path.TrimEnd(separator) + separator;
    }

    public void RemoveMissingFolder(FolderKey expected)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (expected.Path == expected.Root || GetFolderKey(connection, transaction, expected.Source, expected.Path) != expected) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM files WHERE source=$source AND path >= $path AND path < $end;
            DELETE FROM directories WHERE source=$source AND path >= $path AND path < $end;
            DELETE FROM browse_versions WHERE source=$source;
            DELETE FROM summaries WHERE kind=$health||$source OR kind='health-source-v2:'||$source OR kind='file-count:'||$source;
            INSERT OR REPLACE INTO summaries VALUES ('catalog-file-revision',hex(randomblob(16)),X'');
            """;
        command.Parameters.AddWithValue("$source", expected.Source);
        command.Parameters.AddWithValue("$path", expected.Path);
        command.Parameters.AddWithValue("$end", End(expected.Path));
        command.Parameters.AddWithValue("$health", SourceHealth);
        command.ExecuteNonQuery();
        MarkFolderRevisions(connection, transaction, expected.Source, expected.Path, expected.Root, expected.Cloud ? '/' : '\\');
        transaction.Commit();
    }

    static void MarkFileFolder(SqliteConnection connection, SqliteTransaction transaction, long id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT f.source,f.path,s.name,s.cloud FROM files f JOIN sources s ON s.id=f.source WHERE f.id=$id";
        command.Parameters.AddWithValue("$id", id);
        string source, path, root;
        char separator;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return;
            source = row.GetString(0);
            path = row.GetString(1);
            bool cloud = row.GetBoolean(3);
            root = FolderPath(row.GetString(2), cloud);
            separator = cloud ? '/' : '\\';
        }
        MarkFolderRevisions(connection, transaction, source,
            path[..Math.Max(root.Length, path.LastIndexOf(separator) + 1)], root, separator);
    }

    static void MarkFolderRevisions(SqliteConnection connection, SqliteTransaction transaction, string source, string path, string root, char separator)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO folder_revisions VALUES ($source,$path,$revision)";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$revision", Guid.NewGuid().ToString("N"));
        var folder = command.Parameters.AddWithValue("$path", root);
        while (true)
        {
            folder.Value = path;
            command.ExecuteNonQuery();
            if (path.Length <= root.Length) break;
            path = path[..Math.Max(root.Length, path.LastIndexOf(separator, path.Length - 2) + 1)];
        }
    }
}

sealed class FolderIndexes(Catalog catalog, string dataDirectory)
{
    public FolderPage Page(string source, string path, string? revision = null, string after = "", CancellationToken token = default)
    {
        var index = Open(source, path, token);
        if (!index.Exists) throw new IOException("The folder is not in the catalog.");
        if ((after.Length > 0 || revision is not null) && index.Folder.Revision != revision)
            throw new IOException("The folder changed. Start from its first page.");
        var children = index.Children.Where(child => string.CompareOrdinal(child, after) > 0).Take(51).ToArray();
        return new(index.Folder, index.Files, index.Size, index.Allocated, children.Take(50).ToArray(),
            children.Length > 50 ? children[49] : null);
    }

    public FolderIndex Open(string source, string path, CancellationToken token = default)
    {
        var folder = catalog.GetFolderKey(source, path);
        string directory = DirectoryFor(source, folder.Path);
        string snapshot = Path.Combine(directory, "entries.json");
        try
        {
            var cached = JsonSerializer.Deserialize<FolderIndex>(File.ReadAllBytes(snapshot));
            if (cached?.Folder == folder && File.Exists(Path.Combine(directory, "index.md"))) return cached;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException) { }
        var current = catalog.DescribeFolder(folder, token);
        Directory.CreateDirectory(directory);
        var document = new StringBuilder("---\nokf_version: \"0.2\"\ntype: Index\ngenerated: true\n---\n\n# Indexed folder\n\n")
            .Append("Source: ").AppendLine(JsonSerializer.Serialize(folder.Source))
            .Append("Folder: ").AppendLine(JsonSerializer.Serialize(folder.Path))
            .Append("Revision: ").AppendLine(JsonSerializer.Serialize(folder.Revision))
            .Append("Partial: ").AppendLine(folder.Partial ? "yes" : "no")
            .Append("Files: ").AppendLine(current.Files.ToString())
            .Append("Indexed bytes: ").AppendLine(current.Size.ToString());
        foreach (string child in current.Children)
        {
            string link = Path.GetRelativePath(directory, Path.Combine(DirectoryFor(source, child), "index.md")).Replace('\\', '/');
            document.Append("- [Folder](").Append(link).Append(") ").AppendLine(JsonSerializer.Serialize(child));
        }
        Write(Path.Combine(directory, "index.md"), Encoding.UTF8.GetBytes(document.ToString()));
        Write(snapshot, JsonSerializer.SerializeToUtf8Bytes(current));
        return current;
    }

    string DirectoryFor(string source, string path) => Path.Combine(dataDirectory, "indexes",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source + "\0" + path))));

    static void Write(string path, byte[] bytes)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
