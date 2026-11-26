using DiskMaster;

static class ManagedGroupingTests
{
    public static void Run()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "DiskMaster-managed-" + Guid.NewGuid());
        try
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] paths =
            [
                Path.Combine(profile, @".lmstudio\extensions\backends\llama.cpp-2.71.0\ggml-cuda.dll"),
                Path.Combine(profile, @".lmstudio\extensions\backends\vendor\cuda12\cublas.dll"),
                Path.Combine(local, @"Programs\LM Studio\resources\app\bundled-models\nomic\model.gguf"),
                Path.Combine(profile, @"AppData\Local\UnrealEngine\Common\Zen\Data\cas\blocks\one.ucas"),
                Path.Combine(profile, @"AppData\Local\UnrealEngine\Common\Zen\Data\cache\two.ucas"),
                Path.Combine(profile, @".rustup\toolchains\stable\bin\rustc_driver.dll"),
                Path.Combine(profile, @".rustup\toolchains\stable\lib\runtime.dll"),
                Path.Combine(profile, @".claude\plugins\plugin.json"),
                Path.Combine(profile, @".local\share\claude\versions\claude.exe"),
                Path.Combine(profile, @".local\bin\claude.exe"),
                Path.Combine(profile, @"AppData\Local\Programs\FixtureApp\resources\app\bundled-models\embed.gguf"),
                Path.Combine(profile, @"AppData\Local\NVIDIA\DXCache\8f"),
                Path.Combine(profile, @"AppData\Local\NVIDIA\DXCache\4c")
            ];
            string[] models =
            [
                @"D:\local-models\unsloth\hub\models--unsloth--Inkling\snapshots\revision\Inkling.gguf",
                @"D:\local-models\unsloth\hub\models--unsloth--Inkling\snapshots\revision\mmproj-F16.gguf",
                @"D:\VibeProjects\VoicePanel\runtime\models\nemotron.gguf",
                @"D:\VibeProjects\VoicePanel\runtime\models\piper.gguf",
                @"D:\dev\llama.cpp\models\ggml-vocab-gpt-neox.gguf",
                @"D:\dev\model-fixtures\mmproj-F16.gguf"
            ];
            var catalog = new Catalog(Path.Combine(fixture, "catalog.sqlite"));
            catalog.Scan(new IndexedFixture(paths), new("C:\\", "C:\\", StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null), null, CancellationToken.None);
            catalog.Scan(new IndexedFixture(models), new("D:\\", "D:\\", StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null), null, CancellationToken.None);
            var report = catalog.BuildCategoryReport(30);
            Check(report.Objects["apps"].Count == 3 && report.Objects["apps"].Single(item => item.Name == "LM Studio") is
                { Managed: true, Locations.Length: 2, Size: 24 },
                "LM Studio runtimes and bundled model files form one application object with both locations");
            Check(report.Objects["apps"].Any(item => item.Name == "FixtureApp" && item.Directory),
                "A bundled model remains inside its application even without an uninstall registration");
            Check(report.Objects["apps"].Any(item => item.Name == "NVIDIA data" && item.Directory && item.Size == 16),
                "Unregistered application data is grouped instead of exposing opaque component files");
            Check(report.Objects["dev"].Count == 2 && report.Objects["dev"].All(item => item.Directory), "Unreal shared storage and each Rust toolchain form folder objects");
            Check(report.Objects[AiStorage.Agents] is [{ Name: "Claude Code", Managed: true, Locations.Length: 3, Size: 24 }],
                "Claude executable and tool data form one object per source with all locations");
            Check(report.Objects[AiStorage.Models].Count == 2 && report.Objects[AiStorage.Models].All(item => item.Directory), "Hugging Face sidecars and app-owned model stores stay together");
            Check(report.Totals.Sum(item => item.Files) == paths.Length + models.Length && report.Totals.Sum(item => item.Size) == (paths.Length + models.Length) * 8,
                "Managed grouping preserves every indexed file and byte");
            Check(Verdicts.Classify(paths[0], "ggml-cuda.dll", "dev", "2000-01-01T00:00:00Z", DateTime.UtcNow).Id != "unused",
                "A package timestamp does not establish unused software");
            Check(Verdicts.Classify(@"C:\Documents\important.txt", "important.txt", "docs", "2000-01-01T00:00:00Z", DateTime.UtcNow).Id != "unused",
                "Age alone does not establish an unused personal document");
            string engine = Path.Combine(fixture, "UE_5.9");
            Directory.CreateDirectory(Path.Combine(engine, "Engine", "Build"));
            File.WriteAllText(Path.Combine(engine, "Engine", "Build", "Build.version"), "{}");
            string plugin = Directory.CreateDirectory(Path.Combine(engine, "Engine", "Plugins", "FixturePlugin")).FullName;
            var installations = new LauncherFolders([new(plugin + "\\", "Fixture plugin", "Программы")]);
            Check(installations.Find(Path.Combine(plugin, "plugin.dll")) is { Name: "Unreal Engine 5.9", Kind: "Разработка" } wholeEngine
                && wholeEngine.Path == engine + "\\", "Bundled plugins stay inside their named engine version");
            Console.WriteLine("PASS: managed software, multi-location tools, model packages and age-independent verdicts");
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    sealed class IndexedFixture(string[] paths) : IStorageSource
    {
        public IReadOnlyList<StorageInfo> List() => [];
        public ScanResult Scan(StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken cancellation,
            Action<IndexedFile>? index = null, UnchangedFile? unchanged = null)
        {
            var root = new Folder(storage.Name);
            foreach (string path in paths)
            {
                cancellation.ThrowIfCancellationRequested();
                index?.Invoke(new(path, Path.GetFileName(path), 8, 8, DateTimeOffset.Parse("2000-01-01T00:00:00Z")));
                root.AddFile(new(path, 8, 8));
            }
            return new(storage, root, [], false);
        }
    }
}
