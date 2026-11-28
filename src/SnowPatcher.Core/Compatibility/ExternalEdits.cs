using System.Text;
using System.Xml;
using SnowPatcher.Core.Packages;

namespace SnowPatcher.Core.Compatibility;

internal static partial class ExternalEdits
{
    public static byte[]? Rebase(byte[]? original, byte[]? installed, byte[]? live, string target, CancellationToken token)
    {
        return RebaseResource(original, installed, live, target, target, 0, token);
    }

    private static byte[]? RebaseResource(byte[]? original, byte[]? installed, byte[]? live,
        string name, string target, int depth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Same(original, installed) || Same(original, live))
        {
            return live;
        }
        if (Same(installed, live))
        {
            return original;
        }
        if (original is null || installed is null || live is null)
        {
            throw Conflict(target);
        }

        var format = ContainerFormat(original);
        if (format is not null && format == ContainerFormat(installed) && format == ContainerFormat(live))
        {
            if (depth >= 8)
            {
                throw new CheckFailure("unsupported", $"{target}: The archive is nested too deeply to merge safely.");
            }

            return format == "zip" ? RebaseZip(original, installed, live, target, depth, token)
                : RebaseContainer(original, installed, live, format, target, depth, token);
        }

        try
        {
            if (OptionalTranslations.IsLanguageTableName(name))
            {
                return TextEdits.MergeExternalTranslations(original, installed, live);
            }
            if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                return TextEdits.MergeExternalXml(original, installed, live, token);
            }
            if (name.EndsWith(".sso", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ps", StringComparison.OrdinalIgnoreCase))
            {
                return TextEdits.MergeExternalSso(original, installed, live, token);
            }
        }
        catch (Exception error) when (error is CheckFailure or XmlException or InvalidDataException or DecoderFallbackException or System.Text.Json.JsonException)
        {
            throw new CheckFailure("conflict", $"{target}: {error.Message}");
        }

        throw Conflict(target);
    }

    private static byte[] RebaseContainer(byte[] original, byte[] installed, byte[] live, string format,
        string target, int depth, CancellationToken token)
    {
        // The writer owns the member-count field. Other header bytes have no merge rule.
        var matchingHeader = format == "cache"
            ? original.Length >= 64 && installed.Length >= 64 && original.AsSpan(0, 64).SequenceEqual(installed.AsSpan(0, 64))
            : original.Length >= 20 && installed.Length >= 20 && original.AsSpan(0, 11).SequenceEqual(installed.AsSpan(0, 11)) &&
              original.AsSpan(15, 5).SequenceEqual(installed.AsSpan(15, 5));
        if (!matchingHeader)
        {
            throw Conflict(target);
        }

        var starting = ResourceContainer.Read(original, format, token);
        var patched = ResourceContainer.Read(installed, format, token);
        var current = ResourceContainer.Read(live, format, token);
        var changes = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (var name in starting.Names.Concat(patched.Names).Distinct(StringComparer.Ordinal))
        {
            var edited = current.Get(name);
            var merged = RebaseResource(starting.Get(name), patched.Get(name), edited, name, Child(target, name), depth + 1, token);
            if (!Same(edited, merged))
            {
                changes.Add(name, merged);
            }
        }

        return changes.Count == 0 ? live : ContainerWriter.Rebuild(live, format, changes, token);
    }

    private static string? ContainerFormat(byte[] bytes) =>
        bytes.AsSpan().StartsWith("PK\x03\x04"u8) || bytes.AsSpan().StartsWith("PK\x05\x06"u8) ? "zip" :
        bytes.AsSpan().StartsWith("1SERcache_block\0"u8) ? "cache" :
        bytes.AsSpan().StartsWith("S3DB"u8) ? "sslbundle" : null;

    private static string Child(string parent, string name) => $"{parent} -> {name}";

    private static bool Same(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);

    private static CheckFailure Conflict(string target) =>
        new("conflict", $"SnowPatcher and another edit changed the same resource. The changes couldn't be separated safely: {target}.");
}
