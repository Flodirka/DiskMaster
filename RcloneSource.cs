using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DiskMaster;

sealed partial class RcloneSource(string? configPath = null, string? executablePath = null) : IStorageSource
{
    public IReadOnlyList<CloudProvider> Providers(CancellationToken token = default)
    {
        try
        {
            using var document = JsonDocument.Parse(ReadAsync(["config", "providers"], token, null).GetAwaiter().GetResult());
            return document.RootElement.EnumerateArray().Select(item =>
            {
                string name = item.GetProperty("Name").GetString()!;
                bool guided = item.TryGetProperty("Options", out var options)
                    && options.EnumerateArray().Any(option => option.TryGetProperty("Name", out var optionName)
                        && optionName.GetString() == "auth_url");
                return guided ? new CloudProvider(name, item.GetProperty("Description").GetString()!, true) : null;
            }).Where(item => item != null).Select(item => item!)
              .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or OperationCanceledException)
        { return []; }
    }
    readonly string executable = executablePath
        ?? (File.Exists(Path.Combine(AppContext.BaseDirectory, "rclone", "rclone.exe"))
            ? Path.Combine(AppContext.BaseDirectory, "rclone", "rclone.exe")
            : "rclone.exe");

    public IReadOnlyList<StorageInfo> List() => List(CancellationToken.None);

