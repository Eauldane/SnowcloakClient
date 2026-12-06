using Snowcloak.API.Data;
using Snowcloak.Configuration.Models;
using System.Text.Json;
using Snowcloak.Core.PlayerData;
using Snowcloak.API.Protocol;

namespace Snowcloak.Services.ServerConfiguration;

public sealed class SecretKeyBackupService
{
    private const int SecretKeyBackupVersion = 1;
    private static readonly JsonSerializerOptions ExportOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions ImportOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly NotesStore _notesStore;
    private readonly ServerRegistry _serverRegistry;

    public SecretKeyBackupService(ServerRegistry serverRegistry, NotesStore notesStore)
    {
        _serverRegistry = serverRegistry;
        _notesStore = notesStore;
    }

    public SecretKeyBackupExportResult Export(ServerStorage selectedServer, string path)
    {
        ArgumentNullException.ThrowIfNull(selectedServer);

        var notes = _notesStore.GetNotesForServer(selectedServer.ServerUri);
        var backup = new SecretKeyBackupFile()
        {
            Version = SecretKeyBackupVersion,
            ExportedAtUtc = DateTime.UtcNow,
            ServiceName = selectedServer.ServerName,
            ServiceUri = selectedServer.ServerUri,
            SecretKeys = CloneSecretKeys(selectedServer.SecretKeys),
            CharacterAssignments = CloneAuthentications(selectedServer.Authentications),
            Notes = CloneNotes(notes)
        };

        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, backup, ExportOptions); stream.Flush(true); }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return new SecretKeyBackupExportResult(backup.SecretKeys.Count, backup.CharacterAssignments.Count, backup.Notes.UidServerComments.Count);
    }

    public string ReadServiceUri(string path) => LoadBackup(path).ServiceUri;

    public SecretKeyBackupImportResult ImportIntoServer(string path, ServerStorage selectedServer, bool useSelectedService = false)
    {
        ArgumentNullException.ThrowIfNull(selectedServer);

        var imported = LoadBackup(path);
        int serverIndex = Array.FindIndex(_serverRegistry.GetServerApiUrls(), uri => uri == selectedServer.ServerUri);
        if (serverIndex < 0 || !ReferenceEquals(_serverRegistry.GetServerByIndex(serverIndex), selectedServer))
            throw new InvalidDataException("The selected service changed. Select the destination again before importing.");
        if (!useSelectedService && !string.IsNullOrWhiteSpace(imported.ServiceUri)
            && !ServiceAddress.Equivalent(imported.ServiceUri, selectedServer.ServerUri))
            throw new InvalidDataException("Backup service differs from the selected service.");
        ServiceAddress.Normalize(selectedServer.ServerUri);
        var merge = MergeBackupIntoServer(imported, selectedServer);
        return CreateImportResult(selectedServer, serverIndex, merge,
            currentCharacterAssigned: serverIndex >= 0 && _serverRegistry.HasCurrentCharacterAssignment(serverIndex));
    }

    public SecretKeyBackupImportResult ImportForInitialSetup(string path)
    {
        var imported = LoadBackup(path);
        var originalSelection = _serverRegistry.CurrentServerIndex;
        int targetServerIndex = ResolveServerIndex(imported);
        bool createServer = targetServerIndex < 0;
        var targetServer = targetServerIndex < 0 ? new ServerStorage
        { ServerUri = imported.ServiceUri, ServerName = string.IsNullOrWhiteSpace(imported.ServiceName) ? imported.ServiceUri : imported.ServiceName }
            : _serverRegistry.GetServerByIndex(targetServerIndex);
        ServiceAddress.Normalize(targetServer.ServerUri);
        var originalKeys = targetServer.SecretKeys;
        var originalAssignments = targetServer.Authentications;
        var originalPause = targetServer.FullPause;
        var originalNotes = _notesStore.GetNotesForServer(targetServer.ServerUri);
        try
        {
            var merge = MergeBackupIntoServer(imported, targetServer);
            if (createServer)
            {
                _serverRegistry.AddServer(targetServer);
                targetServerIndex = Array.IndexOf(_serverRegistry.GetServerApiUrls(), targetServer.ServerUri);
            }
            bool autoAssignedCurrentCharacter = false;
            bool currentCharacterAssigned = _serverRegistry.HasCurrentCharacterAssignment(targetServerIndex);
            if (!currentCharacterAssigned && merge.ImportedKeyChoices.Count == 1)
            {
                _serverRegistry.AddCurrentCharacterToServer(targetServerIndex, merge.ImportedKeyChoices[0].KeyIndex, save: true);
                autoAssignedCurrentCharacter = _serverRegistry.HasCurrentCharacterAssignment(targetServerIndex);
                currentCharacterAssigned = autoAssignedCurrentCharacter;
            }
            _serverRegistry.SelectServer(targetServerIndex);
            return CreateImportResult(targetServer, targetServerIndex, merge, currentCharacterAssigned, autoAssignedCurrentCharacter);
        }
        catch
        {
            targetServer.SecretKeys = originalKeys; targetServer.Authentications = originalAssignments;
            targetServer.FullPause = originalPause;
            _notesStore.ReplaceNotesForServer(targetServer.ServerUri, originalNotes, save: true);
            if (createServer && _serverRegistry.GetServerApiUrls().Contains(targetServer.ServerUri, StringComparer.OrdinalIgnoreCase)) _serverRegistry.DeleteServer(targetServer);
            _serverRegistry.CurrentServerIndex = originalSelection;
            throw;
        }
    }

    public SecretKeyBackupImportResult AssignCurrentCharacter(SecretKeyBackupImportResult imported, int keyIndex)
    {
        ArgumentNullException.ThrowIfNull(imported);

        var serverIndex = Array.FindIndex(_serverRegistry.GetServerApiUrls(), uri => ServiceAddress.Equivalent(uri, imported.ServiceUri));
        if (serverIndex < 0 || imported.KeyChoices.All(choice => choice.KeyIndex != keyIndex))
        {
            throw new InvalidOperationException("The selected backup key is not available for assignment.");
        }

        var server = _serverRegistry.GetServerByIndex(serverIndex);
        if (!ReferenceEquals(server, _serverRegistry.CurrentServer)
            || !imported.ImportedKeys.TryGetValue(keyIndex, out var expectedKey)
            || !server.SecretKeys.TryGetValue(keyIndex, out var selectedKey)
            || !string.Equals(expectedKey, selectedKey.Key.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The imported service or key changed. Select the service and import the backup again.");
        var assignmentCount = server.Authentications.Count;
        _serverRegistry.AddCurrentCharacterToServer(serverIndex, keyIndex, save: true);
        if (!_serverRegistry.HasCurrentCharacterAssignment(serverIndex))
        {
            throw new InvalidOperationException("The current character could not be assigned to the selected backup key.");
        }

        return imported.WithCurrentCharacterAssignment(serverIndex, server.Authentications.Count,
            server.Authentications.Count - assignmentCount);
    }

    private int ResolveServerIndex(SecretKeyBackupFile imported)
    {
        if (string.IsNullOrWhiteSpace(imported.ServiceUri))
        {
            return _serverRegistry.CurrentServerIndex;
        }

        var serverApiUrls = _serverRegistry.GetServerApiUrls();
        int existingIndex = Array.FindIndex(serverApiUrls,
            uri => ServiceAddress.Equivalent(uri, imported.ServiceUri));
        if (existingIndex >= 0)
        {
            return existingIndex;
        }
        return -1;
    }

    private BackupMergeResult MergeBackupIntoServer(SecretKeyBackupFile imported, ServerStorage selectedServer)
    {
        var target = selectedServer;
        var originalKeys = target.SecretKeys;
        var originalAssignments = target.Authentications;
        selectedServer = new ServerStorage { ServerUri = target.ServerUri, SecretKeys = CloneSecretKeys(target.SecretKeys), Authentications = CloneAuthentications(target.Authentications) };
        var keyIndices = new Dictionary<int, int>();
        var keyChoices = new List<SecretKeyBackupKeyChoice>();
        int addedSecretKeys = 0;
        int nextKeyIndex = 0;

        foreach (var importedKey in imported.SecretKeys.OrderBy(kvp => kvp.Key))
        {
            var normalisedKey = importedKey.Value.Key.Trim().ToUpperInvariant();
            int? existingKeyIndex = selectedServer.SecretKeys
                .Where(kvp => string.Equals(kvp.Value.Key.Trim(), normalisedKey, StringComparison.OrdinalIgnoreCase))
                .Select(kvp => (int?)kvp.Key)
                .FirstOrDefault();
            int localKeyIndex;
            if (existingKeyIndex.HasValue)
            {
                localKeyIndex = existingKeyIndex.Value;
            }
            else
            {
                while (selectedServer.SecretKeys.ContainsKey(nextKeyIndex))
                {
                    nextKeyIndex++;
                }

                localKeyIndex = nextKeyIndex++;
                selectedServer.SecretKeys.Add(localKeyIndex, new SecretKey
                {
                    FriendlyName = importedKey.Value.FriendlyName,
                    Key = normalisedKey
                });
                addedSecretKeys++;
            }

            keyIndices[importedKey.Key] = localKeyIndex;
            if (keyChoices.All(choice => choice.KeyIndex != localKeyIndex))
            {
                keyChoices.Add(new SecretKeyBackupKeyChoice(localKeyIndex, selectedServer.SecretKeys[localKeyIndex].FriendlyName));
            }
        }

        int addedAssignments = 0;
        foreach (var importedAssignment in imported.CharacterAssignments)
        {
            if (importedAssignment.SecretKeyIdx == -1 || IsPlaceholder(importedAssignment)) continue;
            int localKeyIndex = keyIndices[importedAssignment.SecretKeyIdx];

            var character = new CharacterIdentity(importedAssignment.ContentId,
                importedAssignment.CharacterName, importedAssignment.WorldId);
            var existing = CharacterAssignmentResolver.Resolve(selectedServer.Authentications, character, out var ambiguous);
            if (ambiguous)
                continue;
            if (existing != null)
            {
                if (existing.SecretKeyIdx == localKeyIndex)
                {
                    if (existing.ContentId == 0)
                        existing.ContentId = importedAssignment.ContentId;
                    existing.PendingLegacyIdents = existing.PendingLegacyIdents.Concat(importedAssignment.PendingLegacyIdents)
                        .Distinct(StringComparer.Ordinal).ToList();
                }
                continue;
            }
            if (importedAssignment.ContentId == 0 && selectedServer.Authentications.Any(a =>
                    CharacterAssignmentResolver.MatchesLegacy(a, character)))
                continue;

            selectedServer.Authentications.Add(new Authentication
            {
                ContentId = importedAssignment.ContentId,
                PendingLegacyIdents = importedAssignment.PendingLegacyIdents.ToList(),
                CharacterName = importedAssignment.CharacterName,
                WorldId = importedAssignment.WorldId,
                SecretKeyIdx = localKeyIndex
            });
            addedAssignments++;
        }

        if (selectedServer.Authentications.Any(a => a.PendingLegacyIdents.Distinct(StringComparer.Ordinal).Count() > CharacterIdentityProtocol.MaximumLegacyAliases))
            throw new InvalidDataException("Merged assignments exceed the legacy alias limit.");
        var serverUri = selectedServer.ServerUri;
        var notes = _notesStore.GetNotesForServer(serverUri);
        var originalNotes = CloneNotes(notes);
        int addedUserNotes = MergeMissing(notes.UidServerComments, imported.Notes.UidServerComments);
        MergeMissing(notes.GidServerComments, imported.Notes.GidServerComments);
        MergeMissing(notes.UidLastSeenNames, imported.Notes.UidLastSeenNames);
        MergeMissing(notes.UidBlockReasons, imported.Notes.UidBlockReasons);
        try
        {
            target.SecretKeys = selectedServer.SecretKeys; target.Authentications = selectedServer.Authentications;
            _notesStore.ReplaceNotesForServer(serverUri, notes, save: true);
            _serverRegistry.Save();
        }
        catch
        {
            target.SecretKeys = originalKeys; target.Authentications = originalAssignments;
            _notesStore.ReplaceNotesForServer(serverUri, originalNotes, save: true);
            _serverRegistry.Save();
            throw;
        }

        return new BackupMergeResult(addedSecretKeys, addedAssignments, addedUserNotes, keyChoices);
    }

    private static int MergeMissing(Dictionary<string, string> destination, Dictionary<string, string>? source)
    {
        int added = 0;
        foreach (var item in source ?? [])
        {
            if (destination.TryAdd(item.Key, item.Value))
            {
                added++;
            }
        }

        return added;
    }

    private static SecretKeyBackupImportResult CreateImportResult(ServerStorage selectedServer, int serverIndex, BackupMergeResult merge,
        bool currentCharacterAssigned, bool autoAssignedCurrentCharacter = false)
    {
        return new SecretKeyBackupImportResult(
            selectedServer.ServerName,
            serverIndex,
            selectedServer.SecretKeys.Count,
            selectedServer.Authentications.Count,
            merge.AddedSecretKeyCount,
            merge.AddedCharacterAssignmentCount,
            merge.AddedUserNoteCount,
            currentCharacterAssigned,
            autoAssignedCurrentCharacter,
            merge.ImportedKeyChoices,
            selectedServer.ServerUri,
            merge.ImportedKeyChoices.ToDictionary(choice => choice.KeyIndex, choice => selectedServer.SecretKeys[choice.KeyIndex].Key.Trim()));
    }

    private static SecretKeyBackupFile LoadBackup(string path)
    {
        var fileContent = File.ReadAllText(path);
        var imported = JsonSerializer.Deserialize<SecretKeyBackupFile>(fileContent, ImportOptions);
        if (imported == null)
        {
            throw new InvalidDataException("Backup file could not be parsed.");
        }
        if (imported.Version > SecretKeyBackupVersion)
        {
            throw new InvalidDataException($"Backup version {imported.Version} is not supported by this client.");
        }

        imported.SecretKeys ??= [];
        imported.CharacterAssignments ??= [];
        imported.Notes ??= new ServerNotesStorage();

        if (!string.IsNullOrWhiteSpace(imported.ServiceUri))
            imported.ServiceUri = ServiceAddress.Normalize(imported.ServiceUri);
        if (imported.SecretKeys.Any(k => k.Key < 0 || k.Value == null || k.Value.Key == null
            || k.Value.Key.Trim().Length != 64 || !k.Value.Key.Trim().All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("Backup contains an invalid secret key.");
        if (imported.CharacterAssignments.Any(a => a == null || a.PendingLegacyIdents == null
            || a.SecretKeyIdx < -1 || a.SecretKeyIdx != -1 && !IsPlaceholder(a) && (string.IsNullOrWhiteSpace(a.CharacterName) || a.WorldId == 0)))
            throw new InvalidDataException("Backup contains an invalid character assignment.");
        foreach (var assignment in imported.CharacterAssignments)
        {
            if (assignment.PendingLegacyIdents.Any(alias => !CharacterIdentityProtocol.IsDigest(alias)))
                throw new InvalidDataException("Backup contains an invalid legacy identity.");
            assignment.PendingLegacyIdents = assignment.PendingLegacyIdents.Distinct(StringComparer.Ordinal).ToList();
            if (assignment.PendingLegacyIdents.Count > CharacterIdentityProtocol.MaximumLegacyAliases)
                throw new InvalidDataException("Backup exceeds the legacy alias limit.");
        }

        if (imported.CharacterAssignments.Any(a =>
                a.SecretKeyIdx != -1 && !imported.SecretKeys.ContainsKey(a.SecretKeyIdx)))
        {
            throw new InvalidDataException("Backup contains character assignments that reference missing secret keys.");
        }

        return imported;
    }
    private static bool IsPlaceholder(Authentication assignment) => assignment.ContentId == 0 && assignment.WorldId == 0 && string.IsNullOrWhiteSpace(assignment.CharacterName);

    private static Dictionary<int, SecretKey> CloneSecretKeys(Dictionary<int, SecretKey> source)
    {
        return source.ToDictionary(
            kvp => kvp.Key,
            kvp => new SecretKey()
            {
                FriendlyName = kvp.Value.FriendlyName,
                Key = kvp.Value.Key
            });
    }

    private static List<Authentication> CloneAuthentications(IEnumerable<Authentication> source)
    {
        return source.Select(a => new Authentication()
        {
            ContentId = a.ContentId,
            PendingLegacyIdents = a.PendingLegacyIdents.ToList(),
            CharacterName = a.CharacterName,
            WorldId = a.WorldId,
            IdentityBindingId = a.IdentityBindingId,
            SecretKeyIdx = a.SecretKeyIdx
        }).ToList();
    }

    private static ServerNotesStorage CloneNotes(ServerNotesStorage notes)
    {
        var gidComments = notes.GidServerComments ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var uidComments = notes.UidServerComments ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var uidNames = notes.UidLastSeenNames ?? new Dictionary<string, string>(StringComparer.Ordinal);

        return new ServerNotesStorage()
        {
            GidServerComments = gidComments.ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal),
            UidServerComments = uidComments.ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal),
            UidLastSeenNames = uidNames.ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal),
            UidBlockReasons = (notes.UidBlockReasons ?? new()).ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal)
        };
    }

    private sealed record BackupMergeResult(
        int AddedSecretKeyCount,
        int AddedCharacterAssignmentCount,
        int AddedUserNoteCount,
        IReadOnlyList<SecretKeyBackupKeyChoice> ImportedKeyChoices);

    [Serializable]
    private sealed class SecretKeyBackupFile
    {
        public int Version { get; set; } = SecretKeyBackupVersion;
        public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
        public string ServiceName { get; set; } = string.Empty;
        public string ServiceUri { get; set; } = string.Empty;
        public Dictionary<int, SecretKey> SecretKeys { get; set; } = [];
        public List<Authentication> CharacterAssignments { get; set; } = [];
        public ServerNotesStorage Notes { get; set; } = new();
    }
}

