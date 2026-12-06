using Snowcloak.Configuration.Configurations;
using System.Text.Json;

namespace Snowcloak.Configuration;

public interface IStateDocument
{
    string FileName { get; }
    IReadOnlyList<string> LegacyFileNames { get; }
    object LoadFromText(string text);
    object CreateDefault();
    void SetCurrent(object value);
    string SerializeCurrent();
    void NotifyChanged();
}

public abstract class StateDocument<T> : IStateDocument where T : ISnowcloakConfiguration, new()
{
    private readonly StateDocumentStore _store;
    private T _current = default!;

    protected StateDocument(StateDocumentStore store)
    {
        _store = store;
        _store.Register(this);
    }

    public abstract string FileName { get; }

    public virtual IReadOnlyList<string> LegacyFileNames => [FileName];

    public string ConfigurationDirectory => _store.ConfigurationDirectory;

    public T Current => _current;

    public event EventHandler? ConfigChanged;

    public void Update(Action<T> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        _store.Commit(this, () => mutate(_current));
    }

    public object LoadFromText(string text)
        => JsonSerializer.Deserialize<T>(text) ?? throw new InvalidDataException("State document is null.");

    public object CreateDefault() => new T();

    public void SetCurrent(object value) => _current = (T)value;

    public string SerializeCurrent() => JsonSerializer.Serialize(_current, ConfigJson.WriteOptions);

    public void NotifyChanged() => ConfigChanged?.Invoke(this, EventArgs.Empty);
}
