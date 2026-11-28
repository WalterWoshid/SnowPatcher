using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SnowPatcher.Core;
using SnowPatcher.Core.Compatibility;
using SnowPatcher.Core.Mods;
using SnowPatcher.Core.Patching;

const string pak = "preload/paks/client/initial.pak";
const string english = "[strings]/strings_english.str";
const string czech = "[strings]/strings_czech.str";
const string original = "ORIGINAL \"stock\"\n";
const string unrelatedRows = "ORIGINAL \"preexisting\"\r\n" +
    "OTHER_WITH_COMMENT \"text // inside quotes\" // trailing comment\r\n" +
    "OTHER_WITH_ESCAPE \"unknown \\q escape\"\r\n" +
    "OTHER_WITH_SEPARATOR = \"MOD_CAPTION\"\r\n" +
    "DUPLICATE \"one\"\r\nDUPLICATE \"two\"";
const string unsupported = original + "MOD_CAPTION: \"unknown syntax for the target key\"\n";
const string warning = "Cannot safely edit language key MOD_CAPTION. It appears in an unsupported row on line 2.";
var directory = Directory.CreateTempSubdirectory("snowpatcher-regression-");
try
{
    var legacy = Package("repair-transfer", "1.4.0", [Strings("english", english), Strings("czech", czech)]);
    var extraLabels = Package("extra-labels", "1.5.0", [Strings("english", english, key: "EXTRA_LABEL"), Strings("czech", czech, key: "EXTRA_LABEL")]);
    var overrideLabel = Package("update-label", "1.5.0", [Strings("english", english, before: "text // inside quotes", text: "Changed", key: "OTHER_WITH_COMMENT")]);
    var (merge, mergeGame) = Fixture("unrelated-syntax", unrelatedRows, unrelatedRows);
    var merged = await merge.CheckAsync(mergeGame, [legacy, extraLabels, overrideLabel]);
    Require(merged.CanApply && merged.Report.Mods.All(m => m.Status == "Compatible"), "Unrelated syntax must not block either language.");
    await merge.ApplyAsync(mergeGame, [legacy, extraLabels, overrideLabel]);
    const string appended = "\r\nEXTRA_LABEL\t\"Caption\"\r\nMOD_CAPTION\t\"Caption\"\r\n";
    Require(Read(mergeGame, czech) == unrelatedRows + appended, "Two mods must merge into the same Czech file.");
    Require(Read(mergeGame, english) == unrelatedRows.Replace("text // inside quotes", "Changed", StringComparison.Ordinal) + appended,
        "Required English edits must merge without changing comments, other rows or CRLF.");
    await merge.ApplyAsync(mergeGame, []);
    Require(Read(mergeGame, english) == unrelatedRows && Read(mergeGame, czech) == unrelatedRows, "Rollback must preserve the manual edits.");

    var replaceStock = Package("replace-stock-label", "1.5.0", [Strings("english", english, before: "stock", text: "Managed", key: "ORIGINAL")]);
    var (external, externalGame) = Fixture("external-translations", original);
    await external.ApplyAsync(externalGame, [legacy, replaceStock]);
    const string manual = "MANUAL_LABEL = \"Česky\" // keep this row\r\n";
    Rewrite(externalGame, english, "ORIGINAL \"Managed\" // translator comment\r\n" + manual + "MOD_CAPTION\t\"Caption\"\r\n", Encoding.Unicode);
    Require((await external.CheckAsync(externalGame, [legacy, replaceStock])).CanApply,
        "A managed archive must accept unrelated external translations.");
    await external.ApplyAsync(externalGame, [legacy, replaceStock]);
    Require(!(await external.CheckAsync(externalGame, [legacy, replaceStock])).HasPendingChanges,
        "A merged translation must be recorded even when the final English text already matches.");
    await external.ApplyAsync(externalGame, []);
    Require(Read(externalGame, english) == "ORIGINAL \"stock\" // translator comment\r\n" + manual,
        "Disabling must remove SnowPatcher's labels and keep the external edits and formatting.");
    Require(ReadRaw(externalGame, english).AsSpan().StartsWith(Encoding.Unicode.GetPreamble()), "The external UTF-16 encoding was lost.");

    await external.ApplyAsync(externalGame, [legacy]);
    Rewrite(externalGame, english, "ORIGINAL \"Manual replacement\"\r\n" + manual, Encoding.Unicode);
    await external.ApplyAsync(externalGame, [legacy]);
    Require(Read(externalGame, english).Contains("MOD_CAPTION\t\"Caption\"", StringComparison.Ordinal),
        "A replacement table that lost a managed label must get that label back.");
    Rewrite(externalGame, english, Read(externalGame, english).Replace("Caption", "Conflicting manual caption", StringComparison.Ordinal), Encoding.Unicode);
    var externalConflict = await external.CheckAsync(externalGame, [legacy]);
    Require(!externalConflict.CanApply && externalConflict.BlockReason?.Contains("Language key MOD_CAPTION", StringComparison.Ordinal) == true,
        "A conflict with an externally changed managed key must name the key.");

    var (failedTranslation, failedGame) = Fixture("unsupported", unsupported);
    var skipped = await failedTranslation.CheckAsync(failedGame, [legacy]);
    Require(skipped.CanApply && skipped.Report.Mods[0].Status == "Text warning" &&
        skipped.Report.Mods[0].Detail.Contains(warning, StringComparison.Ordinal), "Legacy Czech syntax should warn and allow apply.");
    var applied = await failedTranslation.ApplyAsync(failedGame, [legacy]);
    Require(applied.Changed && Read(failedGame, english).Contains("MOD_CAPTION", StringComparison.Ordinal) &&
        Read(failedGame, czech) == unsupported, "Apply must write English and preserve the rejected Czech member.");
    var repeat = await failedTranslation.CheckAsync(failedGame, [legacy]);
    Require(!repeat.HasPendingChanges && repeat.MatchesAppliedSelection, "A skipped translation must not cause a reapply loop.");
    await failedTranslation.ApplyAsync(failedGame, []);
    Require(Read(failedGame, english) == original && Read(failedGame, czech) == unsupported, "Disabling must restore the original.");

    var (clean, cleanGame) = Fixture("clean", original);
    var available = await clean.CheckAsync(cleanGame, [legacy]);
    Require(available.CanApply && available.Report.Mods[0].Status == "Compatible", "A supported Czech file should pass normally.");
    await clean.ApplyAsync(cleanGame, [legacy]);
    Require(Read(cleanGame, czech).Contains("MOD_CAPTION", StringComparison.Ordinal), "A supported translation must be installed.");

    var explicitOptional = Package("new-mod", "1.5.0", [Strings("english", english), Strings("czech", czech, optional: true)]);
    var (optIn, optInGame) = Fixture("opt-in", unsupported);
    Require((await optIn.CheckAsync(optInGame, [explicitOptional])).Report.Mods[0].Status == "Text warning",
        "A package using the explicit flag should warn.");

    var strict = Package("strict", "1.5.0", [Strings("english", english), Strings("czech", czech)]);
    var (required, requiredGame) = Fixture("required", unsupported);
    var blocked = await required.CheckAsync(requiredGame, [strict]);
    Require(!blocked.CanApply && blocked.Report.Mods[0].Status == "Can't apply", "A failed required edit must still block.");
    try
    {
        await required.ApplyAsync(requiredGame, [strict]);
        throw new InvalidOperationException("Apply accepted a failed required edit.");
    }
    catch (InvalidOperationException error) when (error.Message == blocked.BlockReason)
    {
        Require(Read(requiredGame, english) == original, "A blocked selection must not write the valid English edit.");
    }

    var (conflict, conflictGame) = Fixture("conflict", original);
    var requiredCzech = Package("required-czech", "1.5.0", [Strings("czech", czech, text: "Required Czech")]);
    var overlap = await conflict.CheckAsync(conflictGame, [legacy, requiredCzech]);
    Require(overlap.CanApply && overlap.Report.Mods[0].Status == "Text warning", "A required translation must take priority on the same key.");
    await conflict.ApplyAsync(conflictGame, [legacy, requiredCzech]);
    Require(Read(conflictGame, czech).Contains("Required Czech", StringComparison.Ordinal), "The required translation was overwritten.");

    var (requiredConflict, requiredConflictGame) = Fixture("required-conflict", original);
    var otherEnglish = Package("required-english", "1.5.0", [Strings("english", english, text: "Other English")]);
    Require(!(await requiredConflict.CheckAsync(requiredConflictGame, [legacy, otherEnglish])).CanApply,
        "Conflicting required edits must still block.");

    var (duplicate, duplicateGame) = Fixture("duplicate", original, "MOD_CAPTION \"one\"\r\"MOD_\\u0043APTION\" \"two\"\r");
    var duplicateCheck = await duplicate.CheckAsync(duplicateGame, [legacy]);
    Require(!duplicateCheck.CanApply && duplicateCheck.Report.Mods[0].Detail.Contains("more than one definition", StringComparison.Ordinal),
        "Quoted and escaped forms of a required key must be checked for duplicates, including with CR line endings.");

    var (invalidValue, invalidValueGame) = Fixture("invalid-value", original, "MOD_CAPTION \"unsupported \\q escape\"\n");
    var invalidValueCheck = await invalidValue.CheckAsync(invalidValueGame, [legacy]);
    Require(!invalidValueCheck.CanApply && invalidValueCheck.Report.Mods[0].Detail.Contains("MOD_CAPTION", StringComparison.Ordinal),
        "An opaque value on the required key itself must still block.");

    var dependent = Package("dependent", "1.5.0", [Strings("dependent-czech", czech, before: "Caption")], "repair-transfer");
    var (dependency, dependencyGame) = Fixture("dependency", original);
    Require(!(await dependency.CheckAsync(dependencyGame, [legacy, dependent])).CanApply,
        "A required operation must not be allowed to depend on optional output.");

    var validDependent = Package("valid-dependent", "1.5.0", [Strings("own-label", english, key: "DEPENDENT_LABEL")], "repair-transfer");
    await dependency.ApplyAsync(dependencyGame, [legacy, validDependent]);
    Rewrite(dependencyGame, english, Read(dependencyGame, english) + manual, Encoding.UTF8);
    var beforeBlockedDisable = File.ReadAllBytes(dependencyGame.InitialPakPath);
    var missingDependency = await dependency.CheckAsync(dependencyGame, [validDependent]);
    Require(!missingDependency.CanApply && missingDependency.Report.Mods[0].Status == "Required mods",
        "A safely mergeable manual edit must not bypass enabled mods' dependencies.");
    try
    {
        await dependency.ApplyAsync(dependencyGame, [validDependent]);
        throw new InvalidOperationException("Apply removed a required mod.");
    }
    catch (InvalidOperationException error) when (error.Message == missingDependency.BlockReason)
    {
        Require(File.ReadAllBytes(dependencyGame.InitialPakPath).AsSpan().SequenceEqual(beforeBlockedDisable),
            "Removing a required mod must leave the edited archive byte-for-byte intact.");
    }

    try
    {
        Package("invalid-opt-in", "1.5.0", [Strings("czech", czech, optional: true)]);
        throw new InvalidOperationException("An optional translation without English was accepted.");
    }
    catch (InvalidDataException error) when (error.Message.Contains("English", StringComparison.Ordinal)) { }

    Console.WriteLine("Translation merge and compatibility regression checks passed.");

    await ExternalEditChecks.RunAsync(directory.FullName, legacy);

    var (auto, autoGame) = Fixture("automatic-selection", original);
    var (_, otherGame) = Fixture("other-installation", original);
    await AutomaticSelectionChecks.RunAsync(directory.FullName, auto, autoGame, otherGame, legacy, extraLabels, otherEnglish, english);
}
finally
{
    directory.Delete(recursive: true);
}

