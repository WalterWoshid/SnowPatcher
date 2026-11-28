using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SnowPatcher.Core;
using SnowPatcher.Core.Backups;
using SnowPatcher.Core.Compatibility;
using SnowPatcher.Core.Mods;
using SnowPatcher.Core.Patching;

internal static class ExternalEditChecks
{
    private const string Initial = "preload/paks/client/initial.pak";
    private const string Xml = "truck.xml";
    private const string RootXml = "standalone.xml";
    private const string Nested = "config.zip";
    private const string Settings = "settings.sso";
    private const string Removed = "mod-removed.txt";
    private const string Added = "mod-added.txt";
    private const string Independent = "independent.xml";
    private const string Deleted = "manual-delete.txt";
    private const string English = "[strings]/strings_english.str";
    private static readonly string[] Authors = ["SnowPatcher"];

    public static async Task RunAsync(string root, CompatibilityInput labels)
    {
        var game = new GameInstallation(Path.Combine(root, "external-edits"));
        var statePath = Path.Combine(root, "external-state");
        var installer = new PatchInstaller(statePath);
        var originalXml = "<truck Owned=\"stock\" Removed=\"keep\" Manual=\"old\" />";
        Directory.CreateDirectory(Path.GetDirectoryName(game.InitialPakPath)!);
        File.WriteAllText(Path.Combine(game.RootDirectory, RootXml), originalXml);
        File.WriteAllBytes(game.InitialPakPath, Archive(
            (English, Bytes("ORIGINAL \"stock\"\n")), ("[strings]/strings_czech.str", Bytes("ORIGINAL \"stock\"\n")),
            (Xml, Bytes(originalXml)), (Nested, Archive((Settings, Bytes("Truck = { Owned = 1\n Manual = 3 }")), ("other.txt", Bytes("base")))),
            (Removed, Bytes("restore me")), (Independent, Bytes("<truck Speed=\"1\" />")), (Deleted, Bytes("delete me"))));
        var owned = Package(root);

        var initial = await installer.CheckAsync(game, [owned, labels]);
        Require(initial.CanApply, string.Join("\n", initial.Report.Mods.Select(m => m.Detail)));
        await installer.ApplyAsync(game, [owned, labels]);
        Require(Read(game, Xml).Contains("Owned=\"mod\"", StringComparison.Ordinal), "The XML patch wasn't installed.");
        Require(Text(Member(Member(File.ReadAllBytes(game.InitialPakPath), Nested)!, Settings)!).Contains("Owned = 2", StringComparison.Ordinal), "The nested patch wasn't installed.");
        Require(Member(File.ReadAllBytes(game.InitialPakPath), Removed) is null && Read(game, Added) == "owned", "The archive additions and removals weren't installed.");

        var rootXmlPath = Path.Combine(game.RootDirectory, RootXml);
        File.WriteAllText(rootXmlPath, "<truck Owned=\"mod\" Removed=\"keep\" Manual=\"user\" />");
        var liveXml = "<truck Owned=\"mod\" Added=\"mod\" Manual=\"user\"><ManualChild /></truck>";
        EditArchive(game.InitialPakPath, (Xml, Bytes(liveXml.Replace("Owned=\"mod\"", "Owned=\"clash\"", StringComparison.Ordinal))),
            (Nested, Archive((Settings, Bytes("Truck = { Owned = 2\n Manual = 9 // a manual comment\n New = True }")),
                ("other.txt", Bytes("changed")), ("extra.txt", Bytes("nested manual addition")))),
            (Independent, Bytes("<truck Speed=\"3\" />")), (Deleted, null), ("manual-add.txt", Bytes("user added")));

        var blockedBytes = File.ReadAllBytes(game.InitialPakPath);
        var blocked = await installer.CheckAsync(game, [labels]);
        Require(!blocked.CanApply && blocked.InstallationBlocked &&
            blocked.BlockReason?.Contains("truck/@Owned", StringComparison.Ordinal) == true,
            "A same-attribute conflict must name the file and field.");
        try
        {
            await installer.ApplyAsync(game, [labels]);
            throw new InvalidOperationException("A conflicting disable was accepted.");
        }
        catch (InvalidOperationException error) when (error.Message == blocked.BlockReason) { }
        Require(File.ReadAllBytes(game.InitialPakPath).AsSpan().SequenceEqual(blockedBytes) &&
            File.ReadAllText(rootXmlPath).Contains("Owned=\"mod\"", StringComparison.Ordinal),
            "A conflict must leave every managed game file unchanged.");

        EditArchive(game.InitialPakPath, (Xml, Bytes(liveXml)), (Added, Bytes("manual override of owned file")));
        var opaque = await installer.CheckAsync(game, [labels]);
        Require(!opaque.CanApply && opaque.BlockReason?.Contains(Added, StringComparison.Ordinal) == true,
            "A manual edit to a mod-owned opaque entry must block removal of that entry.");

        var renamed = Added.ToUpperInvariant();
        EditArchive(game.InitialPakPath, (Added, null), (renamed, Bytes("owned")));
        var alias = await installer.CheckAsync(game, [labels]);
        Require(!alias.CanApply && alias.BlockReason?.Contains(Added, StringComparison.Ordinal) == true,
            "A case-only rename must not silently keep a mod-owned entry when disabling the mod.");
        EditArchive(game.InitialPakPath, (renamed, null), (Added, Bytes("owned")));

        var beforeDisable = File.ReadAllBytes(game.InitialPakPath);
        var check = await installer.CheckAsync(game, [labels]);
        Require(check.CanApply, check.BlockReason ?? "Independent edits blocked the disable.");
        await installer.ApplyAsync(game, [labels]);
        var backupStore = new BackupStore(Path.Combine(statePath, "Backups"));
        var backup = (await backupStore.ListAsync(game)).First(b => b.Sha256 == Convert.ToHexString(SHA256.HashData(beforeDisable)));
        Require(backup.Reason == "Before apply", "The edited archive must be backed up automatically before disabling the mod.");

        var reverted = Read(game, Xml);
        Require(reverted.Contains("Owned=\"stock\"", StringComparison.Ordinal) && reverted.Contains("Removed=\"keep\"", StringComparison.Ordinal) &&
            reverted.Contains("Manual=\"user\"", StringComparison.Ordinal) && reverted.Contains("<ManualChild />", StringComparison.Ordinal) &&
            !reverted.Contains("Added=", StringComparison.Ordinal), "The XML inverse must preserve independent edits, including manual XML structure.");
        Require(File.ReadAllText(rootXmlPath) == "<truck Owned=\"stock\" Removed=\"keep\" Manual=\"user\" />", "The standalone XML file didn't merge.");
        var current = File.ReadAllBytes(game.InitialPakPath);
        var nested = Member(current, Nested)!;
        var settings = Text(Member(nested, Settings)!);
        Require(settings.Contains("Owned = 1", StringComparison.Ordinal) && settings.Contains("Manual = 9 // a manual comment", StringComparison.Ordinal) &&
            settings.Contains("New = True", StringComparison.Ordinal) && Text(Member(nested, "other.txt")!) == "changed" &&
            Text(Member(nested, "extra.txt")!) == "nested manual addition", "Nested archive entries and SSO properties didn't survive.");
        Require(Read(game, Independent) == "<truck Speed=\"3\" />" && Read(game, Removed) == "restore me" &&
            Member(current, Added) is null && Member(current, Deleted) is null && Read(game, "manual-add.txt") == "user added", "Archive entry additions and removals didn't merge.");
        Require(Read(game, English).Contains("MOD_CAPTION", StringComparison.Ordinal), "The other enabled mod was removed.");
        Require(!(await installer.CheckAsync(game, [labels])).HasPendingChanges, "The merged selection must be stable on a repeat check.");
        await installer.ApplyAsync(game, []);
        Require(!Read(game, English).Contains("MOD_CAPTION", StringComparison.Ordinal) && Read(game, "manual-add.txt") == "user added",
            "Disabling all mods must keep the external entries and remove the remaining mod.");
        await installer.ApplyAsync(game, [owned, labels]);
        Require(Read(game, Independent) == "<truck Speed=\"3\" />" && Read(game, Xml).Contains("Owned=\"mod\"", StringComparison.Ordinal),
            "The updated baseline must support re-enabling both mods.");
        Console.WriteLine("External archive and field edit checks passed.");
    }

