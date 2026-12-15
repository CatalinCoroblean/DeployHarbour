using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace Win32Packager.Core.Sources;

/// <summary>
/// WinGet manifests as plain case-insensitive dictionaries, lists and strings. Typed models would break on
/// every new manifest schema field; this reads whatever the schema version is and ignores what it does not need.
/// </summary>
public sealed class YamlMap : Dictionary<string, object?>
{
    public YamlMap() : base(StringComparer.OrdinalIgnoreCase) { }

    public YamlMap(IDictionary<string, object?> source) : base(source, StringComparer.OrdinalIgnoreCase) { }

    public string? Str(string key) => TryGetValue(key, out var value) && value is string s && s.Length > 0 ? s : null;

    public YamlMap? Map(string key) => TryGetValue(key, out var value) ? value as YamlMap : null;

    public IReadOnlyList<object?> List(string key) => TryGetValue(key, out var value) && value is List<object?> list ? list : [];

    public IEnumerable<YamlMap> Maps(string key) => List(key).OfType<YamlMap>();

    public IEnumerable<string> Strings(string key) => List(key).OfType<string>().Where(s => s.Length > 0);

    public static YamlMap Parse(string yaml)
    {
        var stream = new YamlStream();
        using (var reader = new StringReader(yaml)) stream.Load(reader);
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new FormatException("The manifest is not a YAML mapping.");
        return (YamlMap)Convert(root)!;
    }

    private static object? Convert(YamlNode node) => node switch
    {
        YamlMappingNode mapping => ConvertMap(mapping),
        YamlSequenceNode sequence => sequence.Children.Select(Convert).ToList(),
        YamlScalarNode scalar => scalar.Value is null or "~" or "null" && scalar.Style == YamlDotNet.Core.ScalarStyle.Plain ? null : scalar.Value,
        _ => null,
    };

    private static YamlMap ConvertMap(YamlMappingNode mapping)
    {
        var map = new YamlMap();
        foreach (var (key, value) in mapping.Children)
        {
            if (key is YamlScalarNode { Value: { } name }) map[name] = Convert(value);
        }
        return map;
    }

    public static int? Int(object? value)
        => value is string s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;
}