(PatchInstaller Installer, GameInstallation Game) Fixture(string name, string czechText, string englishText = original)
{
    var game = new GameInstallation(Path.Combine(directory.FullName, name));
    Directory.CreateDirectory(Path.GetDirectoryName(game.InitialPakPath)!);
    using var zip = ZipFile.Open(game.InitialPakPath, ZipArchiveMode.Create);
    Write(zip, english, englishText);
    Write(zip, czech, czechText);
    return (new PatchInstaller(Path.Combine(directory.FullName, name + "-storage")), game);
}

CompatibilityInput Package(string id, string minimum, object[] operations, string? dependency = null)
{
    var path = Path.Combine(directory.FullName, id + ".zip");
    using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
    {
        Write(zip, "snowpatcher.json", JsonSerializer.Serialize(new
        {
            formatVersion = 3,
            id,
            name = id,
            version = "1.0.0",
            minSnowPatcherVersion = minimum,
            authors = new[] { id },
            game = "snowrunner",
            files = Array.Empty<object>(),
            operations,
            dependencies = dependency is null ? [] : new[] { new { id = dependency, minVersion = "1.0.0" } }
        }));
    }

    return new CompatibilityInput(Guid.NewGuid(), ModArchiveReader.Read(path));
}

object Strings(string id, string member, bool? optional = null, string text = "Caption", string? before = null, string key = "MOD_CAPTION")
{
    var operation = new Dictionary<string, object>
    {
        ["id"] = id,
        ["type"] = "strings.edit",
        ["target"] = new { file = pak, members = new[] { new { format = "zip", name = member } } },
        ["edits"] = new[] { new { key, before = before is null ? (object)new { state = "absent" } : new { state = "present", value = before }, value = text } }
    };
    if (optional is { } flag)
    {
        operation.Add("optional", flag);
    }

    return operation;
}

static void Write(ZipArchive zip, string member, string text)
{
    using var writer = new StreamWriter(zip.CreateEntry(member).Open());
    writer.Write(text);
}

static string Read(GameInstallation game, string member)
{
    using var zip = ZipFile.OpenRead(game.InitialPakPath);
    using var reader = new StreamReader(zip.GetEntry(member)!.Open());
    return reader.ReadToEnd();
}

static byte[] ReadRaw(GameInstallation game, string member)
{
    using var zip = ZipFile.OpenRead(game.InitialPakPath);
    using var input = zip.GetEntry(member)!.Open();
    using var bytes = new MemoryStream();
    input.CopyTo(bytes);
    return bytes.ToArray();
}

static void Rewrite(GameInstallation game, string member, string text, Encoding encoding)
{
    using var zip = ZipFile.Open(game.InitialPakPath, ZipArchiveMode.Update);
    zip.GetEntry(member)?.Delete();
    using var writer = new StreamWriter(zip.CreateEntry(member).Open(), encoding);
    writer.Write(text);
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
