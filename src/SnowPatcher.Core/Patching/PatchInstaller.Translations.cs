using System.IO.Compression;
using System.Text;
using SnowPatcher.Core.Compatibility;
using SnowPatcher.Core.Packages;

namespace SnowPatcher.Core.Patching;

public sealed partial class PatchInstaller
{
    private const string InitialArchive = "preload/paks/client/initial.pak";

    private static byte[]? TryMergeExternalTranslations(PatchStorage store, ManagedState state,
        Dictionary<string, byte[]?> current, Dictionary<string, string> observed, CancellationToken token)
    {
        var changed = state.Files.Where(file => observed[file.Path] != file.OutputHash && observed[file.Path] != file.BaselineHash).Take(2).ToArray();
        if (changed is not [var archive] || !archive.Path.Equals(InitialArchive, StringComparison.OrdinalIgnoreCase) ||
            current[archive.Path] is not { } live ||
            store.Blob(archive.BaselineHash) is not { } original || store.Blob(archive.OutputHash) is not { } installed)
        {
            return null;
        }

        using var originalZip = new ZipArchive(new MemoryStream(original, writable: false), ZipArchiveMode.Read);
        using var installedZip = new ZipArchive(new MemoryStream(installed, writable: false), ZipArchiveMode.Read);
        using var liveZip = new ZipArchive(new MemoryStream(live, writable: false), ZipArchiveMode.Read);
        var originalEntries = IndexEntries(originalZip);
        var installedEntries = IndexEntries(installedZip);
        var liveEntries = IndexEntries(liveZip);
        var left = new byte[64 * 1024];
        var right = new byte[left.Length];

        if (!NonLanguageFilesMatch(liveEntries, installedEntries) && !NonLanguageFilesMatch(liveEntries, originalEntries))
        {
            return null;
        }

        var changes = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        var names = liveEntries.Keys.Concat(installedEntries.Keys).Distinct(StringComparer.Ordinal).Where(OptionalTranslations.IsLanguageTableName);
        foreach (var name in names)
        {
            token.ThrowIfCancellationRequested();
            if (!originalEntries.TryGetValue(name, out var starting) ||
                !installedEntries.TryGetValue(name, out var patched) || !liveEntries.TryGetValue(name, out var edited))
            {
                return null;
            }
            if (SameEntry(patched, edited, left, right, token))
            {
                continue;
            }

            try
            {
                changes[name] = TextEdits.MergeExternalTranslations(ReadEntry(starting, token), ReadEntry(patched, token), ReadEntry(edited, token));
            }
            catch (Exception error) when (error is CheckFailure or DecoderFallbackException)
            {
                throw new CheckFailure("changed", $"{name}: {error.Message}");
            }
        }

        return changes.Count == 0 ? original : ContainerWriter.Rebuild(original, "zip", changes, token);

        bool NonLanguageFilesMatch(Dictionary<string, ZipArchiveEntry> a, Dictionary<string, ZipArchiveEntry> b)
        {
            return a.Keys.Concat(b.Keys).Distinct(StringComparer.Ordinal).Where(name => !OptionalTranslations.IsLanguageTableName(name))
                .All(name => a.TryGetValue(name, out var first) && b.TryGetValue(name, out var second) && SameEntry(first, second, left, right, token));
        }
    }

    private static Dictionary<string, ZipArchiveEntry> IndexEntries(ZipArchive zip)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!names.Add(name))
            {
                throw new InvalidDataException("The game archive contains ambiguous member names.");
            }
            entries.Add(name, entry);
        }
        return entries;
    }

    private static bool SameEntry(ZipArchiveEntry first, ZipArchiveEntry second, byte[] left, byte[] right, CancellationToken token)
    {
        if (first.Length != second.Length)
        {
            return false;
        }
        using var a = first.Open();
        using var b = second.Open();
        for (var remaining = first.Length; remaining > 0;)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(left.Length, remaining);
            a.ReadExactly(left.AsSpan(0, count));
            b.ReadExactly(right.AsSpan(0, count));
            if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count)))
            {
                return false;
            }
            remaining -= count;
        }
        return a.ReadByte() == -1 && b.ReadByte() == -1;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, CancellationToken token)
    {
        using var stream = entry.Open();
        return GameResources.ReadBounded(stream, entry.Length, token);
    }
}
