using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.Zha.Contracts;

namespace Reeve.Adapters.Zha;

internal sealed class SessionBridge(
    ZhaAdapterOptions options,
    RadioLink radio,
    ZigbeeNetwork network,
    ILogger<SessionBridge> logger,
    TimeProvider time,
    IWorkloadClientTransportFactory? transports = null) : BackgroundService, IWorkloadSessionOwner, IReevePublisher
{
    private volatile WorkloadSessionClient? _client;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var session = BuildSessionOptions();
        await using var client = new WorkloadSessionClient(
            session, transports ?? new ClientWebSocketTransportFactory(session.GatewayUrl, ReadWorkloadToken), this);
        _client = client;
        network.Publisher = this;
        try
        {
            await Task.WhenAll(
                client.RunAsync(stoppingToken),
                radio.RunAsync(network.Receive, ReportStatus, stoppingToken),
                network.WatchAsync(stoppingToken));
        }
        finally
        {
            network.Stop();
        }
    }

    public void Publish(DiscoveredDeviceMessage device) => _client?.PublishAsync(device);

    public void Publish(DeviceStateMessage state) => _client?.PublishAsync(state);

    public ValueTask<SnapshotPayload> BuildSnapshotAsync(CancellationToken cancellationToken) => ValueTask.FromResult(network.BuildSnapshot());

    public async ValueTask<AdapterCommandResponse> HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        try
        {
            return command.CommandKind switch
            {
                ZhaCommandKinds.Device when JsonSerializer.Deserialize(command.PayloadJson ?? "null", ZhaAdapterJson.Default.ZhaDeviceCommand) is { } request =>
                    Answer(command, await network.SendAsync(request, cancellationToken)),
                ZhaCommandKinds.Control when JsonSerializer.Deserialize(command.PayloadJson ?? "null", ZhaAdapterJson.Default.ZhaControl) is { } request =>
                    request is { Action: ZhaControlActions.PairingStatus, FlowId: { } flow }
                        ? AnswerPairing(command, network.Pairing.StatusFor(flow))
                        : Answer(command, await network.ControlAsync(request, cancellationToken)),
                _ => Answer(command, new CommandOutcome(ZhaErrorCodes.InvalidRequest, $"The adapter does not know the command '{command.CommandKind}'.")),
            };
        }
        catch (JsonException ex)
        {
            return Answer(command, new CommandOutcome(ZhaErrorCodes.InvalidRequest, ex.Message));
        }
    }

    private static AdapterCommandResponse Answer(AdapterCommand command, CommandOutcome outcome) => new(
        command.CorrelationId,
        outcome.ErrorCode is null,
        outcome.ErrorCode,
        outcome.Message,
        outcome.Device is { } device ? JsonSerializer.Serialize(device, ZhaAdapterJson.Default.ZhaDevice) : null);

    private static AdapterCommandResponse AnswerPairing(AdapterCommand command, ZhaPairingStatus? status) => status is null
        ? Answer(command, new CommandOutcome(ZhaErrorCodes.ForeignPairing, "This pairing is not running."))
        : new AdapterCommandResponse(command.CorrelationId, true, PayloadJson: JsonSerializer.Serialize(status, ZhaAdapterJson.Default.ZhaPairingStatus));

    private void ReportStatus()
    {
        network.StatusChanged();
        if (radio.Status is not { } status) return;
        _client?.PublishAsync(new AdapterHealthMessage(
            ZhaAdapterType.Value,
            options.InstanceId,
            status.Ready ? AdapterStatus.Online : AdapterStatus.Degraded,
            ProtocolConstants.Version,
            ["input"],
            status.Error,
            time.GetUtcNow()));
    }

    private WorkloadSessionOptions BuildSessionOptions()
    {
        if (!Uri.TryCreate(options.GatewayUrl, UriKind.Absolute, out var gateway) || gateway.Scheme is not ("ws" or "wss"))
        {
            logger.LogCritical("REEVE_GATEWAY_URL is not an absolute ws:// or wss:// address");
            throw new InvalidOperationException("REEVE_GATEWAY_URL must be an absolute ws:// or wss:// address.");
        }
        return new WorkloadSessionOptions
        {
            GatewayUrl = gateway,
            WorkloadToken = options.WorkloadToken,
            InstanceId = options.InstanceId,
            AppVersion = options.AppVersion,
            SpecHash = options.SpecHash,
            ApiSchema = options.ApiSchema,
            Protocol = new ProtocolRange(ProtocolConstants.Version, ProtocolConstants.Version),
        };
    }

    private string ReadWorkloadToken() =>
        Environment.GetEnvironmentVariable(WorkloadSessionOptions.EnvVars.WorkloadToken) is { Length: > 0 } live ? live : options.WorkloadToken;
}
