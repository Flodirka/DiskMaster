using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace DiskMaster;

[Flags]
enum StorageCapabilities { Quota = 1, LogicalSize = 2, LocalAllocation = 4 }
enum QuotaKind { LocalVolume, CloudAccount }
record StorageInfo(string Id, string Name, StorageCapabilities Capabilities, QuotaKind QuotaKind, long? Total, long? Free,
    long? Used = null, string? Backend = null, string? State = null, long? MaxFileSize = null,
    [property: JsonIgnore] string? ConfigFile = null);
record FileItem(string Path, long Logical, long? Allocated);
record IndexedFile(string Path, string Name, long? Size, long? Allocated, DateTimeOffset? Modified, string? Hashes = null);
record ScanIssue(string Path, string Reason);
record ScanProgress(string Path, int Completed, int? Total);
delegate bool UnchangedFile(string path, long size, DateTimeOffset modified, out long? allocated);

interface IStorageSource
{
    IReadOnlyList<StorageInfo> List();
    ScanResult Scan(StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken cancellation,
        Action<IndexedFile>? index = null, UnchangedFile? unchanged = null);
}

sealed class Folder
{
    public string Path { get; }
    public List<Folder> Children { get; } = [];
    public List<FileItem> LargestFiles { get; } = [];
    public long Logical { get; set; }
    public long Allocated { get; set; }
    public bool AllocationUnknown { get; set; }
    public bool Partial { get; set; }
    public bool Cloud { get; init; }
    public Folder(string path) => Path = path;
    public void AddFile(FileItem file)
    {
        Logical += file.Logical;
        if (file.Allocated is long size) Allocated += size; else AllocationUnknown = true;
        LargestFiles.Add(file);
        if (LargestFiles.Count > 200) TrimFiles();
    }
    public void TrimFiles()
    {
        LargestFiles.Sort((a, b) => b.Logical.CompareTo(a.Logical));
        if (LargestFiles.Count > 100) LargestFiles.RemoveRange(100, LargestFiles.Count - 100);
    }
    public void AddChild(Folder child)
    {
        Logical += child.Logical;
        Allocated += child.Allocated;
        AllocationUnknown |= child.AllocationUnknown;
        Partial |= child.Partial;
        LargestFiles.AddRange(child.LargestFiles);
        TrimFiles();
    }
}

record ScanResult(StorageInfo Storage, Folder Root, List<ScanIssue> Issues, bool Cancelled);
record CloudProvider(string Name, string Description, bool Guided);

sealed class LocalStorageSource : IStorageSource
{
    public const string UnknownAllocation = "Локальное место неизвестно";

