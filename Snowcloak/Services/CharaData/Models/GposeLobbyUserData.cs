using Snowcloak.API.Data;
using Snowcloak.API.Dto.CharaData;
using System.Numerics;


namespace Snowcloak.Services.CharaData.Models;

public sealed record GposeLobbyUserData(UserData UserData)
{
    public void Reset()
    {
        RequestReapply();
        SpawnedVfxId = null;
        LastAppliedCharaDataDate = DateTime.MinValue;
    }

    internal GposePendingUpdate<WorldData> WorldUpdate { get; } = new();
    internal GposePendingUpdate<PoseData> PoseUpdate { get; } = new();

    public WorldData? WorldData
    {
        get => WorldUpdate.Value;
        set => WorldUpdate.Value = value;
    }

    public bool HasWorldDataUpdate => WorldUpdate.IsPending;

    public PoseData? FullPoseData
    {
        get => PoseUpdate.Value;
        set => PoseUpdate.Value = value;
    }

    public PoseData? ApplicablePoseData => PoseUpdate.Value;
    public bool HasPoseDataUpdate => PoseUpdate.IsPending;

    private int _characterDataUpdates;
    internal bool IsApplyingCharacterData => Volatile.Read(ref _characterDataUpdates) != 0;
    internal void BeginCharacterDataUpdate() => Interlocked.Increment(ref _characterDataUpdates);
    internal void EndCharacterDataUpdate()
    {
        RequestReapply();
        Interlocked.Decrement(ref _characterDataUpdates);
    }

    internal void RequestReapply()
    {
        PoseUpdate.RequestApply();
        WorldUpdate.RequestApply();
    }

    public Guid? SpawnedVfxId { get; set; }
    public Vector3? LastWorldPosition { get; set; }
    public Vector3? TargetWorldPosition { get; set; }
    public DateTime? UpdateStart { get; set; }
    private CharaDataDownloadDto? _charaData;
    public CharaDataDownloadDto? CharaData
    {
        get => _charaData; set
        {
            _charaData = value;
            LastUpdatedCharaData = _charaData?.UpdatedDate ?? DateTime.MaxValue;
        }
    }

    public DateTime LastUpdatedCharaData { get; private set; } = DateTime.MaxValue;
    public DateTime LastAppliedCharaDataDate { get; set; } = DateTime.MinValue;
    private nint _address;
    public nint Address
    {
        get => _address;
        set
        {
            if (_address == value) return;
            _address = value;
            RequestReapply();
        }
    }
    public string AssociatedCharaName { get; set; } = string.Empty;

    private WorldLocationDisplay _worldLocation = WorldLocationDisplay.Waiting;
    internal WorldLocationDisplay WorldLocation
    {
        get
        {
            var display = _worldLocation;
            return display.Source == WorldData ? display : WorldLocationDisplay.Waiting;
        }
    }
    public string WorldDataDescriptor => WorldLocation.Description;
    public Vector2? MapCoordinates => WorldLocation.Coordinates;
    public Lumina.Excel.Sheets.Map? Map => WorldLocation.Map;
    public HandledCharaDataEntry? HandledChara { get; set; }

    public async Task SetWorldDataDescriptor(DalamudUtilService dalamudUtilService)
    {
        var worldData = WorldData;
        var display = await WorldLocationDisplay.Create(worldData, dalamudUtilService).ConfigureAwait(false);
        if (WorldData == worldData)
            _worldLocation = display;
    }
}
