using Tomlyn.Model;

namespace VpmListingGenerator.Configuration;

internal static class TomlExtensions
{
    public static string GetRequiredString(this TomlTable table, string key, string section)
    {
        var value = table.GetOptionalString(key, section);
        if (string.IsNullOrWhiteSpace(value))
            throw new ConfigException($"Missing required string key '{key}' in [{section}].");

        return value;
    }

    public static string? GetOptionalString(this TomlTable table, string key, string section)
    {
        if (!table.TryGetValue(key, out var raw) || raw is null)
            return null;

        if (raw is not string s)
            throw new ConfigException($"Expected string for '{key}' in [{section}], got {raw.GetType().Name}.");

        return s;
    }

    public static bool? GetOptionalBool(this TomlTable table, string key, string section)
    {
        if (!table.TryGetValue(key, out var raw) || raw is null)
            return null;

        if (raw is not bool b)
            throw new ConfigException($"Expected boolean for '{key}' in [{section}], got {raw.GetType().Name}.");

        return b;
    }

    public static int? GetOptionalInt(this TomlTable table, string key, string section)
    {
        if (!table.TryGetValue(key, out var raw) || raw is null)
            return null;

        return raw switch
        {
            long l => checked((int)l),
            int i => i,
            _ => throw new ConfigException($"Expected integer for '{key}' in [{section}], got {raw.GetType().Name}.")
        };
    }

    public static TomlTable? GetOptionalTable(this TomlTable table, string key, string section)
    {
        if (!table.TryGetValue(key, out var raw) || raw is null)
            return null;

        if (raw is not TomlTable sub)
            throw new ConfigException($"Expected table for '{key}' in [{section}], got {raw.GetType().Name}.");

        return sub;
    }

    public static IReadOnlyList<TomlTable> GetOptionalTableArray(this TomlTable table, string key, string section)
    {
        if (!table.TryGetValue(key, out var raw) || raw is null)
            return [];

        if (raw is TomlTableArray tableArray)
            return tableArray.ToList();

        if (raw is TomlArray array)
        {
            var list = new List<TomlTable>(array.Count);
            foreach (var item in array)
            {
                if (item is not TomlTable t)
                    throw new ConfigException($"Expected table element in '{key}' in [{section}], got {item?.GetType().Name ?? "null"}.");
                list.Add(t);
            }
            return list;
        }

        throw new ConfigException($"Expected array of tables for '{key}' in [{section}], got {raw.GetType().Name}.");
    }

    public static IReadOnlyDictionary<string, TomlTable> GetNamedTables(this TomlTable table, string key, string section)
    {
        var container = table.GetOptionalTable(key, section);
        if (container is null)
            return new Dictionary<string, TomlTable>(StringComparer.Ordinal);

        var result = new Dictionary<string, TomlTable>(StringComparer.Ordinal);
        foreach (var (name, value) in container)
        {
            if (value is not TomlTable sub)
                throw new ConfigException($"Expected table for [{section}.{key}.{name}], got {value?.GetType().Name ?? "null"}.");
            result[name] = sub;
        }

        return result;
    }
}