    public IReadOnlyList<StorageInfo> List(CancellationToken token)
    {
        var entries = ReadRemotes(configPath, token);
        if (configPath is null && Directory.Exists(ManagedConfigs))
            foreach (string path in Directory.EnumerateFiles(ManagedConfigs, "*.conf"))
                entries.AddRange(ReadRemotes(path, token));
        return entries.DistinctBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase).OrderBy(entry => entry.Name).ToList();
    }

    List<StorageInfo> ReadRemotes(string? config, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        string json = ReadAsync(["listremotes", "--json"], timeout.Token, config).GetAwaiter().GetResult();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(remote =>
        {
            string name = remote.GetProperty("name").GetString()!.TrimEnd(':');
            string backend = remote.GetProperty("type").GetString()!;
            return new StorageInfo("rclone:" + name, name + ":", StorageCapabilities.Quota | StorageCapabilities.LogicalSize,
                QuotaKind.CloudAccount, null, null, Backend: backend,
                State: backend == "union" ? "Общий индекс готовых подключений" : "Квота не проверена",
                MaxFileSize: backend switch
                {
                    "drive" => 5_000_000_000_000,
                    "onedrive" => 250_000_000_000,
                    "dropbox" => 350_000_000_000,
                    "yandex" => 1_000_000_000, // Common limit without assuming a paid plan.
                    "box" => 50_000_000_000,
                    "pcloud" => 2_000_000_000_000,
                    _ => null
                }, ConfigFile: config);
        }).ToList();
    }


    public StorageInfo ReadQuota(StorageInfo storage, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var document = JsonDocument.Parse(ReadAsync(["about", storage.Name, "--json"], timeout.Token, storage.ConfigFile).GetAwaiter().GetResult());
            var root = document.RootElement;
            long? total = Number(root, "total"), free = Number(root, "free"), used = Number(root, "used");
            return storage with { Total = total, Free = free, Used = used, State = free.HasValue ? "Квота получена" : "Провайдер не вернул свободную квоту" };
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is IOException or InvalidOperationException or JsonException or OperationCanceledException)
        { return storage with { State = "Не удалось проверить свободное место. Проверьте интернет и нажмите «Обновить подключения»." }; }
    }

    public ScanResult Scan(StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken cancellation,
        Action<IndexedFile>? index = null, UnchangedFile? unchanged = null)
        => ScanAsync(storage, progress, cancellation, index).GetAwaiter().GetResult();

    public async Task<IndexedFile?> ReadFileAsync(StorageInfo storage, string path, CancellationToken token)
    {
        if (path == storage.Name) throw new IOException("Путь не принадлежит выбранному подключению.");
        return (await ReadEntryAsync(storage, path, token))?.File;
    }

    public async Task<(bool Directory, IndexedFile? File)?> ReadEntryAsync(StorageInfo storage, string path, CancellationToken token)
    {
        if (!path.StartsWith(storage.Name, StringComparison.Ordinal))
            throw new IOException("Путь не принадлежит выбранному подключению.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            using var document = JsonDocument.Parse(await ReadAsync(
                ["lsjson", path, "--stat", "--hash", "--no-mimetype"], timeout.Token, storage.ConfigFile));
            var item = document.RootElement;
            if (item.ValueKind == JsonValueKind.Null) return null;
            if (item.GetProperty("IsDir").GetBoolean()) return (true, null);
            DateTimeOffset? modified = item.TryGetProperty("ModTime", out var time) && time.TryGetDateTimeOffset(out var date) && date.Year > 1 ? date : null;
            string? hashes = item.TryGetProperty("Hashes", out var values) && values.ValueKind == JsonValueKind.Object ? values.GetRawText() : null;
            return (false, new(path, item.GetProperty("Name").GetString()!, Number(item, "Size"), null, modified, hashes));
        }
        catch (RcloneFailure e) when (e.ExitCode is 3 or 4) { return null; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("Подключение не ответило вовремя."); }
    }

    async Task<ScanResult> ScanAsync(StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken token, Action<IndexedFile>? index)
    {
        var root = new Folder(storage.Name) { AllocationUnknown = true, Cloud = true };
        var folders = new Dictionary<string, Folder>(StringComparer.Ordinal) { [""] = root };
        var issues = new List<ScanIssue>();
        var timer = Stopwatch.StartNew();
        string[] arguments = ["lsjson", storage.Name, "--recursive", "--no-mimetype"];
        if (index != null) arguments = [.. arguments, "--hash"];
        using var process = Start(arguments, storage.ConfigFile);
        var drain = process.StandardError.ReadToEndAsync();
        try
        {
            progress?.Report(new(storage.Name, 0, null));
            // rclone writes one JSON object per line inside an array. A provider
            // error can stop it in the middle of the last object. Keep the items
            // already read instead of failing the whole scan.
            using var reader = new StreamReader(process.StandardOutput.BaseStream, Encoding.UTF8);
            string? line;
            while ((line = await reader.ReadLineAsync(token)) != null)
            {
                string text = line.Trim().TrimEnd(',', ']');
                if (text.Length == 0 || text is "[") continue;
                JsonDocument document;
                try { document = JsonDocument.Parse(text); }
                catch (JsonException)
                {
                    root.Partial = true;
                    break;
                }
                using (document)
                {
                    var item = document.RootElement;
                    var relative = item.GetProperty("Path").GetString()!;
                    string path = storage.Name + relative;
                    if (timer.ElapsedMilliseconds >= 300)
                    {
                        progress?.Report(new(path, 0, null));
                        timer.Restart();
                    }
                    if (item.GetProperty("IsDir").GetBoolean())
                    {
                        GetFolder(relative);
                        continue;
                    }
                    int separator = relative.LastIndexOf('/');
                    var folder = GetFolder(separator < 0 ? "" : relative[..separator]);
                    long? size = Number(item, "Size");
                    string name = item.GetProperty("Name").GetString()!;
                    DateTimeOffset? modified = item.TryGetProperty("ModTime", out var time) && time.TryGetDateTimeOffset(out var date) && date.Year > 1 ? date : null;
                    string? hashes = item.TryGetProperty("Hashes", out var values) && values.ValueKind == JsonValueKind.Object ? values.GetRawText() : null;
                    index?.Invoke(new(path, name, size, null, modified, hashes));
                    if (size is long length) folder.AddFile(new(path, length, null));
                    else
                    {
                        folder.Partial = true;
                        issues.Add(new(path, "Провайдер не вернул размер файла."));
                    }
                }
            }
            await process.WaitForExitAsync(token);
            string errors = await drain;
            if (process.ExitCode != 0)
            {
                root.Partial = true;
                issues.Add(new(storage.Name, ProviderError(errors, process.ExitCode)));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { root.Partial = true; }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        foreach (var (relative, folder) in folders.OrderByDescending(entry => entry.Key.Length))
        {
            folder.TrimFiles();
            if (relative.Length == 0) continue;
            int separator = relative.LastIndexOf('/');
            folders[separator < 0 ? "" : relative[..separator]].AddChild(folder);
        }
        return new(storage, root, issues, token.IsCancellationRequested);

        Folder GetFolder(string relative)
        {
            if (folders.TryGetValue(relative, out var existing)) return existing;
            int separator = relative.LastIndexOf('/');
            var parent = GetFolder(separator < 0 ? "" : relative[..separator]);
            var created = new Folder(storage.Name + relative) { AllocationUnknown = true, Cloud = true };
            folders.Add(relative, created);
            parent.Children.Add(created);
            return created;
        }
    }

    Process Start(string[] args, string? config)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (string argument in args) info.ArgumentList.Add(argument);
        foreach (string argument in new[] { "--retries", "1", "--contimeout", "10s", "--timeout", "45s" }) info.ArgumentList.Add(argument);
        if (config != null)
        {
            info.ArgumentList.Add("--config");
            info.ArgumentList.Add(config);
        }
        const string unavailable = "Облачные подключения недоступны. Перезапустите DiskMaster. Если ошибка повторится, переустановите приложение.";
        try { return Process.Start(info) ?? throw new IOException(unavailable); }
        catch (System.ComponentModel.Win32Exception error) { throw new IOException(unavailable, error); }
    }

    async Task<string> ReadAsync(string[] args, CancellationToken token, string? config)
    {
        using var process = Start(args, config);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            await errors;
            CheckExit(process);
            return await output;
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    static void CheckExit(Process process)
    {
        if (process.ExitCode != 0) throw new RcloneFailure(process.ExitCode);
    }

    static string ProviderError(string errors, int exitCode)
    {
        var lines = errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string reason = lines.LastOrDefault(line => line.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
            ?? lines.LastOrDefault() ?? $"Код завершения {exitCode}";
        int marker = reason.IndexOf(" ERROR ", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0) reason = reason[(marker + 7)..].TrimStart(':', ' ');
        if (reason.Length > 240) reason = reason[..240];
        return "Облако прервало чтение: " + reason;
    }

    static long? Number(JsonElement item, string property)
        => item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) && number >= 0 ? number : null;
}

sealed class RcloneFailure(int code) : IOException("Не удалось выполнить запрос к хранилищу. Проверьте интернет и повторите действие в DiskMaster.")
{
    public int ExitCode { get; } = code;
}
