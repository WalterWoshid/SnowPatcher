using System.Diagnostics;
using System.IO.Compression;
using SnowPatcher.App.ViewModels;
using SnowPatcher.Core;
using SnowPatcher.Core.Backups;
using SnowPatcher.Core.Compatibility;
using SnowPatcher.Core.Mods;
using SnowPatcher.Core.Patching;
using SnowPatcher.Core.Updates;

internal static class AutomaticSelectionChecks
{
    public static async Task RunAsync(string root, PatchInstaller installer, GameInstallation game, GameInstallation other,
        CompatibilityInput first, CompatibilityInput second, CompatibilityInput conflicting, string languageFile)
    {
        var libraryPath = Path.Combine(root, "automatic-library");
        using (var library = new ModLibraryStore(libraryPath))
        {
            library.Load();
            var archive = await library.ImportAsync(first.Archive.SourcePath);
            library.Save([new LibraryMod(first.LibraryId, archive.SourcePath, archive.Sha256, true,
                null, null, null, [], first.Archive.Package!.Manifest.Id)]);
        }

        var original = File.ReadAllBytes(game.InitialPakPath);
        using var runningGame = StartGameProcess(game);
        try
        {
            await using var window = CreateWindow();
            await window.InitializeLibraryAsync();
            await window.SelectGameFolderAsync(game.RootDirectory);
            await window.CheckCompatibilityAsync();
            await window.ApplyQueuedSelectionAsync();
            Require(window.StatusText == "Mods will be applied when you close SnowRunner.",
                "Mods already enabled in a 1.6.0 library must be picked up on upgrade.");
            await window.AddArchivesAsync([second.Archive.SourcePath]);
            await window.CheckCompatibilityAsync();
            await window.ApplyQueuedSelectionAsync();
            Require(!runningGame.HasExited, "The fixture game process exited early.");
            Require(window.IsGameRunning, "SnowPatcher did not detect the fixture game process.");
            Require(window.StatusText == "Mods will be applied when you close SnowRunner.",
                $"The running game must show a pending selection. Actual status: {window.StatusText}");
            Require(File.ReadAllBytes(game.InitialPakPath).SequenceEqual(original), "A queued import patched a running game.");
        }
        finally
        {
            if (!runningGame.HasExited)
            {
                runningGame.Kill();
            }
            await runningGame.WaitForExitAsync();
        }

        await using (var window = CreateWindow())
        {
            await window.InitializeLibraryAsync();
            await window.SelectGameFolderAsync(other.RootDirectory);
            await window.CheckCompatibilityAsync();
            await window.ApplyQueuedSelectionAsync();
            Require(!Contains(other, "EXTRA_LABEL"), "The queued selection was applied to another installation.");
            Require(window.StatusText.Contains("this copy of SnowRunner", StringComparison.Ordinal),
                "The status must explain that the mods weren't applied to the other installation.");

            await window.SelectGameFolderAsync(game.RootDirectory);
            await window.CheckCompatibilityAsync();
            await window.ApplyQueuedSelectionAsync();
            Require(Contains(game, "MOD_CAPTION") && Contains(game, "EXTRA_LABEL") && window.StatusText == "Mods applied.",
                "The closed game did not receive the queued selection after SnowPatcher restarted.");

            var beforeGameRepair = File.ReadAllBytes(game.InitialPakPath);
            File.WriteAllBytes(game.InitialPakPath, original);
            await window.CheckCompatibilityAsync();
            await window.ApplyQueuedSelectionAsync();
            Require(File.ReadAllBytes(game.InitialPakPath).SequenceEqual(beforeGameRepair),
                "The active selection must be reapplied after the launcher restores original game files.");

            window.AutomaticUpdatesPaused = true;
            window.Mods.Single(m => m.ToRecord().PackageId == first.Archive.Package!.Manifest.Id).IsEnabled = false;
            await window.CheckCompatibilityAsync();
            await window.ApplyQueuedSelectionAsync();
            Require(!Contains(game, "MOD_CAPTION") && Contains(game, "EXTRA_LABEL"),
                "Disabling a mod must apply even when automatic downloads are paused.");

            var originalHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original));
            var backup = (await window.GetBackupsAsync()).First(b => b.Sha256 == originalHash);
            await window.RestoreBackupAsync(backup);
        }

        await using (var window = CreateWindow())
        {
            await window.InitializeLibraryAsync();
            await window.SelectGameFolderAsync(game.RootDirectory);
            await window.CheckCompatibilityAsync();
            await window.ApplyQueuedSelectionAsync();
            Require(File.ReadAllBytes(game.InitialPakPath).SequenceEqual(original),
                "Opening SnowPatcher must preserve an explicitly restored backup.");
            Require(window.StatusText.Contains("backup restore", StringComparison.Ordinal),
                "The status must explain why auto-apply is paused after restoring a backup.");

            var beforeConflict = File.ReadAllBytes(game.InitialPakPath);
            window.Mods.Single(m => m.ToRecord().PackageId == first.Archive.Package!.Manifest.Id).IsEnabled = true;
            await window.AddArchivesAsync([conflicting.Archive.SourcePath]);
            await window.CheckCompatibilityAsync();
            await window.ApplyQueuedSelectionAsync();
            Require(window.StatusText.Contains("under Compatibility", StringComparison.Ordinal) &&
                window.Compatibility?.Mods.Any(m => m.HasBlockingIssues &&
                    m.Detail.Contains("Conflicting operation:", StringComparison.Ordinal) &&
                    m.Detail.Contains(languageFile, StringComparison.Ordinal)) == true,
                "A conflicting selection must offer a plain next step and retain the operation and file details.");
            Require(File.ReadAllBytes(game.InitialPakPath).SequenceEqual(beforeConflict), "A conflict changed the live archive.");
        }

        Console.WriteLine("Automatic selection checks passed.");

        MainWindowViewModel CreateWindow() => new(
            modio: new ModioClient(null),
            library: new ModLibraryStore(libraryPath),
            patchInstaller: installer,
            backupStore: new BackupStore(Path.Combine(root, "automatic-backups")),
            includeBundledMods: false,
            applicationUpdates: new ApplicationUpdateService(updateDirectory: Path.Combine(root, "automatic-updates")));

        bool Contains(GameInstallation installation, string key)
        {
            using var zip = ZipFile.OpenRead(installation.InitialPakPath);
            using var reader = new StreamReader(zip.GetEntry(languageFile)!.Open());
            return reader.ReadToEnd().Contains(key, StringComparison.Ordinal);
        }
    }

    private static Process StartGameProcess(GameInstallation game)
    {
        // A harmless executable in the fixture exercises the real process guard.
        var windows = OperatingSystem.IsWindows();
        var path = Path.Combine(game.RootDirectory, windows ? "SnowRunner.exe" : "SnowRunner");
        File.Copy(windows ? Path.Combine(Environment.SystemDirectory, "ping.exe") : "/bin/bash", path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        return Process.Start(new ProcessStartInfo(path, windows ? "-t 127.0.0.1" : "-c \"read -r\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = !windows,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("The fixture game process could not start.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