public sealed class SecretKeyBackupExportResult
{
    public SecretKeyBackupExportResult(int secretKeyCount, int characterAssignmentCount, int userNoteCount)
    {
        SecretKeyCount = secretKeyCount;
        CharacterAssignmentCount = characterAssignmentCount;
        UserNoteCount = userNoteCount;
    }

    public int SecretKeyCount { get; }
    public int CharacterAssignmentCount { get; }
    public int UserNoteCount { get; }
}

public sealed class SecretKeyBackupImportResult
{
    public SecretKeyBackupImportResult(string serviceName, int serverIndex, int secretKeyCount, int characterAssignmentCount,
        int addedSecretKeyCount, int addedCharacterAssignmentCount, int addedUserNoteCount, bool currentCharacterAssigned,
        bool autoAssignedCurrentCharacter, IReadOnlyList<SecretKeyBackupKeyChoice> keyChoices, string serviceUri,
        IReadOnlyDictionary<int, string> importedKeys)
    {
        ServiceName = serviceName;
        ServerIndex = serverIndex;
        SecretKeyCount = secretKeyCount;
        CharacterAssignmentCount = characterAssignmentCount;
        AddedSecretKeyCount = addedSecretKeyCount;
        AddedCharacterAssignmentCount = addedCharacterAssignmentCount;
        AddedUserNoteCount = addedUserNoteCount;
        CurrentCharacterAssigned = currentCharacterAssigned;
        AutoAssignedCurrentCharacter = autoAssignedCurrentCharacter;
        KeyChoices = keyChoices;
        ServiceUri = serviceUri;
        ImportedKeys = importedKeys;
    }

