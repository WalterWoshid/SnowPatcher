using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SnowPatcher.Core.Compatibility;

internal static partial class TextEdits
{
    public static TextPreview Strings(byte[] bytes, JsonElement operation, bool guards)
    {
        var edits = operation.GetProperty("edits").EnumerateArray().Select(edit =>
        {
            var before = edit.GetProperty("before");
            return new StringEdit(edit.GetProperty("key").GetString()!,
                before.GetProperty("state").GetString() == "absent" ? null : before.GetProperty("value").GetString(),
                edit.GetProperty("value").GetString()!);
        }).ToArray();
        return ApplyStrings(ReadStrings(bytes, edits.Select(e => e.Key).ToHashSet(StringComparer.Ordinal)), edits, guards);
    }

    private static StringTable ReadStrings(byte[] bytes, HashSet<string>? keys = null)
    {
        var encoding = TextEncoding.Read(bytes);
        if (encoding.Text.Contains('\0'))
        {
            throw new CheckFailure("unsupported", "The language file contains NUL characters. Save UTF-16 language files with a byte order mark.");
        }

        var rows = new Dictionary<string, StringRowLocation>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        var opaqueKeys = new Dictionary<string, int>(StringComparer.Ordinal);
        var offset = 0;
        var lineNumber = 0;
        string? newline = null;
        var remaining = encoding.Text.AsSpan();
        while (!remaining.IsEmpty)
        {
            var end = remaining.IndexOfAny('\r', '\n');
            var line = end < 0 ? remaining : remaining[..end];
            var width = end < 0 ? 0 : remaining[end..].StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1;
            lineNumber++;
            var trimmed = line.TrimStart();
            if (!trimmed.IsEmpty && !trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                var rowText = line.ToString();
                var match = StringRow().Match(rowText);
                var key = match.Success ? match.Groups["bare"].Success
                    ? match.Groups["bare"].Value : ReadQuotedString(match.Groups["key"].Value) : null;
                if (key is null)
                {
                    // Preserve unfamiliar rows unless they might define a key we need to edit.
                    foreach (Match token in StringKeyCandidate().Matches(rowText))
                    {
                        var candidate = token.Value[0] == '"' ? ReadQuotedString(token.Value) : token.Value;
                        if (candidate is not null && (keys is null || keys.Contains(candidate)))
                        {
                            opaqueKeys.TryAdd(candidate, lineNumber);
                        }
                    }
                }
                else if (keys is null || keys.Contains(key))
                {
                    var valueGroup = match.Groups["value"];
                    var value = ReadQuotedString(valueGroup.Value);
                    if (value is null || match.Groups["assignment"].Success)
                    {
                        opaqueKeys.TryAdd(key, lineNumber);
                    }
                    else if (!rows.TryAdd(key, new StringRowLocation(value, offset + valueGroup.Index, offset + valueGroup.Index + valueGroup.Length,
                        offset, offset + line.Length + width)))
                    {
                        duplicates.Add(key);
                    }
                }
            }

            if (end < 0)
            {
                break;
            }

            newline ??= remaining.Slice(end, width).ToString();
            offset += end + width;
            remaining = remaining[(end + width)..];
        }

        return new StringTable(encoding, newline ?? "\n", rows, duplicates, opaqueKeys);
    }

    private static TextPreview ApplyStrings(StringTable table, IEnumerable<StringEdit> edits, bool guards)
    {
        var encoding = table.Encoding;
        var changes = new List<TextChange>();
        var replacements = new List<Replacement>();
        var additions = new StringBuilder();
        foreach (var (key, before, value) in edits)
        {
            var row = table.EditableRow(key);
            if (guards && row?.Value != before)
            {
                throw new CheckFailure("changed", $"The old language value does not match for {key}.");
            }

            changes.Add(new TextChange([key], "set", before is null ? "absent" : "string:" + before, "string:" + value));
            var encoded = JsonSerializer.Serialize(value, TextJson);
            if (row is not null)
            {
                replacements.Add(new Replacement(row.Start, row.End, encoded));
            }
            else
            {
                additions.Append(key).Append('\t').Append(encoded).Append(table.Newline);
            }
        }

        if (additions.Length > 0)
        {
            if (encoding.Text.Length > 0 && encoding.Text[^1] is not ('\n' or '\r'))
            {
                additions.Insert(0, table.Newline);
            }

            replacements.Add(new Replacement(encoding.Text.Length, encoding.Text.Length, additions.ToString()));
        }

        return new TextPreview(encoding.Encode(Replace(encoding.Text, replacements)), changes);
    }

    private sealed record StringEdit(string Key, string? Before, string Value);
    private sealed record StringRowLocation(string Value, int Start, int End, int RowStart, int RowEnd);
    private sealed record StringTable(TextEncoding Encoding, string Newline, Dictionary<string, StringRowLocation> Rows,
        HashSet<string> Duplicates, Dictionary<string, int> OpaqueKeys)
    {
        public StringRowLocation? EditableRow(string key)
        {
            if (OpaqueKeys.TryGetValue(key, out var line))
            {
                throw new CheckFailure("unsupported", FormattableString.Invariant($"Cannot safely edit language key {key}. It appears in an unsupported row on line {line}."));
            }

            if (Duplicates.Contains(key))
            {
                throw new CheckFailure("unsupported", $"The language key being edited has more than one definition: {key}");
            }

            return Rows.GetValueOrDefault(key);
        }
    }

    private static string? ReadQuotedString(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex("""^\s*(?:(?<bare>[A-Za-z_0-9.,/?-]+)|(?<key>"(?:[^"\\]|\\.)*"))(?:\s*(?<assignment>[=:])\s*|\s+)(?<value>"(?:[^"\\]|\\.)*")\s*(?://.*)?$""", RegexOptions.CultureInvariant)]
    private static partial Regex StringRow();

    [GeneratedRegex("""(?:"(?:[^"\\]|\\.)*")|[A-Za-z_0-9]+""", RegexOptions.CultureInvariant)]
    private static partial Regex StringKeyCandidate();
}
