using System.Globalization;

namespace RetroDownfall.Arcanum.Metamagic;

internal sealed class CliOptions
{
    private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);

    internal CliOptions(params string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];

            Wire.Require(key.StartsWith("--", StringComparison.Ordinal) && key.Length > 2, "option");

            string value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "";

            Wire.Require(_items.TryAdd(key[2..], value), "duplicateOption");
        }
    }

    internal string? Get(string key) => _items.GetValueOrDefault(key);

    internal bool Has(string key) => _items.ContainsKey(key);

    internal string Required(string key) => Get(key) is { Length: > 0 } v ? v : throw new InvalidDataException("missing --" + key);

    internal int Int(string key, int fallback) => Has(key) ? int.Parse(Required(key), NumberStyles.None, CultureInfo.InvariantCulture) : fallback;

    internal CliOptions With(string key, string value)
    {
        var copy = new CliOptions();

        foreach (var item in _items) copy._items.Add(item.Key, item.Value);

        copy._items[key] = value;

        return copy;
    }

    internal void Allow(params string[] names) => Wire.Require(_items.Keys.All(names.Contains), "unknownOption");
}
