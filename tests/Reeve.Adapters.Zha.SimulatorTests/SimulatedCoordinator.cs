using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Adapters.Zha.SimulatorTests;

public sealed class SimulatedCoordinator : IAsyncDisposable
{
    private const string KindVariable = "ZHA_SIMULATED_COORDINATOR";

    private readonly ChildProcess _process;
    private readonly DirectoryInfo _storage;

    private SimulatedCoordinator(ChildProcess process, DirectoryInfo storage, string port, int control)
    {
        (_process, _storage, Port, ControlPort) = (process, storage, port, control);
    }

    public static string Kind { get; } = Environment.GetEnvironmentVariable(KindVariable) is { Length: > 0 } kind ? kind : "z-stack";

    public static bool IsInTheNetwork { get; } = Environment.GetEnvironmentVariable("ZHA_SIMULATED_CONNECTION") == "network";

    public string Port { get; }

    private int ControlPort { get; }

    public IReadOnlyList<string> Output => _process.Output;

    public static async Task<SimulatedCoordinator> StartAsync(CancellationToken cancellationToken, string? kind = null)
    {
        var storage = Directory.CreateTempSubdirectory("zigbee-coordinator-");
        var ready = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = ChildProcess.Start("python3",
            [Path.Combine(BuildOutput.Simulator, "coordinator.py"), Path.Combine(BuildOutput.Simulator, "network.json"), "--storage", Path.Combine(storage.FullName, "nv.json"), "--coordinator", kind ?? Kind, .. IsInTheNetwork ? new[] { "--network" } : []],
            new Dictionary<string, string>(), line =>
            {
                if (line.StartsWith('{')) ready.TrySetResult(JsonNode.Parse(line)!);
            });
        var endpoints = await ready.Task.WaitAsync(cancellationToken);
        return new SimulatedCoordinator(process, storage, (string)endpoints["port"]!, (int)endpoints["control"]!);
    }

    public async Task<JsonNode> AskAsync(object request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", ControlPort);
        await using var stream = client.GetStream();
        await using var writer = new StreamWriter(stream) { AutoFlush = true };
        using var reader = new StreamReader(stream);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request));
        return JsonNode.Parse((await reader.ReadLineAsync())!)!;
    }

    public Task SetAsync(string ieee, int cluster, int attribute, long value) =>
        AskAsync(new { action = "set", ieee, cluster = cluster.ToString("x4"), attribute = attribute.ToString("x4"), value });

    public Task SetDatapointAsync(string ieee, int number, int value) => AskAsync(new { action = "datapoint", ieee, number, value });

    public Task SendAsync(string ieee, int cluster, int command, string body = "", bool server = false) =>
        AskAsync(new { action = "send", ieee, cluster = cluster.ToString("x4"), command, body, server });

    public Task SilenceAsync(string ieee, bool value) => AskAsync(new { action = "silent", ieee, value });

    public Task CutConnectionInTheNextFrameAsync() => AskAsync(new { action = "cut" });

    public Task RestartAsync() => AskAsync(new { action = "restart" });

    public async Task<TcpClient> ConnectAnotherClientAsync()
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPEndPoint.Parse(Port));
        return client;
    }

    public Task EraseAsync() => AskAsync(new { action = "erase" });

    public Task ChangePanIdAsync() => AskAsync(new { action = "move" });

    public Task DenyItsNetworkOnceAsync() => AskAsync(new { action = "deny" });

    public async Task<int> ChangesAsync() => (int)(await AskAsync(new { action = "state" }))["changes"]!;

    public Task OccupyItsPanIdAsync() => AskAsync(new { action = "occupy" });

    public Task RewindItsFrameCounterAsync() => AskAsync(new { action = "rewind" });

    public Task MuteAsync() => AskAsync(new { action = "mute" });

    public Task RejoinAsync(string ieee) => AskAsync(new { action = "rejoin", ieee });

    public Task LeaveAndReturnAsync(string ieee) => AskAsync(new { action = "return", ieee });

    public Task LeaveAsync(string ieee) => AskAsync(new { action = "leave", ieee });

    public Task CollideAsync(string ieee, bool value) => AskAsync(new { action = "collide", ieee, value });

    public async Task<bool> JoinAsync(string ieee) => (bool)(await AskAsync(new { action = "join", ieee }))["ok"]!;

    public Task DamageAsync(int frames) => AskAsync(new { action = "damage", frames });

    public Task RefuseAsync(string ieee, int? status) => AskAsync(new { action = "refuse", ieee, value = status });

    public async Task<JsonNode> DeviceAsync(string ieee) =>
        (await AskAsync(new { action = "state" }))["devices"]!.AsArray().Single(device => (string)device!["ieee"]! == ieee)!;

    public async Task<string> AskTimeAsync(string ieee) =>
        (string)(await AskAsync(new { action = "time", ieee }).WaitAsync(TimeSpan.FromSeconds(20)))["time"]!;

    public async Task<bool> IsOpenAsync() => (bool)(await AskAsync(new { action = "state" }))["permit"]!;

    public async Task UnplugAsync() => await _process.DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        await _process.DisposeAsync();
        _storage.Delete(recursive: true);
    }
}
