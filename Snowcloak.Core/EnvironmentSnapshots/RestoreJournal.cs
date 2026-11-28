using System.Text.Json;
namespace Snowcloak.Core.EnvironmentSnapshots;

public sealed class RestoreEntry
{
    public string Destination { get; set; } = "";
    public string Staged { get; set; } = "";
    public string Original { get; set; } = "";
    public bool Existed { get; set; }
    public bool Applying { get; set; }
    public string? ExpectedOriginalHash { get; set; }
    public string StagedHash { get; set; } = "";
    public bool PluginJson { get; set; }
    public bool Applied { get; set; }
}
public enum RestoreRecoveryPhase
{
    Staging,
    Installing,
    Reloading,
    RollingBack,
    ReloadingRollback,
}
public sealed class RestoreJournal
{
    public Guid Snapshot { get; set; }
    public Guid? RepairOperationId { get; set; }
    public string[] RepairHashes { get; set; } = [];
    public string ModRoot { get; set; } = "";
    public bool AllowPartial { get; set; }
    public string[] SkippedMods { get; set; } = [];
    public string[] UnavailablePaths { get; set; } = [];
    public Dictionary<string, bool> LoadedPlugins { get; set; } = [];
    public Dictionary<Guid, Guid> IdentityMappings { get; set; } = [];
    public Dictionary<string, Dictionary<Guid, Guid>> PluginIdentityMappings { get; set; } = [];
    public bool RolledBack { get; set; }
    public List<RestoreEntry> Entries { get; set; } = [];
    public bool Consistent { get; set; }
    public Guid StateGeneration { get; set; }
    // Null identifies older journals whose interruption point was not recorded
    public RestoreRecoveryPhase? RecoveryPhase { get; set; }
    public static RestoreJournal Load(string path)
    {
        var journal = JsonSerializer.Deserialize<RestoreJournal>(File.ReadAllText(path)) ?? throw new InvalidDataException("Unreadable recovery journal.");
        if (File.Exists(path + ".states"))
        {
            var states = File.ReadAllText(path + ".states").Split('\n');
            foreach (var line in states.Take(states.Length - 1))
            {
                var state = JsonSerializer.Deserialize<EntryState>(line) ?? throw new InvalidDataException("Unreadable recovery state.");
                if (state.Generation != journal.StateGeneration) continue;
                if (state.Index < 0 || state.Index >= journal.Entries.Count) throw new InvalidDataException("Invalid recovery entry.");
                var entry = journal.Entries[state.Index];
                entry.Existed = state.Existed; entry.Applying = state.Applying; entry.Applied = state.Applied;
            }
        }

        if (journal.RecoveryPhase == null && journal.Consistent && journal.Entries.Count > 0
            && journal.Entries.All(e => !e.Applying && !e.Applied))
        {
            journal.Consistent = false; journal.RolledBack = true;
        }
        return journal;
    }
    public void Save(string path)
    {
        StateGeneration = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, this); stream.Flush(true); }
        File.Move(path + ".tmp", path, true);
        if (File.Exists(path + ".states")) File.Delete(path + ".states");
    }
    private sealed record EntryState(Guid Generation, int Index, bool Existed, bool Applying, bool Applied);
    private void SaveEntry(string path, int index)
    {
        var entry = Entries[index];
        var data = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new EntryState(StateGeneration, index, entry.Existed, entry.Applying, entry.Applied)) + "\n");
        using var stream = new FileStream(path + ".states", FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(data); stream.Flush(true);
    }
    public void Install(string journalPath, CancellationToken ct, Action<RestoreEntry>? validate = null, Action<RestoreEntry>? installed = null)
    {
        Consistent = false; RecoveryPhase = RestoreRecoveryPhase.Installing; Save(journalPath);
        for (int index = 0; index < Entries.Count; index++)
        {
            var entry = Entries[index];
            ct.ThrowIfCancellationRequested();
            validate?.Invoke(entry);
            Directory.CreateDirectory(Path.GetDirectoryName(entry.Destination)!);
            // Write intent durably before touching the destination. Recovery can repeat rollback.
            if (!entry.Applying)
            {
                entry.Existed = File.Exists(entry.Destination);
                if (entry.Existed) { Directory.CreateDirectory(Path.GetDirectoryName(entry.Original)!); if (!File.Exists(entry.Original)) File.Copy(entry.Destination, entry.Original, false); }
                entry.Applying = true; SaveEntry(journalPath, index);
            }
            var pending = entry.Destination + ".snowcloak-restore";
            File.Copy(entry.Staged, pending, true); File.Move(pending, entry.Destination, true);
            entry.Applied = true; SaveEntry(journalPath, index); installed?.Invoke(entry);
        }
    }
    public async Task VerifyInstalledAsync(Func<string, CancellationToken, Task<string>> hash, CancellationToken ct,
        Func<RestoreEntry, bool>? include = null)
    {
        foreach (var entry in Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (include != null && !include(entry)) continue;
            if (!entry.Applied || !File.Exists(entry.Destination)
                || await hash(entry.Destination, ct).ConfigureAwait(false) != entry.StagedHash)
                throw new InvalidDataException("Restore copy verification failed: " + entry.Destination);
        }
    }
    public async Task VerifyRollbackAsync(Func<string, CancellationToken, Task<string>> hash, CancellationToken ct,
        Func<RestoreEntry, bool>? include = null)
    {
        foreach (var entry in Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (include != null && !include(entry)) continue;
            // Existing files never reached by mutation need no rollback verification.
            if (!entry.Existed && entry.ExpectedOriginalHash != null) continue;
            if (entry.ExpectedOriginalHash is { } expected)
            {
                if (!File.Exists(entry.Destination) || await hash(entry.Destination, ct).ConfigureAwait(false) != expected)
                    throw new InvalidDataException("Rollback verification failed: " + entry.Destination);
            }
            else if (entry.Existed)
            {
                if (!File.Exists(entry.Destination) || !File.Exists(entry.Original)
                    || await hash(entry.Destination, ct).ConfigureAwait(false) != await hash(entry.Original, ct).ConfigureAwait(false))
                    throw new InvalidDataException("Rollback verification failed: " + entry.Destination);
            }
            else if (File.Exists(entry.Destination))
                throw new InvalidDataException("Rollback left an unexpected file: " + entry.Destination);
        }
    }
    public void Rollback(string journalPath)
    {
        Consistent = false; RolledBack = true; RecoveryPhase = RestoreRecoveryPhase.RollingBack; Save(journalPath);
        for (int index = Entries.Count - 1; index >= 0; index--)
        {
            var entry = Entries[index];
            if (!entry.Applying && !entry.Applied && !entry.Existed) continue;
            if (entry.Existed) File.Copy(entry.Original, entry.Destination, true);
            else if (File.Exists(entry.Destination)) File.Delete(entry.Destination);
            if (File.Exists(entry.Destination + ".snowcloak-restore")) File.Delete(entry.Destination + ".snowcloak-restore");
            entry.Applied = false; entry.Applying = false; SaveEntry(journalPath, index);
        }
    }
}