    public string ServiceName { get; }
    public string ServiceUri { get; }
    internal IReadOnlyDictionary<int, string> ImportedKeys { get; }
    public int ServerIndex { get; }
    public int SecretKeyCount { get; }
    public int CharacterAssignmentCount { get; }
    public int AddedSecretKeyCount { get; }
    public int AddedCharacterAssignmentCount { get; }
    public int AddedUserNoteCount { get; }
    public bool CurrentCharacterAssigned { get; }
    public bool AutoAssignedCurrentCharacter { get; }
    public IReadOnlyList<SecretKeyBackupKeyChoice> KeyChoices { get; }

    public SecretKeyBackupImportResult WithCurrentCharacterAssignment(int serverIndex, int assignmentCount, int addedAssignments)
    {
        return new SecretKeyBackupImportResult(
            ServiceName,
            serverIndex,
            SecretKeyCount,
            assignmentCount,
            AddedSecretKeyCount,
            AddedCharacterAssignmentCount + addedAssignments,
            AddedUserNoteCount,
            currentCharacterAssigned: true,
            autoAssignedCurrentCharacter: false,
            KeyChoices,
            ServiceUri,
            ImportedKeys);
    }
}

public sealed record SecretKeyBackupKeyChoice(int KeyIndex, string FriendlyName);
