using System.IO.Compression;
using SnowPatcher.Core.Packages;

namespace SnowPatcher.Core.Compatibility;

internal static partial class ExternalEdits
{
    private static byte[] RebaseZip(byte[] original, byte[] installed, byte[] live, string target, int depth, CancellationToken token)
    {
        using var originalZip = new ZipArchive(new MemoryStream(original, writable: false), ZipArchiveMode.Read);
        using var installedZip = new ZipArchive(new MemoryStream(installed, writable: false), ZipArchiveMode.Read);
        using var liveZip = new ZipArchive(new MemoryStream(live, writable: false), ZipArchiveMode.Read);
        var starting = IndexEntries(originalZip, token);
        var patched = IndexEntries(installedZip, token);
        var current = IndexEntries(liveZip, token);
        var changes = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        var left = new byte[64 * 1024];
        var right = new byte[left.Length];

        foreach (var (name, before) in starting)
        {
            RebaseEntry(name, before, patched.GetValueOrDefault(name));
        }
        foreach (var (name, after) in patched.Where(pair => !starting.ContainsKey(pair.Key)))
        {
            RebaseEntry(name, null, after);
        }

        return changes.Count == 0 ? live : ContainerWriter.Rebuild(live, "zip", changes, token);

        void RebaseEntry(string name, ZipArchiveEntry? before, ZipArchiveEntry? after)
        {
            token.ThrowIfCancellationRequested();
            if (SameEntry(before, after, left, right, token))
            {
                return;
            }

            var edited = current.GetValueOrDefault(name);
            if (edited is not null && MemberName(edited) != name)
            {
                throw Conflict(Child(target, name));
            }
            if (SameEntry(before, edited, left, right, token))
            {
                return;
            }
            if (SameEntry(after, edited, left, right, token))
            {
                changes.Add(name, ReadEntry(before, token));
                return;
            }

            var liveBytes = ReadEntry(edited, token);
            var merged = RebaseResource(ReadEntry(before, token), ReadEntry(after, token), liveBytes, name, Child(target, name), depth + 1, token);
            if (!Same(liveBytes, merged))
            {
                changes.Add(name, merged);
            }
        }
    }

    private static Dictionary<string, ZipArchiveEntry> IndexEntries(ZipArchive zip, CancellationToken token)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = MemberName(entry);
            PackagePath.Validate(name.TrimEnd('/'));
            if (name.EndsWith('/'))
            {
                continue;
            }
            if (!entries.TryAdd(name, entry))
            {
                throw new InvalidDataException("The game archive contains ambiguous member names.");
            }
        }
        return entries;
    }

    private static string MemberName(ZipArchiveEntry entry) => entry.FullName.Replace('\\', '/');

    private static bool SameEntry(ZipArchiveEntry? first, ZipArchiveEntry? second, byte[] left, byte[] right, CancellationToken token)
    {
        if (first is null || second is null)
        {
            return first == second;
        }
        if (first.Length != second.Length || first.Crc32 != second.Crc32)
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

    private static byte[]? ReadEntry(ZipArchiveEntry? entry, CancellationToken token)
    {
        if (entry is null)
        {
            return null;
        }
        using var stream = entry.Open();
        return GameResources.ReadBounded(stream, entry.Length, token);
    }
}
