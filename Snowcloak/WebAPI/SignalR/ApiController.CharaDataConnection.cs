using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto.CharaData;
using Snowcloak.API.SignalR;
using Snowcloak.Services.ServerConfiguration;

namespace Snowcloak.WebAPI;

public sealed partial class ApiController
{
    internal CharaDataConnection BindCharaDataConnection(string service, string owner)
    {
        var hub = _snowHub ?? throw new OperationCanceledException("Character-data connection is unavailable.");
        var connectionId = hub.ConnectionId;
        bool IsCurrent() => IsConnected && hub.State == HubConnectionState.Connected && ReferenceEquals(hub, _snowHub)
            && string.Equals(connectionId, hub.ConnectionId, StringComparison.Ordinal)
            && string.Equals(UID, owner, StringComparison.Ordinal)
            && ServiceAddress.Equivalent(ConnectedServiceUri ?? string.Empty, service);
        if (!IsCurrent()) throw new OperationCanceledException("Character-data connection changed.");
        return new CharaDataConnection(hub, IsCurrent, Logger);
    }

    internal sealed class CharaDataConnection(HubConnection hub, Func<bool> isCurrent, ILogger logger)
    {
        public bool IsCurrent => isCurrent();
        public Task<List<CharaDataFullDto>> GetOwn() => Invoke<List<CharaDataFullDto>>(nameof(ICharaDataApi.CharaDataGetOwn));
        public Task<List<CharaDataMetaInfoDto>> GetShared() => Invoke<List<CharaDataMetaInfoDto>>(nameof(ICharaDataApi.CharaDataGetShared));
        public Task<CharaDataMetaInfoDto?> GetMetaInfo(string code) => Invoke<CharaDataMetaInfoDto?>(nameof(ICharaDataApi.CharaDataGetMetainfo), code);
        public Task<CharaDataFullDto?> Create() => Invoke<CharaDataFullDto?>(nameof(ICharaDataApi.CharaDataCreate));
        public Task<CharaDataFullDto?> Update(CharaDataUpdateDto update) => Invoke<CharaDataFullDto?>(nameof(ICharaDataApi.CharaDataUpdate), update);
        public Task<bool> Delete(string id) => Invoke<bool>(nameof(ICharaDataApi.CharaDataDelete), id);
        public Task<CharaDataFullDto?> Restore(string id) => Invoke<CharaDataFullDto?>(nameof(ICharaDataApi.CharaDataAttemptRestore), id);

        private async Task<T> Invoke<T>(string method, params object?[] arguments)
        {
            if (!IsCurrent) throw new OperationCanceledException("Character-data connection changed.");
            try { return await hub.InvokeCoreAsync<T>(method, arguments).ConfigureAwait(false); }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Character-data request failed: {method}", method);
                throw;
            }
        }
    }
}
