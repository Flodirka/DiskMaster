using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DiskMaster;

sealed partial class WebForm : Form
{
    const string Host = "diskmaster.local";
    const string Page = "https://" + Host + "/index.html";
    const int IssuePageSize = 100;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly string AppData = AgentWorkspace.DefaultDirectory;
    static readonly string ThemeFile = Path.Combine(AppData, "theme.txt");
    readonly IStorageSource source;
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(17, 14, 22) };
    readonly Stack<Folder> navigation = new();
    readonly List<ScanIssue> issues = [];
    readonly LocalIndexRefresh localIndexRefresh = new();
    readonly System.Windows.Forms.Timer indexRefreshTimer = new() { Interval = 2500 };
    readonly CancellationTokenSource indexRefreshStop = new();
    CancellationTokenSource? scan;
    bool loading;
    bool closing;
    bool hasReport;
    bool savingReport;
    bool lightFrame;
    bool english = true;
    string status = "";

    string Ui(string en, string ru) => english ? en : ru;
    readonly Icon windowIcon = new(Path.Combine(AppContext.BaseDirectory, "ui", "diskmaster.ico"));

    public WebForm(IStorageSource source)
    {
        this.source = source;
        try { lightFrame = File.Exists(ThemeFile) && File.ReadAllText(ThemeFile) == "light"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Text = "DiskMaster";
        Icon = windowIcon;
        Width = 1140;
        Height = 780;
        MinimumSize = new Size(560, 420);
        Controls.Add(web);
        indexRefreshTimer.Tick += async (_, _) => { await WarmHealthAsync(); await RefreshLocalChangesAsync(); };
        indexRefreshTimer.Start();
        Shown += async (_, _) => await InitializeAsync();
        FormClosing += (_, e) =>
        {
            indexRefreshTimer.Stop();
            indexRefreshStop.Cancel();
            indexRead?.Cancel();
            healthRead?.Cancel();
            chatCancellation?.Cancel();
            if (scan is null && workspace is null) return;
            closing = true;
            scan?.Cancel();
            workspace?.Cancel();
            e.Cancel = true;
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyFrameTheme();
    }

    void ApplyFrameTheme()
    {
        if (SystemInformation.HighContrast) return;
        SetFrameAttribute(20, lightFrame ? 0 : 1); // DWMWA_USE_IMMERSIVE_DARK_MODE
        SetFrameAttribute(34, ColorTranslator.ToWin32(ColorTranslator.FromHtml(lightFrame ? "#d9c99a" : "#2a2432")));
        SetFrameAttribute(35, ColorTranslator.ToWin32(ColorTranslator.FromHtml(lightFrame ? "#f3e7bd" : "#19141f")));
        SetFrameAttribute(36, ColorTranslator.ToWin32(ColorTranslator.FromHtml(lightFrame ? "#23074b" : "#faf1cc")));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            indexRefreshTimer.Dispose();
            indexRefreshStop.Cancel();
            localIndexRefresh.Dispose();
            setup?.Dispose();
        }
        base.Dispose(disposing);
        if (disposing) windowIcon.Dispose();
    }

    void SetFrameAttribute(int attribute, int value) => DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int));

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    async Task InitializeAsync()
    {
        try
        {
            string installation = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppContext.BaseDirectory)))[..16];
            var profile = Path.Combine(AppData, "WebView2", installation);
            string assets = Path.Combine(AppContext.BaseDirectory, "ui");
            if (!File.Exists(Path.Combine(assets, "index.html"))) throw new IOException("Файлы интерфейса отсутствуют рядом с приложением.");
            await web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(userDataFolder: profile));
            var core = web.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping(Host, assets, CoreWebView2HostResourceAccessKind.Deny);
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Page;
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.WebMessageReceived += async (_, e) => await ReceiveAsync(e);
            core.Navigate(Page);
        }
        catch (Exception e)
        {
            if (IsDisposed) return;
            MessageBox.Show(this, "Не удалось открыть интерфейс. Проверьте установку Microsoft Edge WebView2 Runtime.\n\n" + e.Message,
                "DiskMaster", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    async Task ReceiveAsync(CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != Page) return;
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var message = document.RootElement;
            switch (message.GetProperty("type").GetString())
            {
                case "ready":
                    english = !message.TryGetProperty("language", out var language) || language.GetString() != "ru";
                    Send(new { type = "theme", value = lightFrame ? "light" : "dark" });
                    ShowProjects();
                    ShowCleanupMarks();
                    ShowAiFolders();
                    await Task.Run(archive.RecoverApplications);
                    await ShowCurrentPlanAsync();
                    if (scan is null && !loading) await RefreshAsync();
                    await RefreshIndexStatusAsync();
                    await RefreshConnectionSourcesAsync();
                    await RefreshProvidersAsync();
                    var lastScan = await Task.Run(() => archive.Latest("scan")?.Created);
                    Send(new { type = "lastScan", created = lastScan });
                    break;
                case "setLanguage":
                    english = message.GetProperty("language").GetString() != "ru";
                    break;
                case "setTheme":
                    lightFrame = message.GetProperty("value").GetString() == "light";
                    ApplyFrameTheme();
                    try { File.WriteAllText(ThemeFile, lightFrame ? "light" : "dark"); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    break;
                case "refresh":
                    if (scan is null && workspace is null && !loading)
                    {
                        await RefreshAsync();
                        await RefreshIndexStatusAsync();
                        await RefreshConnectionSourcesAsync();
                        var indexed = await Task.Run(() => catalog.Status());
                        if (indexed.Count > 0) await ScanAsync(indexed.Select(item => (string?)item.Id).ToHashSet());
                        await WorkspaceAsync(Ui("Updating plan status…", "Обновляем состояние плана…"), async token =>
                        {
                            var current = await Task.Run(archive.CurrentPlan, token);
                            if (current?.Kind == AgentPlans.Kind
                                && (await Task.Run(() => archive.Load<AgentPlan>(current.Id, current.Kind), token)).Evidence is not null)
                                await RefreshAgentPlanAsync(current.Id, token);
                        });
                    }
                    break;
                case "scan":
                    if (scan is null && workspace is null && !loading)
                    {
                        var ids = message.GetProperty("ids").EnumerateArray().Select(value => value.GetString()).ToHashSet();
                        if (ids.Count > 0) await ScanAsync(ids);
                    }
                    break;
                case "cancel":
                    if (scan is { IsCancellationRequested: false })
                    {
                        scan.Cancel();
                        ShowStatus(Ui("Stopping scan…", "Останавливаем сканирование…"));
                    }
                    break;
                case "open":
                    if (scan is null && navigation.TryPeek(out var folder)
                        && message.GetProperty("index").TryGetInt32(out int index)
                        && index >= 0 && index < folder.Children.Count)
                    {
                        navigation.Push(folder.Children[index]);
                        ShowFolder();
                    }
                    break;
                case "up":
                    if (scan is null && navigation.Count > 1)
                    {
                        navigation.Pop();
                        ShowFolder();
                    }
                    break;
                case "issues":
                    if (message.GetProperty("page").TryGetInt32(out int page) && page >= 0 && page <= issues.Count / IssuePageSize)
                        ShowIssues(page);
                    break;
                default:
                    await ReceiveWorkspaceAsync(message);
                    break;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { }
    }

    async Task<IReadOnlyList<StorageInfo>> ReadVolumesAsync()
    {
        var volumes = await Task.Run(source.List);
        localVolumes = volumes;
        Send(new { type = "volumes", volumes });
        return volumes;
    }

    async Task RefreshAsync()
    {
        loading = true;
        string previous = status;
        ShowStatus(Ui("Reading drives…", "Получаем список томов…"));
        try
        {
            var volumes = await ReadVolumesAsync();
            status = volumes.Count == 0 ? Ui("No local or removable drives found.", "Локальные и съёмные тома не найдены.")
                : hasReport ? previous : Ui("Select drives to scan.", "Выберите тома для сканирования.");
        }
        catch (Exception e) { status = Ui("Could not read the drives. ", "Не удалось получить список томов. ") + e.Message; }
        finally
        {
            loading = false;
            ShowStatus(status);
        }
    }

    async Task ScanAsync(HashSet<string?> ids, bool cloud = false, bool union = false)
    {
        using var cancellation = new CancellationTokenSource();
        scan = cancellation;
        indexRead?.Cancel();
        healthRead?.Cancel();
        var token = cancellation.Token;
        bool wantsCloud = cloud || ids.Any(id => id?.StartsWith("rclone:", StringComparison.Ordinal) == true);
        bool wantsLocal = !cloud && ids.Any(id => id?.StartsWith("rclone:", StringComparison.Ordinal) != true);
        var combined = new Folder(Ui("Scan results", "Результаты сканирования")) { Cloud = wantsCloud && !wantsLocal };
        bool started = false;
        ShowStatus(Ui("Checking available drives…", "Проверяем список томов…"));
        try
        {
            var volumes = new List<StorageInfo>();
            if (wantsLocal) volumes.AddRange(await ReadVolumesAsync());
            if (wantsCloud)
                volumes.AddRange((await Task.Run(() => rclone.List(token))).Where(volume => union ? volume.Backend == "union" : volume.Backend != "union"));
            var selected = volumes.Where(volume => ids.Contains(volume.Id)).ToList();
            if (selected.Count == 0)
            {
                status = Ui("The selected drives are no longer available. Reopen Scan to choose a drive.", "Выбранные тома больше не доступны. Обновите список и выберите том.");
                return;
            }
            if (token.IsCancellationRequested)
            {
                status = Ui("Scan canceled before it started.", "Сканирование отменено до начала обхода.");
                return;
            }

            started = true;
            navigation.Clear();
            issues.Clear();
            Send(new { type = "clearReport" });
            if (!union)
            {
                duplicateReport = null;
                Send(new { type = "clearDuplicates" });
            }
            var quotas = union ? new Dictionary<string, Task<StorageInfo>>() : selected.Where(volume => volume.QuotaKind == QuotaKind.CloudAccount)
                .ToDictionary(volume => volume.Id, volume => Task.Run(() => rclone.ReadQuota(volume, token), token));
            var bins = selected.Where(volume => volume.QuotaKind == QuotaKind.LocalVolume)
                .ToDictionary(volume => volume.Id, volume => Task.Run(() => WindowsRecycle.Usage(volume.Name), token));
            var failed = new List<string>();
            foreach (var volume in selected)
            {
                if (token.IsCancellationRequested) break;
                bool cloudActive = volume.QuotaKind == QuotaKind.CloudAccount;
                var progress = new Progress<ScanProgress>(value =>
                {
                    if (scan == cancellation && !token.IsCancellationRequested)
                        Send(new { type = "progress", volume = volume.Name, value.Path, value.Completed, value.Total, cloud = cloudActive });
                });
                try
                {
                    var result = await Task.Run(() => union ? rclone.Scan(volume, progress, token)
                        : cloudActive ? catalog.Scan(rclone, volume, progress, token)
                        : catalog.ReconcileLocal(volume, AppData, progress, token));
                    combined.Children.Add(result.Root);
                    combined.AddChild(result.Root);
                    issues.AddRange(result.Issues);
                    if (result.Cancelled) cancellation.Cancel();
                    if (!token.IsCancellationRequested && quotas.TryGetValue(volume.Id, out var quotaJob))
                    {
                        var quota = await quotaJob;
                        if (quota.Total.HasValue || quota.Free.HasValue || quota.Used.HasValue)
                        {
                            await Task.Run(() => catalog.SaveSummary("quota:" + volume.Id, "1", quota), token);
                            connectionSources = connectionSources.Where(item => item.Id != quota.Id).Append(quota)
                                .OrderBy(item => item.Name).ToList();
                            Send(new { type = "connectionSources", entries = connectionSources, fromScan = true });
                        }
                    }
                    if (!token.IsCancellationRequested && bins.TryGetValue(volume.Id, out var binJob))
                    {
                        try
                        {
                            if (await binJob.WaitAsync(TimeSpan.FromSeconds(2), token) is { } bin)
                                await Task.Run(() => catalog.SaveSummary("recycle:" + volume.Id, "1", new RecycleSnapshot(bin.Bytes, bin.Items)), token);
                        }
                        catch (TimeoutException) { }
                    }
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    // One failed source must not stop the remaining sources.
                    combined.Partial = true;
                    failed.Add(volume.Name);
                    string reason = e.Message.Length > 160 ? e.Message[..160] : e.Message;
                    issues.Add(new(volume.Name, Ui("Could not read source. ", "Не удалось прочитать источник. ") + reason));
                }
            }
            combined.Partial |= token.IsCancellationRequested || selected.Count < ids.Count;
            status = token.IsCancellationRequested ? Ui("Scan stopped. Results are partial.", "Сканирование остановлено. Результат частичный.")
                : combined.Partial ? Ui("Scan complete. Results are partial.", "Сканирование завершено. Результат частичный.") : Ui("Scan complete.", "Сканирование завершено.");
            if (failed.Count > 0) status += Ui(" Unreadable: ", " Не прочитано: ") + string.Join(", ", failed) + ".";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            combined.Partial = true;
            status = Ui("Scan stopped. Results are partial.", "Сканирование остановлено. Результат частичный.");
        }
        catch (Exception e)
        {
            combined.Partial = true;
            status = Ui("Scan failed. ", "Ошибка сканирования. ") + e.Message;
        }
        finally
        {
            if (started)
            {
                string title = combined.Children.Count > 0
                    ? string.Join(", ", combined.Children.Select(item => item.Path)) : Ui("Scan report", "Отчёт сканирования");
                string outcome = combined.Partial ? Ui("Partial", "Частичный") : Ui("Complete", "Завершён");
                try
                {
                    string scanStatus = status;
                    savingReport = true;
                    if (!closing) ShowStatus(Ui("Saving the report…", "Сохраняем отчёт…"));
                    var created = await Task.Run(() =>
                    {
                        long id = archive.Save("scan", title, outcome, SavedScan.Capture(combined, issues, scanStatus));
                        return archive.Find(id)?.Created;
                    });
                    if (!closing) Send(new { type = "lastScan", created });
                    status = scanStatus;
                }
                catch (Exception e) { status = Ui("Could not save report. ", "Не удалось сохранить отчёт. ") + e.Message; }
                finally { savingReport = false; }
            }
            scan = null;
            if (closing) Close();
            else
            {
                if (started)
                {
                    hasReport = true;
                    navigation.Push(combined);
                    ShowFolder();
                    ShowIssues(0);
                }
                if (!union) await RefreshIndexStatusAsync();
                ShowStatus(status);
            }
        }
    }

    void ShowStatus(string text)
    {
        status = text;
        Send(new { type = "status", text, scanning = scan != null, stopping = scan?.IsCancellationRequested == true, saving = savingReport, loading });
    }

    void ShowFolder() => Send(FolderReport(navigation, status));

    static object FolderReport(Stack<Folder> folders, string reportStatus)
    {
        var folder = folders.Peek();
        return new
        {
            type = "scanReport", status = reportStatus,
            folder.Path, folder.Logical, folder.Allocated, folder.Partial, folder.AllocationUnknown, folder.Cloud,
            canGoUp = folders.Count > 1,
            folders = folder.Children.Select((child, index) =>
                new { index, child.Path, child.Logical, child.Allocated, child.Partial, child.AllocationUnknown, child.Cloud }),
            files = folder.LargestFiles
        };
    }

    void ShowIssues(int page) => Send(IssueReport(issues, page));

    static object IssueReport(List<ScanIssue> issues, int page) => new
    {
        type = "issues", page, total = issues.Count,
        unknownAllocation = issues.Count(issue => issue.Reason == LocalStorageSource.UnknownAllocation),
        items = issues.Skip(page * IssuePageSize).Take(IssuePageSize)
    };

    void Send(object message)
    {
        if (!IsDisposed && web.Source?.AbsoluteUri == Page)
            web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }
}
