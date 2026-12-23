using Microsoft.Extensions.Logging;
using Snowcloak.CacheFile.Enums;
using Snowcloak.Configuration.Models;
using Snowcloak.FileCache;
using Snowcloak.UI;
using Snowcloak.API.Dto.TemporaryAppearance;
using ElezenTools.UI;
namespace Snowcloak.Configuration.Configurations;

[Serializable]
public class SnowcloakConfig : ISnowcloakConfiguration
{
    public string MorphsProvider { get; set; } = string.Empty;
    public string TitleProvider { get; set; } = string.Empty;
    public string PetProvider { get; set; } = string.Empty;
    public string PositionalsProvider { get; set; } = string.Empty;
    public string GposeProvider { get; set; } = string.Empty;
    public bool EnableKtisisBrioInterop { get; set; }
    public string StatusDisplaysProvider { get; set; } = string.Empty;
    public string AppearanceProvider { get; set; } = string.Empty;
    public string ResourceProvider { get; set; } = string.Empty;
    public bool EnableTemporaryPartyAppearance { get; set; } = false;
    public bool EnableTemporaryPartyAllianceAppearance { get; set; } = false;
    public AppearanceCategoryMask TemporaryPartySendCategories { get; set; } = AppearanceCategoryMask.PlayerVisual;
    public AppearanceCategoryMask TemporaryPartyReceiveCategories { get; set; } = AppearanceCategoryMask.PlayerVisual;
    public AppearanceCategoryMask GlobalInboundAppearanceCategories { get; set; } = AppearanceCategoryMask.All;
    public bool SortSyncshellsByVRAM { get; set; } = false;
    public int ExpectedTOSVersion = 2;
    public int AcceptedTOSVersion { get; set; } = 0;
    public bool AcceptedAgreement { get; set; } = false;
    public bool SyncshellWarningAcknowledged { get; set; } = false;
    public string CacheFolder { get; set; } = string.Empty;
    public bool DisableOptionalPluginWarnings { get; set; } = false;
    public Dictionary<string, int> IpcPluginPermissions { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> IpcPluginPermissionRequests { get; set; } = new(StringComparer.Ordinal);
    public bool EnableDebugFeatures { get; set; } = false;
    public bool EnableDtrEntry { get; set; } = true;
    public int DtrStyle { get; set; } = 0;
    public bool ShowUidInDtrTooltip { get; set; } = true;
    public bool PreferNoteInDtrTooltip { get; set; } = false;
    public bool UseColorsInDtr { get; set; } = true;
    public ElezenStrings.Colour DtrColorsDefault { get; set; } = default;
    public ElezenStrings.Colour DtrColorsNotConnected { get; set; } = new(Glow: 0x0428FFu);
    public ElezenStrings.Colour DtrColorsPairsInRange { get; set; } = new(Glow: 0xFFBA47u);
    public ElezenStrings.Colour DtrColorsPendingRequests { get; set; } = new(Foreground: 0xFFB790u, Glow: 0xFF6347u);
    public bool UseNameColors { get; set; } = false;
    public ElezenStrings.Colour NameColors { get; set; } = new(Foreground: 0x67EBF5u, Glow: 0x00303Cu);
    public ElezenStrings.Colour BlockedNameColors { get; set; } = new(Foreground: 0x8AADC7, Glow: 0x000080u);
    public bool EnableRightClickMenus { get; set; } = true;
    public NotificationLocation ErrorNotification { get; set; } = NotificationLocation.Both;
    public string ExportFolder { get; set; } = string.Empty;
    public bool FileScanPaused { get; set; } = false;
    public NotificationLocation InfoNotification { get; set; } = NotificationLocation.Toast;
    public bool InitialScanComplete { get; set; } = false;
    public LogLevel LogLevel { get; set; } = LogLevel.Information;
    public bool LogPerformance { get; set; } = false;
    public bool LogEvents { get; set; } = true;
    public bool HoldCombatApplication { get; set; } = false;
    public bool AllowSyncInPvP { get; set; } = true;
    public double MaxLocalCacheInGiB { get; set; } = 100;
    public bool OpenGposeImportOnGposeStart { get; set; } = false;
    public bool OpenPopupOnAdd { get; set; } = true;
    public int ParallelDownloads { get; set; } = 10;
    public int ParallelDecompressions { get; set; } = 0;
    public long OptionalPrefetchByteBudget { get; set; } = 64L * 1024 * 1024;
    public int DownloadSpeedLimitInBytes { get; set; } = 0;
    public DownloadSpeeds DownloadSpeedType { get; set; } = DownloadSpeeds.MBps;
    public float ProfileDelay { get; set; } = 1.5f;
    public bool ProfilePopoutRight { get; set; } = false;
    public bool ProfileEditorTutorialSeen { get; set; } = false;
    public bool ProfilesAllowNsfw { get; set; } = false;
    public bool ProfilesShow { get; set; } = false;
    public bool ProfilesTraditionalOnly { get; set; } = false;
    public float ProfileReaderTextScale { get; set; } = 1;
    public bool ProfileReaderHighContrast { get; set; }
    public bool ProfileReaderReduceImages { get; set; }
    public List<Snowcloak.Core.Profiles.ProfileSavedSection> ProfileSavedSections { get; set; } = [];
    public bool ShowSyncshellUsersInVisible { get; set; } = true;
    public bool ShowCharacterNames { get; set; } = true;
    public bool ShowOfflineUsersSeparately { get; set; } = true;
    public bool ShowSyncshellOfflineUsersSeparately { get; set; } = true;
    public bool GroupUpSyncshells { get; set; } = true;
    public bool ShowOnlineNotifications { get; set; } = false;
    public bool ShowReleaseNotesAfterUpdates { get; set; } = true;
    public System.Version? LastAcknowledgedReleaseNotesVersion { get; set; }
    public bool ShowOnlineNotificationsOnlyForIndividualPairs { get; set; } = true;
    public bool ShowOnlineNotificationsOnlyForNamedPairs { get; set; } = false;
    public bool ShowTransferBars { get; set; } = true;
    public bool ShowTransferWindow { get; set; } = false;
    public bool ShowUploading { get; set; } = true;
    public bool ShowUploadingBigText { get; set; } = true;
    public bool ShowVisibleUsersSeparately { get; set; } = true;
    public bool ShowVisibleSyncshellUsersSection { get; set; }
    public bool ShowSyncshellBudgetDashboard { get; set; } = false;
    public bool ShowCompactUiPerformanceTab { get; set; } = false;
    public bool CompactUiSidebarCollapsed { get; set; } = false;
    public int TimeSpanBetweenScansInSeconds { get; set; } = 30;
    public int TransferBarsHeight { get; set; } = 12;
    public bool TransferBarsShowText { get; set; } = true;
    public int TransferBarsWidth { get; set; } = 250;
    public bool UseAlternativeFileUpload { get; set; } = false;
    public bool UseCompactor { get; set; } = true;
    public int Version { get; set; } = 1;
    public NotificationLocation WarningNotification { get; set; } = NotificationLocation.Both;

    public bool ApplyVanityColoursToGameChat { get; set; } = true;
    public bool ChatEnabled { get; set; } = true;
    public bool ChatShowInGameLog { get; set; } = true;
    public const uint DefaultChatReceivedMessageColour = 0xCC8655u;
    public uint? ChatReceivedMessageColour { get; set; } = DefaultChatReceivedMessageColour;
    public bool ChatEnableDtrEntry { get; set; }
    public bool ChatToastDirectMessages { get; set; } = true;
    public bool ChatToastMentions { get; set; } = true;
    public bool ChatSoundsEnabled { get; set; } = true;
    public bool AutoMuteNewSyncshellChats { get; set; }
    public ChatSoundOption DefaultChatSound { get; set; } = ChatSoundOption.Sound14;
    public int ChatSoundVolume { get; set; } = 100;
    public int ChatSoundDefaultsVersion { get; set; }

    public bool MareAPI { get; set; } = true;
    public bool AutofillEmptyNotesFromCharaName { get; set; } = true;
    public CacheEvictionMode CacheEvictionMode { get; set; } = CacheEvictionMode.LeastRecentlyUsed;
    public bool UseMultithreadedCompression { get; set; } = false;
    public CompressionType PreferredDownloadType { get; set; } = CompressionType.ZSTD;
    public bool AutoJoinVenueSyncshells { get; set; } = true;
    public bool AllowBbCodeImages { get; set; } = true;
    public ElezenStrings.Colour PairRequestNameColors { get; set; } = new(Foreground: 0x87D745u, Glow: 0x7A6E0Eu);
    public bool PairingSystemEnabled { get; set; } = false;
    public Dictionary<string, bool> FrostbrandPendingChanges { get; set; } = [];
    public HashSet<string> FrostbrandConsent { get; set; } = [];
    public Snowcloak.API.Dto.User.FrostbrandIntent FrostbrandIntent { get; set; }
    public Snowcloak.API.Dto.User.FrostbrandAudience FrostbrandVisibility { get; set; }
    public Snowcloak.API.Dto.User.FrostbrandAudience FrostbrandRequests { get; set; }
    public bool FrostbrandAllowIntroductions { get; set; } = true;
    public DateTimeOffset? FrostbrandIntentUntil { get; set; }
    public Dictionary<string, DateTimeOffset> FrostbrandSnoozes { get; set; } = [];
    public bool FrostbrandUseProfileCards { get; set; } = false;
    public bool FrostbrandOnlyWithProfiles { get; set; } = false;
    public string FrostbrandProfileSearch { get; set; } = string.Empty;
    public string FrostbrandRequiredTag { get; set; } = string.Empty;
    public bool RoleplayDtrEntry { get; set; } = true;
    public Dictionary<string, long> RpAdultProfileAcknowledgements { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> RpBoundaryAcknowledgements { get; set; } = new(StringComparer.Ordinal);
    public HashSet<Guid> RpEventReminders { get; set; } = [];
    public bool RemindAvailabilityExpiry { get; set; } = true;
    public bool RemindHookExpiry { get; set; } = true;
    public int RpReminderWindowMinutes { get; set; } = 30;
    public int PairRequestMinimumLevel { get; set; } = 0;
    public bool PairRequestFriendsOnly { get; set; } = false;
}