    private static CompatibilityInput Package(string root)
    {
        const string payload = "payloads/added.txt";
        var ops = new object[]
        {
            new
            {
                id = "xml", type = "xml.edit", target = new { file = Initial, members = new[] { new { format = "zip", name = Xml } } },
                edits = new object[]
                {
                    Attribute("Owned", "stock", "mod"),
                    new { path = new[] { "truck" }, attribute = "Removed", action = "remove", before = new { state = "present", value = "keep" } },
                    new { path = new[] { "truck" }, attribute = "Added", action = "set", before = new { state = "absent" }, value = "mod" }
                }
            },
            new
            {
                id = "root-xml", type = "xml.edit", target = new { file = RootXml, members = Array.Empty<object>() },
                edits = new[] { Attribute("Owned", "stock", "mod") }
            },
            new
            {
                id = "nested-sso", type = "sso.edit",
                target = new { file = Initial, members = new[] { new { format = "zip", name = Nested }, new { format = "zip", name = Settings } } },
                edits = new[] { new { path = new[] { "Truck", "Owned" }, action = "set", before = new { state = "present", value = new { json = 1 } }, value = new { json = 2 } } }
            },
            new { id = "remove-entry", type = "resource.remove", target = new { file = Initial, members = new[] { new { format = "zip", name = Removed } } },
                beforeSha256 = Convert.ToHexStringLower(SHA256.HashData(Bytes("restore me"))) },
            new { id = "add-entry", type = "resource.add", target = new { file = Initial, members = new[] { new { format = "zip", name = Added } } }, payload }
        };
        var binary = Bytes("owned");
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            formatVersion = 3,
            id = "external-edit-fixture",
            name = "External edit fixture",
            version = "1.0.0",
            minSnowPatcherVersion = "1.3.0",
            authors = Authors,
            game = "snowrunner",
            files = new[] { new { path = payload, sha256 = Convert.ToHexStringLower(SHA256.HashData(binary)), size = binary.Length } },
            operations = ops
        });
        var path = Path.Combine(root, "external-edit-fixture.zip");
        File.WriteAllBytes(path, Archive(("snowpatcher.json", manifest), (payload, binary)));
        return new CompatibilityInput(Guid.NewGuid(), ModArchiveReader.Read(path));

        static object Attribute(string attribute, string original, string value) =>
            new { path = new[] { "truck" }, attribute, action = "set", before = new { state = "present", value = original }, value };
    }

    private static byte[] Archive(params (string Name, byte[] Bytes)[] files)
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in files)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }
        return data.ToArray();
    }

    private static void EditArchive(string path, params (string Name, byte[]? Bytes)[] files)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        foreach (var (name, bytes) in files)
        {
            zip.GetEntry(name)?.Delete();
            if (bytes is not null)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }
    }

    private static byte[]? Member(byte[] archive, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
        using var stream = zip.GetEntry(name)?.Open();
        if (stream is null)
        {
            return null;
        }
        using var contents = new MemoryStream();
        stream.CopyTo(contents);
        return contents.ToArray();
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);
    private static string Read(GameInstallation game, string member) => Text(Member(File.ReadAllBytes(game.InitialPakPath), member)!);

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
