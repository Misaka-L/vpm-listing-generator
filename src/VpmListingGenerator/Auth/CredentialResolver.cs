using Tomlyn.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;

namespace VpmListingGenerator.Auth;

/// <summary>
/// Named credential registry with lazy singleton instantiation, cycle detection,
/// and static capability validation.
/// </summary>
public sealed class CredentialResolver : ICredentialResolver, IDisposable
{
    private readonly IReadOnlyDictionary<string, ICredentialFactory> _factories;
    private readonly IReadOnlyDictionary<string, TomlTable> _rawConfigs;
    private readonly IReadOnlyDictionary<string, string> _defaultAuthByComponent;
    private readonly Func<string, string?> _getEnv;

    private readonly Dictionary<string, ICredential> _instances = new(StringComparer.Ordinal);
    private readonly HashSet<string> _creating = new(StringComparer.Ordinal);

    public CredentialResolver(
        IEnumerable<ICredentialFactory> factories,
        IReadOnlyDictionary<string, TomlTable> rawConfigs,
        IReadOnlyDictionary<string, string> defaultAuthByComponent,
        Func<string, string?>? getEnv = null)
    {
        var map = new Dictionary<string, ICredentialFactory>(StringComparer.OrdinalIgnoreCase);
        foreach (var factory in factories)
        {
            map[factory.Type] = factory;
        }

        _factories = map;
        _rawConfigs = rawConfigs;
        _defaultAuthByComponent = defaultAuthByComponent;
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
    }

    public string? GetEnvironmentVariable(string name) => _getEnv(name);

    public TCapability? Resolve<TCapability>(string? authName, string componentType)
        where TCapability : class, ICredential
    {
        if (string.Equals(authName, "none", StringComparison.OrdinalIgnoreCase))
            return null;

        var resolvedName = authName
            ?? (_defaultAuthByComponent.TryGetValue(componentType, out var def) ? def : null);

        if (resolvedName is null)
            return null;

        var credential = GetOrCreate(resolvedName);
        if (credential is not TCapability typed)
        {
            throw new ConfigException(
                $"Auth profile '{resolvedName}' (type: '{credential.Type}') cannot be used by '{componentType}' (requires {typeof(TCapability).Name}).");
        }

        return typed;
    }

    private ICredential GetOrCreate(string name)
    {
        if (_instances.TryGetValue(name, out var cached))
            return cached;

        if (!_rawConfigs.TryGetValue(name, out var table))
            throw new ConfigException($"Unknown auth profile '{name}'.");

        if (!_creating.Add(name))
            throw new ConfigException($"Circular auth dependency detected involving '{name}'.");

        try
        {
            var type = table.GetRequiredString("type", $"auth.{name}");
            if (!_factories.TryGetValue(type, out var factory))
                throw new ConfigException($"Unsupported auth type '{type}' in [auth.{name}].");

            var instance = factory.Create(name, table, this);
            _instances[name] = instance;
            return instance;
        }
        finally
        {
            _creating.Remove(name);
        }
    }

    public void Dispose()
    {
        foreach (var instance in _instances.Values)
        {
            if (instance is IDisposable disposable)
                disposable.Dispose();
        }
        _instances.Clear();
    }
}
