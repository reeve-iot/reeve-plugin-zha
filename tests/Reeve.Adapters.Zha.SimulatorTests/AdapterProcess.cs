namespace Reeve.Adapters.Zha.SimulatorTests;

internal sealed class AdapterProcess : IAsyncDisposable
{
    private const string ImageVariable = "ZHA_ADAPTER_IMAGE";
    private const string NetworkKeyVariable = "Zha__NetworkKey";

    private readonly Func<ChildProcess> _start;
    private readonly string? _container;
    private readonly DirectoryInfo _data;
    private readonly Dictionary<string, string> _environment;
    private ChildProcess _process;

    private AdapterProcess(Func<ChildProcess> start, string? container, DirectoryInfo data, Dictionary<string, string> environment)
    {
        _environment = environment;
        _start = start;
        _container = container;
        _data = data;
        _process = start();
    }

    public IReadOnlyList<string> Output => _process.Output;

    public static AdapterProcess Start(string port, Uri gatewayUrl, Guid instanceId, string networkKey, Action changed)
    {
        var data = Directory.CreateTempSubdirectory("zha-adapter-");
        var environment = new Dictionary<string, string>
        {
            ["REEVE_GATEWAY_URL"] = gatewayUrl.ToString(),
            ["REEVE_WORKLOAD_TOKEN"] = "simulator-workload-token",
            ["REEVE_INSTANCE_ID"] = instanceId.ToString(),
            ["REEVE_SPEC_HASH"] = "sha256:simulator",
            [SimulatedCoordinator.IsInTheNetwork ? "Zha__NetworkAddress" : "Zha__SerialPort"] = port,
            [NetworkKeyVariable] = networkKey,
            ["Zha__TimeZone"] = "Asia/Tokyo",
            ["ZIGBEE_WATCH_SECONDS"] = "5",
        };

        if (Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } image)
        {
            var container = $"zha-adapter-{instanceId:N}";
            string[] arguments =
            [
                "run", "--rm", "--name", container, "--network", "host", "--volume", "/dev/pts:/dev/pts", "--volume", $"{data.FullName}:/var/lib/zha",
                .. environment.Keys.SelectMany(name => new[] { "--env", name }), image,
            ];
            return new AdapterProcess(() => ChildProcess.Start("docker", arguments, environment, _ => changed()), container, data, environment);
        }

        environment["Zha__RadioExecutable"] = BuildOutput.Radio;
        environment["Zha__DataDirectory"] = data.FullName;
        return new AdapterProcess(() => ChildProcess.Start("dotnet", [BuildOutput.AdapterAssembly], environment, _ => changed()), null, data, environment);
    }

    public async Task<IReadOnlyList<byte[]>> FilesAsync()
    {
        if (_container is null) return [.. _data.GetFiles("*", SearchOption.AllDirectories).Select(file => File.ReadAllBytes(file.FullName))];
        await using var reading = ChildProcess.Start("docker",
            ["exec", "--user", "0", _container, "sh", "-c", "for file in $(find /var/lib/zha -type f); do base64 -w 0 $file; echo; done"],
            new Dictionary<string, string>(), _ => { });
        await reading.WaitForExitAsync();
        return [.. reading.Output.Select(Convert.FromBase64String)];
    }

    public Task RestartAsync(string networkKey)
    {
        _environment[NetworkKeyVariable] = networkKey;
        return RestartAsync();
    }

    public async Task RestartAsync()
    {
        var (command, arguments) = _container is null
            ? ("kill", new[] { "-TERM", _process.Id.ToString() })
            : ("docker", ["stop", _container]);
        await using (var stop = ChildProcess.Start(command, arguments, new Dictionary<string, string>(), _ => { })) await stop.WaitForExitAsync();
        await _process.WaitForExitAsync();
        await _process.DisposeAsync();
        _process = _start();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await using var removal = ChildProcess.Start("docker", ["rm", "--force", _container], new Dictionary<string, string>(), _ => { });
            await removal.WaitForExitAsync();
        }
        await _process.DisposeAsync();
        if (_container is null) _data.Delete(recursive: true);
    }
}
