namespace SnowPatcher.Core.Compatibility;

internal static partial class TextEdits
{
    internal static byte[] MergeExternalXml(byte[] original, byte[] installed, byte[] current, CancellationToken token)
    {
        var starting = TextEncoding.Read(original);
        var patched = TextEncoding.Read(installed);
        var live = TextEncoding.Read(current);
        var before = NativeXml.Read(starting.Text, token);
        var after = NativeXml.Read(patched.Text, token);
        var edited = NativeXml.Read(live.Text, token);
        if (WithoutAttributes(starting.Text, before) != WithoutAttributes(patched.Text, after))
        {
            throw new CheckFailure("conflict", "SnowPatcher changed XML structure or text as well as attributes. The changes couldn't be separated safely.");
        }

        var replacements = new List<Replacement>();
        foreach (var (left, right) in before.Zip(after))
        {
            var names = left.Attributes.Select(a => a.Name).Concat(right.Attributes.Select(a => a.Name)).Distinct(StringComparer.Ordinal);
            foreach (var name in names)
            {
                token.ThrowIfCancellationRequested();
                var old = left.Attributes.Where(a => a.Name == name).ToArray();
                var applied = right.Attributes.Where(a => a.Name == name).ToArray();
                if (old.Select(a => starting.Text[a.Start..a.End]).SequenceEqual(applied.Select(a => patched.Text[a.Start..a.End])))
                {
                    continue;
                }

                var (_, originalAttribute) = ResolveXmlAttribute(before, left.Path, name);
                var (_, installedAttribute) = ResolveXmlAttribute(after, right.Path, name);
                var (element, currentAttribute) = ResolveXmlAttribute(edited, left.Path, name);
                var originalValue = AttributeValue(starting, originalAttribute);
                var installedValue = AttributeValue(patched, installedAttribute);
                var liveValue = AttributeValue(live, currentAttribute);
                if (originalValue == installedValue || liveValue == originalValue)
                {
                    continue;
                }
                if (liveValue != installedValue)
                {
                    throw new CheckFailure("conflict", $"SnowPatcher and another edit changed the same XML attribute: {string.Join('/', left.Path)}/@{name}.");
                }

                if (originalAttribute is null)
                {
                    replacements.Add(new(currentAttribute!.Start, currentAttribute.End, ""));
                }
                else if (currentAttribute is null)
                {
                    replacements.Add(new(element.NameEnd, element.NameEnd, " " + starting.Text[originalAttribute.Start..originalAttribute.End]));
                }
                else
                {
                    replacements.Add(new(currentAttribute.ValueStart, currentAttribute.ValueEnd, NativeXml.Escape(originalValue!)));
                }
            }
        }

        var output = Replace(live.Text, replacements);
        _ = NativeXml.Read(output, token);
        return live.Encode(output);
    }

    private static string? AttributeValue(TextEncoding source, NativeXmlAttribute? attribute) =>
        attribute is null ? null : NativeXml.Value(source.Text, attribute);

    private static string WithoutAttributes(string text, IReadOnlyList<NativeXmlElement> elements)
    {
        return Replace(text, elements.Select(element =>
        {
            var end = element.Attributes.Count == 0 ? element.NameEnd : element.Attributes[^1].End;
            while (end < text.Length && char.IsWhiteSpace(text[end]))
            {
                end++;
            }
            return new Replacement(element.NameEnd, end, "");
        }));
    }
}
