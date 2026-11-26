using DiskMaster;
using Microsoft.Data.Sqlite;
using System.Diagnostics;

static class InteractionTests
{
    public static void Run()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "DiskMaster-lookup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try
        {
            string root = Path.Combine(fixture, "files") + "\\";
            var catalog = new Catalog(Path.Combine(fixture, "catalog.sqlite"));
            catalog.Scan(new EmptySource(), new(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null), null, CancellationToken.None);
            using (var connection = new SqliteConnection("Data Source=" + Path.Combine(fixture, "catalog.sqlite") + ";Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    WITH RECURSIVE n(value) AS (SELECT 1 UNION ALL SELECT value+1 FROM n WHERE value<1000000)
                    INSERT INTO files(source,path,name,size,allocated,modified,kind,category)
                    SELECT $source,$source||'nested\deep\item-'||value||'.bin','item-'||value||'.bin',1024,1024,
                           '2026-11-26T00:00:00Z','Other','docs' FROM n;
                    DELETE FROM browse_versions;
                    """;
                command.Parameters.AddWithValue("$source", root);
                command.ExecuteNonQuery();
            }
            var folder = catalog.Browse(root, root, false, 0);
            var library = catalog.Browse(root, "", false, 0, library: true);
            if (folder.Count != 1 || library.Count != 1 || folder[0].Files != 1_000_000 || library[0].Files != folder[0].Files)
                throw new Exception("Root folder and library preserve the full indexed subtree.");
            double folderMs = Median(() => catalog.Browse(root, root, false, 0));
            double libraryMs = Median(() => catalog.Browse(root, "", false, 0, library: true));
            Console.WriteLine($"Root lookup, 1,000,000 descendants: folder={folderMs:F1} ms; library={libraryMs:F1} ms");
            if (libraryMs > Math.Max(60, folderMs * 15))
                throw new Exception("The library root must seek by parent, rather than scan every descendant file.");
            Console.WriteLine("PASS: Files library root uses the parent index at the same scale as a folder lookup");
        }
        finally { Directory.Delete(fixture, true); }
    }

    static double Median(Action action)
    {
        var times = new double[3];
        for (int i = 0; i < times.Length; i++)
        {
            var timer = Stopwatch.StartNew();
            action();
            times[i] = timer.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        return times[1];
    }

    sealed class EmptySource : IStorageSource
    {
        public IReadOnlyList<StorageInfo> List() => [];
        public ScanResult Scan(StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken cancellation,
            Action<IndexedFile>? index = null, UnchangedFile? unchanged = null) => new(storage, new Folder(storage.Id), [], false);
    }
}
