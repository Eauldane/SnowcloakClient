using Snowcloak.API.SignalR;
using MessagePack;
using MessagePack.SignalR;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Snowcloak.Services.Mediator;
using Snowcloak.Services.ServerConfiguration;
using Snowcloak.WebAPI.SignalR.Utils;
using System.Text.Json;

namespace Snowcloak.WebAPI.SignalR;

public class HubFactory : MediatorSubscriberBase
{
    private readonly ILoggerProvider _loggingProvider;
    private readonly ServerRegistry _serverConfigurationManager;
    private readonly TokenProvider _tokenProvider;
    private HubConnection? _instance;
    private string _cachedConfigFor = string.Empty;
    private HubConnectionConfig? _cachedConfig;
    private bool _isDisposed = false;
    public string? ServiceUri { get; private set; }

    public HubFactory(ILogger<HubFactory> logger, SnowMediator mediator,
        ServerRegistry serverConfigurationManager,
        TokenProvider tokenProvider, ILoggerProvider pluginLog) : base(logger, mediator)
    {
        _serverConfigurationManager = serverConfigurationManager;
        _tokenProvider = tokenProvider;
        _loggingProvider = pluginLog;
    }

    public async Task DisposeHubAsync()
    {
        if (_instance == null || _isDisposed) return;

        Logger.LogDebug("Disposing current HubConnection");

        _isDisposed = true;

        _instance.Closed -= HubOnClosed;
        _instance.Reconnecting -= HubOnReconnecting;
        _instance.Reconnected -= HubOnReconnected;

        await _instance.StopAsync().ConfigureAwait(false);
        await _instance.DisposeAsync().ConfigureAwait(false);

        _instance = null;
        ServiceUri = null;

        Logger.LogDebug("Current HubConnection disposed");
    }

    public async Task<HubConnection> GetOrCreate(CancellationToken ct)
    {
        if (!_isDisposed && _instance != null) return _instance;

        var service = _serverConfigurationManager.CurrentApiUrl;
        var config = await ResolveHubConfig().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ServiceAddress.Equivalent(service, _serverConfigurationManager.CurrentApiUrl))
            throw new OperationCanceledException("Service changed while preparing the connection.");
        _cachedConfig = config;
        _cachedConfigFor = service;
        var hub = BuildHubConnection(config, ct);
        ServiceUri = service;
        return hub;
    }

    private async Task<HubConnectionConfig> ResolveHubConfig()
    {
        var stapledWellKnown = _tokenProvider.GetStapledWellKnown(new Uri(_serverConfigurationManager.CurrentApiUrl));

        HubConnectionConfig defaultConfig;

        if (_cachedConfig != null && _serverConfigurationManager.CurrentApiUrl.Equals(_cachedConfigFor, StringComparison.Ordinal))
        {
            defaultConfig = _cachedConfig;
        }
        else
        {
            defaultConfig = new HubConnectionConfig
            {
                HubUrl = _serverConfigurationManager.CurrentApiUrl.TrimEnd('/') + ISnowHub.Path,
                Transports = []
            };
        }

        string jsonResponse;

        if (stapledWellKnown != null)
        {
            jsonResponse = stapledWellKnown;
            Logger.LogTrace("Using stapled hub config for {url}", _serverConfigurationManager.CurrentApiUrl);
        }
        else
        {
            Logger.LogTrace("No stapled hub config for {url}; using default hub config", _serverConfigurationManager.CurrentApiUrl);
            return defaultConfig;
        }

        try
        {
            var config = JsonSerializer.Deserialize<HubConnectionConfig>(jsonResponse);

            if (config == null)
                return defaultConfig;

            if (string.IsNullOrEmpty(config.ApiUrl))
                config.ApiUrl = defaultConfig.ApiUrl;

            if (string.IsNullOrEmpty(config.HubUrl))
                config.HubUrl = defaultConfig.HubUrl;

            config.Transports ??= defaultConfig.Transports ?? [];

            return config;
        }

        catch (JsonException ex)
        {
            Logger.LogWarning(ex, "Invalid JSON in stapled hub config response");
            return defaultConfig;
        }
    }

    private HubConnection BuildHubConnection(HubConnectionConfig hubConfig, CancellationToken ct)
    {
        Logger.LogDebug("Building new HubConnection");

        _instance = new HubConnectionBuilder()
            .WithUrl(hubConfig.HubUrl, options =>
            {
                var transports =  hubConfig.TransportType;
                options.AccessTokenProvider = () => _tokenProvider.GetOrUpdateToken(ct);
                options.SkipNegotiation = hubConfig.SkipNegotiation && (transports == HttpTransportType.WebSockets);
                options.Transports = transports;
            })
            .AddMessagePackProtocol(opt =>
            {
                opt.SerializerOptions = new MessagePackSerializerOptions(new MessagePackFormatterResolver(MessagePackFormatterFactory.Default)
                {
                    ValidateNullableAnnotations = false,
                    ValidateRequiredMembers = false,
                });
            })
            .WithAutomaticReconnect(new ForeverRetryPolicy(Mediator))
            .ConfigureLogging(a =>
            {
                a.ClearProviders().AddProvider(_loggingProvider);
                a.SetMinimumLevel(LogLevel.Information);
                a.AddFilter("Microsoft.AspNetCore.SignalR.Client.HubConnection", LogLevel.Critical);
                a.AddFilter("Microsoft.AspNetCore.Http.Connections.Client.HttpConnection", LogLevel.Critical);
            })
            .Build();

        _instance.Closed += HubOnClosed;
        _instance.Reconnecting += HubOnReconnecting;
        _instance.Reconnected += HubOnReconnected;

        _isDisposed = false;

        return _instance;
    }

    private Task HubOnClosed(Exception? arg)
    {
        Mediator.Publish(new HubClosedMessage(arg));
        return Task.CompletedTask;
    }

    private Task HubOnReconnected(string? arg)
    {
        Mediator.Publish(new HubReconnectedMessage(arg));
        return Task.CompletedTask;
    }

    private Task HubOnReconnecting(Exception? arg)
    {
        Mediator.Publish(new HubReconnectingMessage(arg));
        return Task.CompletedTask;
    }
}
