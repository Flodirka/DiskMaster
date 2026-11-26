using Microsoft.Data.Sqlite;

namespace DiskMaster;

record AnalysisGroup(string Name, long Files, long Bytes, long Allocated, long UnknownSize, long UnknownAllocation);
record CatalogAnalysis(string Revision, FolderKey Scope, long Files, long Bytes, long Allocated,
    long UnknownSize, long UnknownAllocation, string GroupBy, AnalysisGroup[] Groups, int? NextOffset, CatalogFile[] Largest);

sealed partial class Catalog
{
    public CatalogAnalysis Analyze(string source, string folder = "", string category = "", string groupBy = "folder",
        int offset = 0, string? expectedRevision = null, CancellationToken token = default)
    {
        if (offset < 0 || category.Length > 40) throw new IOException("Invalid analysis page or category.");
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        string revision = Revision(connection, transaction);
        if (expectedRevision is not null && expectedRevision != revision) throw new IOException("The catalog changed. Repeat the analysis.");
        var scope = GetFolderKey(connection, transaction, source, folder);
        string suffix = "substr(f.path,length($path)+1)";
        string grouping = groupBy switch
        {
            "category" => "coalesce(nullif(f.category,''),'unclassified')",
            "owner" => "coalesce(f.installation,'Unassigned')",
            "folder" => $"CASE WHEN instr({suffix},$sep)>0 THEN $path||substr({suffix},1,instr({suffix},$sep)) ELSE $path END",
            _ => throw new IOException("groupBy must be folder, category or owner.")
        };
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        using var interrupt = Interrupt(command, token);
        string where = " WHERE f.source=$source AND f.path>=$path AND f.path<$end AND ($category='' OR f.category=$category)";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$path", scope.Path);
        command.Parameters.AddWithValue("$end", End(scope.Path));
        command.Parameters.AddWithValue("$category", category);
        command.Parameters.AddWithValue("$sep", scope.Cloud ? "/" : "\\");
        const string totals = "count(*),coalesce(sum(f.size),0),coalesce(sum(f.allocated),0),count(*)-count(f.size),count(*)-count(f.allocated)";
        command.CommandText = "SELECT " + totals + " FROM files f" + where;
        long files, bytes, allocated, unknownSize, unknownAllocation;
        using (var row = command.ExecuteReader())
        {
            row.Read();
            files = row.GetInt64(0); bytes = row.GetInt64(1); allocated = row.GetInt64(2);
            unknownSize = row.GetInt64(3); unknownAllocation = row.GetInt64(4);
        }
        command.CommandText = "SELECT " + grouping + "," + totals + " FROM files f" + where
            + " GROUP BY 1 ORDER BY sum(coalesce(f.allocated,f.size,0)) DESC,1 LIMIT 51 OFFSET $offset";
        command.Parameters.AddWithValue("$offset", offset);
        var groups = new List<AnalysisGroup>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) groups.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetInt64(4), rows.GetInt64(5)));
        int? next = groups.Count > 50 ? offset + 50 : null;
        command.CommandText = Select + where + " ORDER BY coalesce(f.allocated,f.size,0) DESC,f.id LIMIT 50";
        var largest = new List<CatalogFile>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) largest.Add(Read(rows));
        token.ThrowIfCancellationRequested();
        return new(revision, scope, files, bytes, allocated, unknownSize, unknownAllocation,
            groupBy, groups.Take(50).ToArray(), next, largest.ToArray());
    }
}
