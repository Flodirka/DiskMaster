using System.Runtime.InteropServices;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DiskMaster;

record DuplicateGroup(string Evidence, long Size, List<CatalogFile> Files, bool LocalExact);
record DuplicateReport(List<DuplicateGroup> Groups, long SizeCandidatesWithoutSharedHash, int SkippedLocal);

static class Duplicates
{
    const int Sample = 8192;
    static readonly string[] ComparableHashes = ["md5", "sha1", "sha256", "quickxor", "dropbox"];
    const uint Unavailable = 0x1000 | 0x400 | 0x40000 | 0x400000; // Offline, reparse, recall on open/data access.

    public static DuplicateReport Find(Catalog catalog, CancellationToken token) => Find(catalog, null, token);

    public static DuplicateReport Find(Catalog catalog, IProgress<ScanProgress>? progress, CancellationToken token)
    {
        var groups = new List<DuplicateGroup>();
        long unknown = 0;
        int skipped = 0;
        string revision = catalog.SummaryVersion();
        var sizes = catalog.DuplicateSizes(token);
        int total = sizes.Count;
        int completed = 0;
        foreach (var sameSize in catalog.Candidates(sizes, token))
        {
            completed++;
            if (progress != null && (completed % 20 == 0 || completed == total))
                progress.Report(new("", completed, total > 0 ? total : null));
            var cloud = sameSize.Where(file => file.Cloud).ToList();
            var local = sameSize.Where(file => !file.Cloud).ToList();
            var cloudHashes = cloud.SelectMany(file => ReadHashes(file.Hashes).Select(hash => (file, hash))).ToList();
            var algorithms = cloudHashes.Select(item => item.hash.Key).Distinct().ToArray();
            long length = sameSize[0].Size!.Value;
            var digests = new List<(CatalogFile File, string Algorithm, string Value)>();
            digests.AddRange(cloudHashes.Select(item => (item.file, item.hash.Key, item.hash.Value)));
            var localGroups = new Dictionary<string, List<CatalogFile>>(StringComparer.Ordinal);
            if (local.Count > 1 && algorithms.Length == 0)
            {
                var samples = new Dictionary<string, List<CatalogFile>>(StringComparer.Ordinal);
                foreach (var file in local)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var input = Open(file);
                        Add(samples, Fingerprint(input), file);
                    }
                    catch (Exception e) when (Unreadable(e)) { skipped++; }
                }
                local = samples.Values.Where(files => files.Count > 1).SelectMany(files => files).ToList();
            }
            foreach (var file in local)
            {
                token.ThrowIfCancellationRequested();
                if (local.Count < 2 && algorithms.Length == 0) break;
                try
                {
                    using var input = Open(file);
                    var hashes = Hash(input, algorithms, token);
                    Add(localGroups, hashes["sha256"], file);
                    foreach (string algorithm in algorithms) digests.Add((file, algorithm, hashes[algorithm]));
                }
                catch (Exception e) when (Unreadable(e)) { skipped++; }
            }
            foreach (var files in localGroups.Values.Where(files => files.Count > 1))
                groups.Add(new("SHA-256 локальных файлов", length, files, true));

