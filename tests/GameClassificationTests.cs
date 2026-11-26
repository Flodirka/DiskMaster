using DiskMaster;

static class GameClassificationTests
{
    public static void Run()
    {
        string fixture = Path.Combine(Environment.CurrentDirectory, ".diskmaster-games-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try
        {
            string contents = Directory.CreateDirectory(Path.Combine(fixture, "files")).FullName;
            var roots = new List<string>();
            foreach (string account in new[] { "first-account", "different-account" })
            foreach (string layout in new[] { "Program Files", "AppData/Local/Programs" })
            {
                string installs = Path.Combine(contents, account, layout.Replace('/', Path.DirectorySeparatorChar), "renamed-vendor");
                string unity = Path.Combine(installs, "product-" + Guid.NewGuid().ToString("N"));
                Touch(unity, "UnityPlayer.dll");
                Touch(unity, "Client.exe");
                Touch(unity, "Client_Data/assets.bin");
                Touch(unity, "BattlEye/config.ini");
                string archives = Path.Combine(installs, "product-" + Guid.NewGuid().ToString("N"));
                Touch(archives, "bin64/Client.exe");
                Touch(archives, "Paz/PAD00001.PAZ");
                string blizzard = Path.Combine(installs, "product-" + Guid.NewGuid().ToString("N"));
                Touch(blizzard, ".build.info");
                Touch(blizzard, "Data/content.bin");
                roots.AddRange([unity, archives, blizzard]);

                foreach (string root in new[] { unity, archives, blizzard })
                {
                    var registered = new LauncherFolders([new(root + "\\", "Unspecified product", "Программы")]);
                    Check(registered.Find(Path.Combine(root, "payload.bin"))?.Kind == "Игры",
                        "Game contents override a generic uninstall record at an arbitrary installation root");
                    // The default-folder fallback must inspect the product root, not its vendor ancestor.
                    var noRegistration = new LauncherFolders([]);
                    Check(noRegistration.Find(Path.Combine(root, root == unity ? "Client_Data/assets.bin" : root == archives ? "Paz/PAD00001.PAZ" : "Data/content.bin"))?.Kind == "Игры",
                        "Game contents remain recognized without a Windows uninstall record");
                }
            }
            string application = Path.Combine(contents, "Program Files", "Game-looking application");
            Touch(application, "UnityPlayer.dll");
            Touch(application, "Editor.exe");
            Touch(application, "Editor_Data/assets.bin");
            string launcher = Path.Combine(contents, "Program Files", "Game launcher");
            Touch(launcher, "bin64/Updater.exe");
            Directory.CreateDirectory(Path.Combine(launcher, "Paz"));
            foreach (string root in new[] { application, launcher })
            {
                var classifier = new LauncherFolders([new(root + "\\", "Game title", "Программы")]);
                Check(classifier.Find(Path.Combine(root, "payload.bin"))?.Kind == "Программы",
                    "A game-like display name, engine runtime or launcher without game payload is not sufficient");
            }
            string source = contents + "\\";
            var catalog = new Catalog(Path.Combine(fixture, "catalog.sqlite"));
            catalog.Scan(new LocalStorageSource(), new(source, source, StorageCapabilities.LocalAllocation,
                QuotaKind.LocalVolume, null, null), null, CancellationToken.None);
            var report = catalog.BuildCategoryReport(30);
            Check(report.Objects["games"].Count == roots.Count
                && report.Objects["apps"].All(item => !roots.Any(root => AgentPaths.Within(item.Path, root))),
                "Health groups game contents separately from applications across renamed installation roots");
            Check(report.Totals.Sum(item => item.Files) == catalog.Status().Single().Files,
                "Classification retains every indexed file");
            Check(Verdicts.Classify(roots[0], "Game", "games", null, DateTime.UtcNow, managed: true).Id == "managed",
                "Managed game data is not Windows system data");
            Check(Verdicts.Classify(@"C:\Windows\System32\kernel32.dll", "kernel32.dll", "system", null, DateTime.UtcNow).Id == "system",
                "Windows system data retains its own verdict");
            Console.WriteLine("PASS: content-based game classification across accounts, renamed roots and absent registrations, with launcher false-positive checks");
        }
        finally { Directory.Delete(fixture, true); }
    }

    static void Touch(string root, string relative)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
    }

    static void Check(bool result, string message) { if (!result) throw new Exception(message); }
}
