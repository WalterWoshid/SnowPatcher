namespace SnowPatcher.Core.Compatibility;

internal static partial class TextEdits
{
    internal static byte[] MergeExternalSso(byte[] original, byte[] installed, byte[] current, CancellationToken token)
    {
        var starting = TextEncoding.Read(original);
        var patched = TextEncoding.Read(installed);
        var live = TextEncoding.Read(current);
        var before = new SsoParser(starting.Text).Document();
        var after = new SsoParser(patched.Text).Document();
        var edited = new SsoParser(live.Text).Document();
        var replacements = new List<Replacement>();
        MergeObject(before, after, edited, "");
        var output = Replace(live.Text, replacements);
        _ = new SsoParser(output).Document();
        return live.Encode(output);

        void MergeObject(Node originalObject, Node installedObject, Node liveObject, string path)
        {
            foreach (var name in originalObject.Properties.Keys.Concat(installedObject.Properties.Keys).Distinct(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var oldProperty = originalObject.Properties.GetValueOrDefault(name);
                var oldValue = oldProperty?.Value;
                var installedValue = installedObject.Properties.GetValueOrDefault(name)?.Value;
                if (SameSsoValue(oldValue, installedValue))
                {
                    continue;
                }

                var liveProperty = liveObject.Properties.GetValueOrDefault(name);
                var liveValue = liveProperty?.Value;
                var propertyPath = path.Length == 0 ? name : path + "/" + name;
                if (oldValue?.Kind == "object" && installedValue?.Kind == "object" && liveValue?.Kind == "object")
                {
                    MergeObject(oldValue, installedValue, liveValue, propertyPath);
                    continue;
                }
                if (SameSsoValue(oldValue, liveValue))
                {
                    continue;
                }
                if (!SameSsoValue(installedValue, liveValue))
                {
                    throw new CheckFailure("conflict", $"SnowPatcher and another edit changed the same SSO property: {propertyPath}.");
                }

                if (oldValue is null)
                {
                    replacements.Add(RemoveSsoProperty(live.Text, liveProperty!));
                }
                else if (liveValue is null)
                {
                    replacements.Add(new(liveObject.Close, liveObject.Close, "\n" + starting.Text[oldProperty!.Start..oldValue.End] + "\n"));
                }
                else
                {
                    replacements.Add(new(liveValue.Start, liveValue.End, starting.Text[oldValue.Start..oldValue.End]));
                }
            }
        }
    }

    private static bool SameSsoValue(Node? left, Node? right)
    {
        if (left is null || right is null)
        {
            return left == right;
        }
        if (left.Kind != right.Kind || left.Scalar != right.Scalar)
        {
            return false;
        }
        return left.Kind switch
        {
            "object" => left.Properties.Count == right.Properties.Count && left.Properties.All(p =>
                right.Properties.TryGetValue(p.Key, out var value) && SameSsoValue(p.Value.Value, value.Value)),
            "array" => left.Items.Count == right.Items.Count && left.Items.Zip(right.Items).All(pair => SameSsoValue(pair.First, pair.Second)),
            _ => true
        };
    }
}