            var matched = new HashSet<long>();
            var displayed = new HashSet<string>();
            foreach (var digest in digests.GroupBy(item => (item.Algorithm, item.Value)))
            {
                var files = digest.Select(item => item.File).DistinctBy(file => file.Id).OrderBy(file => file.Id).ToList();
                if (files.Count < 2 || !files.Any(file => file.Cloud)) continue;
                foreach (var file in files.Where(file => file.Cloud)) matched.Add(file.Id);
                if (displayed.Add(string.Join(",", files.Select(file => file.Id))))
                    groups.Add(new(digest.Key.Algorithm.ToUpperInvariant() + " из метаданных облака", length, files, false));
            }
            unknown += cloud.Count(file => !matched.Contains(file.Id));
        }
        if (catalog.SummaryVersion() != revision)
            throw new IOException("The index changed during the duplicate check. Run the check again.");
        return new(groups, unknown, skipped);
    }

    public static bool Equal(CatalogFile candidate, CatalogFile keep, CancellationToken token)
    {
        using var a = Open(candidate);
        using var b = Open(keep);
        byte[] left = new byte[128 * 1024], right = new byte[left.Length];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int n = a.ReadAtLeast(left, left.Length, false);
            int m = b.ReadAtLeast(right, right.Length, false);
            if (n != m || !left.AsSpan(0, n).SequenceEqual(right.AsSpan(0, m))) return false;
            if (n == 0) return true;
        }
    }

    public static FileStream Open(CatalogFile file)
    {
        if (file.Cloud || ((uint)File.GetAttributes(file.Path) & Unavailable) != 0)
            throw new IOException("Файл доступен только через облако или ссылку.");
        for (var parent = Directory.GetParent(file.Path); parent is not null; parent = parent.Parent)
        {
            if (((uint)parent.Attributes & Unavailable) != 0)
                throw new IOException("Путь проходит через ссылку или облачную папку.");
        }
        string path = file.Path.StartsWith(@"\\?\", StringComparison.Ordinal) ? file.Path : @"\\?\" + file.Path;
        var handle = CreateFileW(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException("Не удалось открыть файл для сравнения.");
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out var information) || (information.Attributes & Unavailable) != 0
                || information.Links != 1 || ((long)information.SizeHigh << 32 | information.SizeLow) != file.Size
                || !DateTimeOffset.TryParse(file.Modified, out var indexedTime)
                || DateTimeOffset.FromFileTime((long)information.WriteHigh << 32 | information.WriteLow) != indexedTime)
                throw new IOException("Файл изменился, имеет жёсткие ссылки или недоступен локально.");
            return new FileStream(handle, FileAccess.Read, 128 * 1024);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    static string Fingerprint(FileStream input)
    {
        Span<byte> buffer = stackalloc byte[2 * Sample];
        int first = input.ReadAtLeast(buffer[..Sample], Sample, false);
        int last = 0;
        if (input.Length > Sample)
        {
            input.Position = Math.Max(Sample, input.Length - Sample);
            last = input.ReadAtLeast(buffer[Sample..], Sample, false);
        }
        return Convert.ToHexString(SHA256.HashData(buffer[..(first + last)]));
    }

    internal static Dictionary<string, string> Hash(FileStream input, IEnumerable<string> extra, CancellationToken token)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha1 = extra.Contains("sha1") ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
        using var md5 = extra.Contains("md5") ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
        using var dropbox = extra.Contains("dropbox") ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var quickXor = extra.Contains("quickxor") ? new byte[20] : null;
        int bit = 0;
        int blockSize = dropbox == null ? 128 * 1024 : 4 * 1024 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            int count;
            while ((count = input.ReadAtLeast(buffer.AsSpan(0, blockSize), blockSize, false)) != 0)
            {
                token.ThrowIfCancellationRequested();
                sha256.AppendData(buffer, 0, count);
                sha1?.AppendData(buffer, 0, count);
                md5?.AppendData(buffer, 0, count);
                if (dropbox != null) dropbox.AppendData(SHA256.HashData(buffer.AsSpan(0, count)));
                if (quickXor != null)
                {
                    for (int i = 0; i < count; i++)
                    {
                        int position = bit / 8;
                        int shifted = buffer[i] << (bit % 8);
                        quickXor[position] ^= (byte)shifted;
                        quickXor[(position + 1) % quickXor.Length] ^= (byte)(shifted >> 8);
                        bit = (bit + 11) % 160;
                    }
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        var result = new Dictionary<string, string> { ["sha256"] = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant() };
        if (sha1 is not null) result["sha1"] = Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
        if (md5 is not null) result["md5"] = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
        if (dropbox is not null) result["dropbox"] = Convert.ToHexString(dropbox.GetHashAndReset()).ToLowerInvariant();
        if (quickXor is not null)
        {
            Span<byte> length = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(length, input.Length);
            for (int i = 0; i < length.Length; i++) quickXor[12 + i] ^= length[i];
            result["quickxor"] = Convert.ToHexString(quickXor).ToLowerInvariant();
        }
        return result;
    }

    internal static IEnumerable<KeyValuePair<string, string>> ReadHashes(string? hashes)
    {
        if (hashes is null) yield break;
        using var document = JsonDocument.Parse(hashes);
        foreach (var item in document.RootElement.EnumerateObject())
        {
            string algorithm = item.Name.Replace("-", "").ToLowerInvariant();
            if (algorithm == "quickxorhash") algorithm = "quickxor";
            if (algorithm == "dropboxhash") algorithm = "dropbox";
            int expected = algorithm switch { "md5" => 32, "sha1" or "quickxor" => 40, "sha256" or "dropbox" => 64, _ => 0 };
            if (expected > 0 && ComparableHashes.Contains(algorithm) && item.Value.ValueKind == JsonValueKind.String
                && item.Value.GetString() is string hash && hash.Length == expected && hash.All(Uri.IsHexDigit))
                yield return new(algorithm, hash.ToLowerInvariant());
        }
    }

    static void Add(Dictionary<string, List<CatalogFile>> map, string key, CatalogFile file)
    {
        if (!map.TryGetValue(key, out var files)) map[key] = files = [];
        files.Add(file);
    }

    static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    [StructLayout(LayoutKind.Sequential)]
    struct HandleInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation info);
}
