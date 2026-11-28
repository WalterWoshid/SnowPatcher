namespace SnowPatcher.Core.Compatibility;

internal static partial class TextEdits
{
    internal static byte[] MergeExternalTranslations(byte[] original, byte[] installed, byte[] current)
    {
        if (current.AsSpan().SequenceEqual(original))
        {
            return original;
        }

        if (installed.AsSpan().SequenceEqual(original))
        {
            _ = ReadStrings(current, new HashSet<string>(StringComparer.Ordinal));
            return current;
        }

        var starting = ReadStrings(original);
        var patched = ReadStrings(installed);
        var edits = patched.Rows.Select(pair =>
        {
            var row = starting.Rows.GetValueOrDefault(pair.Key);
            return (Key: pair.Key, Before: row, After: pair.Value);
        }).Where(pair => pair.Before is null ||
            !starting.Encoding.Text.AsSpan(pair.Before.Start, pair.Before.End - pair.Before.Start)
                .SequenceEqual(patched.Encoding.Text.AsSpan(pair.After.Start, pair.After.End - pair.After.Start)))
            .OrderBy(pair => pair.After.RowStart)
            .Select(pair => new StringEdit(pair.Key, pair.Before?.Value, pair.After.Value))
            .ToArray();

        // A saved whole-file replacement can contain changes that cannot be reversed by key.
        if (!ApplyStrings(starting, edits, guards: true).Bytes.AsSpan().SequenceEqual(installed))
        {
            throw new CheckFailure("unsupported", "The previous language patch cannot be separated into individual keys.");
        }

        var live = ReadStrings(current, edits.Select(e => e.Key).ToHashSet(StringComparer.Ordinal));
        var replacements = new List<Replacement>();
        foreach (var edit in edits)
        {
            var row = live.EditableRow(edit.Key);
            if (row?.Value == edit.Before)
            {
                continue;
            }

            if (row is null || row.Value != edit.Value)
            {
                throw new CheckFailure("conflict", $"Language key {edit.Key} was changed by both SnowPatcher and another mod.");
            }

            var old = starting.Rows.GetValueOrDefault(edit.Key);
            replacements.Add(old is null
                ? new Replacement(row.RowStart, row.RowEnd, "")
                : new Replacement(row.Start, row.End, Token(starting, old)));
        }

        return live.Encoding.Encode(Replace(live.Encoding.Text, replacements));
    }

    private static string Token(StringTable table, StringRowLocation row) => table.Encoding.Text[row.Start..row.End];
}