    public IReadOnlyList<StorageInfo> List() => DriveInfo.GetDrives()
        .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable)
        .Select(ReadDrive).OrderBy(d => d.Name).ToList();

    static StorageInfo ReadDrive(DriveInfo drive)
    {
        long? total = null, free = null, maxFile = null;
        try
        {
            if (drive.IsReady)
            {
                total = drive.TotalSize;
                free = drive.TotalFreeSpace;
                if (drive.DriveFormat is "FAT" or "FAT32") maxFile = uint.MaxValue;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new(drive.Name, drive.Name, StorageCapabilities.Quota | StorageCapabilities.LogicalSize | StorageCapabilities.LocalAllocation,
            QuotaKind.LocalVolume, total, free, MaxFileSize: maxFile);
    }

    public ScanResult Scan(StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken cancellation,
        Action<IndexedFile>? index = null, UnchangedFile? unchanged = null)
    {
        var root = new Folder(storage.Id);
        var issues = new List<ScanIssue>();
        var stack = new Stack<(Folder Folder, Folder? Parent, bool Finish)>();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var rootFiles = new List<string>();
        int completed = 0;
        int? total = null;

        Report(root.Path, immediate: true);
        Visit(root, (path, _) => rootFiles.Add(path));
        if (!cancellation.IsCancellationRequested)
        {
            total = root.Children.Count + (rootFiles.Count > 0 ? 1 : 0);
            Report(root.Path, immediate: true);
            foreach (var path in rootFiles)
            {
                if (cancellation.IsCancellationRequested) break;
                Report(path);
                ReadFile(root, path);
            }
            if (rootFiles.Count > 0 && !cancellation.IsCancellationRequested)
            {
                completed++;
                Report(root.Path, immediate: completed == total);
            }
            root.TrimFiles();
            foreach (var child in root.Children.AsEnumerable().Reverse())
                stack.Push((child, root, false));
        }
        else
        {
            foreach (var child in root.Children) child.Partial = true;
        }

        while (stack.TryPop(out var entry))
        {
            var (folder, parent, finish) = entry;
            if (!finish)
            {
                if (cancellation.IsCancellationRequested)
                {
                    folder.Partial = true;
                    continue;
                }
                stack.Push((folder, parent, true));
                Visit(folder, (path, attr) => ReadFile(folder, path, attr));
            }
            else
            {
                folder.TrimFiles();
                parent?.AddChild(folder);
                if (parent == root && !cancellation.IsCancellationRequested)
                {
                    completed++;
                    Report(folder.Path, immediate: completed == total);
                }
            }
        }
        bool cancelled = cancellation.IsCancellationRequested;
        if (cancelled) root.Partial = true;
        return new(storage, root, issues, cancelled);

        void Visit(Folder folder, Action<string, FileAttributes> file)
        {
            Report(folder.Path);
            try
            {
                if (folder != root && (File.GetAttributes(folder.Path) & FileAttributes.ReparsePoint) != 0)
                {
                    folder.Partial = true;
                    issues.Add(new(folder.Path, "Папка стала ссылкой или облачной заглушкой: пропущена"));
                    return;
                }
                foreach (var path in Directory.EnumerateFileSystemEntries(folder.Path))
                {
                    if (cancellation.IsCancellationRequested) { folder.Partial = true; break; }
                    Report(path);
                    try
                    {
                        var attr = File.GetAttributes(path);
                        if ((attr & FileAttributes.ReparsePoint) != 0)
                        {
                            folder.Partial = true;
                            issues.Add(new(path, "Ссылка, точка подключения или облачная заглушка: пропущена"));
                            continue;
                        }
                        if ((attr & FileAttributes.Directory) != 0)
                        {
                            var child = new Folder(path);
                            folder.Children.Add(child);
                            if (folder != root) stack.Push((child, folder, false));
                        }
                        else
                        {
                            file(path, attr);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { folder.Partial = true; issues.Add(new(path, e.Message)); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { folder.Partial = true; issues.Add(new(folder.Path, e.Message)); }
        }

        void ReadFile(Folder folder, string path, FileAttributes? observedAttributes = null)
        {
            try
            {
                var info = new FileInfo(path);
                var attr = observedAttributes ?? info.Attributes;
                if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                {
                    folder.Partial = true;
                    issues.Add(new(path, "Тип файла изменился или файл недоступен: пропущен"));
                    return;
                }
                long logical = info.Length;
                DateTime modified = info.LastWriteTimeUtc;
                long? allocated;
                bool reused = false;
                if ((attr & FileAttributes.Offline) != 0) allocated = null;
                else if (unchanged != null && unchanged(path, logical, modified, out allocated)) reused = true;
                else allocated = Allocation(path);
                if (allocated is null)
                {
                    folder.Partial = true;
                    if (!reused) issues.Add(new(path, UnknownAllocation));
                }
                folder.AddFile(new(path, logical, allocated));
                index?.Invoke(new(path, info.Name, logical, allocated, modified));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { folder.Partial = true; issues.Add(new(path, e.Message)); }
        }

        void Report(string path, bool immediate = false)
        {
            if (progress is null || (!immediate && timer.ElapsedMilliseconds < 150)) return;
            progress.Report(new(path, completed, total));
            timer.Restart();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        [MarshalAs(UnmanagedType.U1)] public bool DeletePending;
        [MarshalAs(UnmanagedType.U1)] public bool Directory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileStandardInfo info, uint size);

    internal static long? Allocation(string path)
    {
        using var file = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (file.IsInvalid || !GetFileInformationByHandleEx(file, 1, out var info, (uint)Marshal.SizeOf<FileStandardInfo>())) return null;
        return info.AllocationSize;
    }
}
