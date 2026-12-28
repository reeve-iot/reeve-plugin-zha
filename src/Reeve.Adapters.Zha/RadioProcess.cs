using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.Adapters.Zha;

internal interface IRadioProcess : IAsyncDisposable
{
    ChannelReader<string> Lines { get; }

    Task WriteLineAsync(string line, CancellationToken cancellationToken);
}

internal interface IRadioProcessFactory
{
    IRadioProcess Start(bool newNetwork);
}

internal sealed class RadioProcessFactory(ZhaAdapterOptions options, ILogger<RadioProcess> logger) : IRadioProcessFactory
{
    private static readonly string[] NewNetworkArguments = ["new-network"];

    public IRadioProcess Start(bool newNetwork)
    {
        Directory.CreateDirectory(options.DataDirectory);
        return new RadioProcess(BuildStartInfo(options, newNetwork), logger);
    }

    internal static ProcessStartInfo BuildStartInfo(ZhaAdapterOptions options, bool newNetwork = false)
    {
        var start = new ProcessStartInfo(options.RadioExecutable,
            [options.Coordinator, options.DataDirectory, options.Channel.ToString(CultureInfo.InvariantCulture), .. newNetwork ? NewNetworkArguments : []])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var name in start.Environment.Keys.Where(IsInheritedSecret).ToList()) start.Environment.Remove(name);
        start.Environment["ZIGBEE_NETWORK_KEY"] = options.NetworkKey;
        return start;
    }

    private static bool IsInheritedSecret(string name) =>
        string.Equals(name, WorkloadSessionOptions.EnvVars.WorkloadToken, StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("NetworkKey", StringComparison.OrdinalIgnoreCase);
}

internal sealed class RadioProcess : IRadioProcess
{
    private static readonly TimeSpan GracefulStop = TimeSpan.FromSeconds(5);

    private readonly Process _process;
    private readonly ILogger _logger;
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _output;
    private readonly Task _errors;

    public RadioProcess(ProcessStartInfo start, ILogger logger)
    {
        _logger = logger;
        _process = Process.Start(start) ?? throw new InvalidOperationException("The radio process did not start.");
        _output = ReadOutputAsync();
        _errors = ReadErrorsAsync();
    }

    public ChannelReader<string> Lines => _lines.Reader;

    public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        await _process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken);
        await _process.StandardInput.FlushAsync(cancellationToken);
    }

    private async Task ReadOutputAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line) _lines.Writer.TryWrite(line);
        }
        finally
        {
            _lines.Writer.TryComplete();
        }
    }

    private async Task ReadErrorsAsync()
    {
        while (await _process.StandardError.ReadLineAsync() is { } line)
        {
            var text = line.TrimStart();
            var level = text.StartsWith("ERROR", StringComparison.Ordinal) ? LogLevel.Error
                : text.StartsWith("WARN", StringComparison.Ordinal) ? LogLevel.Warning
                : LogLevel.Information;
            if (_logger.IsEnabled(level)) _logger.Log(level, "zigbee-radio: {Line}", text);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.SafeHandle.Signal(PosixSignal.SIGTERM);
            using var deadline = new CancellationTokenSource(GracefulStop);
            await _process.WaitForExitAsync(deadline.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        await _process.WaitForExitAsync();
        await Task.WhenAll(_output, _errors);
        _process.Dispose();
    }
}
