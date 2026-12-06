using Snowcloak.Configuration.Configurations;
using System.Text.Json;

namespace Snowcloak.Configuration;

public interface IConfigDocument
{
    string FileName { get; }
    object LoadFromText(string text);
    object CreateDefault();
    void SetCurrent(object value);
    string SerializeCurrent();
    void RaiseChanged();
}

internal static class ConfigJson
{
    public static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
}

public abstract class ConfigDocument<T> : IConfigDocument where T : ISnowcloakConfiguration, new()
{
    private readonly ConfigStore _store;
    private T _current = default!;

    protected ConfigDocument(ConfigStore store)
    {
        _store = store;
        _store.Register(this);
    }

    public abstract string FileName { get; }

    public string ConfigurationDirectory => _store.ConfigurationDirectory;

    public T Current => _current;

    public event Action? ConfigChanged;

    public void Update(Action<T> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        _store.Commit(this, () => mutate(_current));
    }

    public void SaveNow() => _store.Flush(this);

    object IConfigDocument.LoadFromText(string text)
        => JsonSerializer.Deserialize<T>(text) ?? new T();

    object IConfigDocument.CreateDefault() => new T();

    void IConfigDocument.SetCurrent(object value) => _current = (T)value;

    string IConfigDocument.SerializeCurrent() => JsonSerializer.Serialize(_current, ConfigJson.WriteOptions);

    void IConfigDocument.RaiseChanged() => ConfigChanged?.Invoke();
}
