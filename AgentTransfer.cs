using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskMaster;

static class AgentTransfer
{
    const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x00010000;
    const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
    const uint ReparsePoint = 0x00200000, DirectoryHandle = 0x02000000;

    public static AgentFileStamp Stamp(AgentMove item)
    {
        using var source = Open(item.Source, Read, ShareRead | ShareDelete, ReparsePoint);
        return CheckSource(source, item);
    }

    public static AgentMove Execute(AgentMove item, AgentAccess access, long reserve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        AgentPlans.CheckMove(item, access, reserve);
        using var folders = new FolderLocks();
        folders.Open(Path.GetDirectoryName(item.Source)!, create: false);
        folders.Open(Path.GetDirectoryName(item.Destination)!, create: true);
        token.ThrowIfCancellationRequested();
        if (!AgentPlans.SameDrive(item)) return CopyAndRemove(item, token);

        using var source = Open(item.Source, Read | Delete, ShareRead, ReparsePoint);
        CheckSource(source, item);
        token.ThrowIfCancellationRequested();
        Rename(source, item.Destination);
        return item with { State = AgentMoveState.Moved, Result = "Перемещён." };
    }

    // Called with both parent paths pinned by Execute. Kept separate to test the verified
    // copy on one test volume without provisioning a second physical disk.
    internal static AgentMove CopyAndRemove(AgentMove item, CancellationToken token)
    {
        if (new DriveInfo(Path.GetPathRoot(item.Source)!).DriveFormat != "NTFS"
            || new DriveInfo(Path.GetPathRoot(item.Destination)!).DriveFormat != "NTFS")
            throw new IOException("Перенос между дисками доступен для томов NTFS.");

        using var original = Open(item.Source, Read, ShareRead | ShareDelete, ReparsePoint);
        var identity = CheckSource(original, item);
        string temporary = Path.Combine(Path.GetDirectoryName(item.Destination)!, $".diskmaster-{Guid.NewGuid():N}.tmp");
        bool copied = false;
        try
        {
            token.ThrowIfCancellationRequested();
            CopyProgress progress = (_, _, _, _, _, _, _, _, _) => token.IsCancellationRequested ? 1u : 0u;
            if (!CopyFileEx(Extended(item.Source), Extended(temporary), progress, IntPtr.Zero, IntPtr.Zero, 1))
            {
                int error = Marshal.GetLastWin32Error();
                // ERROR_FILE_EXISTS and ERROR_ALREADY_EXISTS mean the file is owned by someone else.
                copied = error is not (80 or 183);
                token.ThrowIfCancellationRequested();
                throw Failure("Не удалось создать копию.", error);
            }
            copied = true;
            token.ThrowIfCancellationRequested();

            using var target = Open(temporary, Read | Write | Delete, ShareRead, ReparsePoint);
            RandomAccess.FlushToDisk(target);
            if (RandomAccess.GetLength(target) != item.Size || !Hash(original, token).AsSpan().SequenceEqual(Hash(target, token)))
                throw new IOException("Копия не прошла проверку. Исходный файл сохранён.");

            // Open the exact source for removal and deny concurrent renames and writes.
            using var source = Open(item.Source, Read | Delete, ShareRead, ReparsePoint);
            var current = CheckSource(source, item);
            if (current != identity)
                throw new IOException("Исходный файл заменён во время копирования.");
            token.ThrowIfCancellationRequested();

            Rename(target, item.Destination);
            copied = false;
            if (!SetFileInformationByHandle(source, 4, [1], 1))
                return item with { State = AgentMoveState.Copied, Result = "Копия проверена. Windows сохранила исходник." };
            return item with { State = AgentMoveState.Moved, Result = "Перемещён. Копия проверена." };
        }
        finally
        {
            if (copied)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    static AgentFileStamp CheckSource(SafeFileHandle source, AgentMove item)
    {
        var attributes = File.GetAttributes(source);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Directory | FileAttributes.Offline)) != 0
            || RandomAccess.GetLength(source) != item.Size || File.GetLastWriteTimeUtc(source) != item.ModifiedUtc)
            throw new IOException("Исходный файл изменился или недоступен. Обновите индекс.");
        if (!GetFileInformationByHandle(source, out var identity)) throw Failure("Не удалось проверить исходный файл.");
        if (identity.Links != 1) throw new IOException("Файл связан с другим путём. Проверьте его вручную.");
        if (!GetFileInformationByHandleEx(source, 0, out var basic, (uint)Marshal.SizeOf<BasicFileInfo>()))
            throw Failure("Не удалось сверить состояние исходного файла.");
        var stamp = new AgentFileStamp(identity.Volume, identity.IndexHigh, identity.IndexLow, basic.ChangeTime);
        if (item.Stamp is not null && item.Stamp != stamp) throw new IOException("Исходный файл изменился после предварительного просмотра.");
        return stamp;
    }

    static byte[] Hash(SafeFileHandle file, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long offset = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = RandomAccess.Read(file, buffer, offset);
                if (read == 0) return hash.GetHashAndReset();
                hash.AppendData(buffer, 0, read);
                offset += read;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    static void Rename(SafeFileHandle handle, string path)
    {
        // FILE_RENAME_INFO, with ReplaceIfExists = FALSE and an absolute path.
        int lengthOffset = 2 * IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(uint);
        var name = Encoding.Unicode.GetBytes(Extended(path));
        var info = new byte[nameOffset + name.Length + sizeof(char)];
        BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), name.Length);
        name.CopyTo(info.AsSpan(nameOffset));
        if (!SetFileInformationByHandle(handle, 3, info, (uint)info.Length))
            throw Failure("Не удалось перенести файл по выбранному пути.");
    }

    static string Extended(string path) => @"\\?\" + path;

    static SafeFileHandle Open(string path, uint access, uint share, uint flags)
    {
        var handle = CreateFile(Extended(path), access, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw Failure("Не удалось открыть файл или папку для переноса.", error);
    }

    static IOException Failure(string message, int? error = null) =>
        new(message, new Win32Exception(error ?? Marshal.GetLastWin32Error()));

    sealed class FolderLocks : IDisposable
    {
        readonly Dictionary<string, SafeFileHandle> handles = new(StringComparer.OrdinalIgnoreCase);

        public void Open(string path, bool create)
        {
            if (handles.ContainsKey(path)) return;
            string? parent = Path.GetDirectoryName(path);
            if (parent != null)
            {
                Open(parent, create);
                if (create) Directory.CreateDirectory(path);
            }
            var handle = AgentTransfer.Open(path, 0, ShareRead | ShareWrite, ReparsePoint | DirectoryHandle);
            try
            {
                var attributes = File.GetAttributes(handle);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 || (attributes & FileAttributes.Directory) == 0)
                    throw new IOException("Путь содержит ссылку или недоступную папку.");
                var resolved = new StringBuilder(path.Length + 8);
                uint length = GetFinalPathNameByHandle(handle, resolved, (uint)resolved.Capacity, 0);
                if (length == 0 || length >= resolved.Capacity || !resolved.ToString().Equals(Extended(path), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Фактический путь папки отличается от указанного в плане.");
                handles.Add(path, handle);
            }
            catch { handle.Dispose(); throw; }
        }

        public void Dispose()
        {
            foreach (var handle in handles.Values) handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileIdentity
    {
        public uint Attributes;
        public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, ModifiedLow, ModifiedHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicFileInfo
    {
        public long Created, Accessed, Modified, ChangeTime;
        public uint Attributes;
    }

    delegate uint CopyProgress(long total, long copied, long streamSize, long streamCopied, uint stream, uint reason,
        IntPtr source, IntPtr target, IntPtr data);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "CopyFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CopyFileEx(string source, string target, CopyProgress progress, IntPtr data, IntPtr cancel, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileIdentity identity);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicFileInfo information, uint length);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] information, uint length);
}
