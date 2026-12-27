using System.Collections.Concurrent;
using System.Diagnostics;

namespace Reeve.Adapters.Zha.SimulatorTests;

internal sealed class ChildProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();

    private bool _disposed;

    private ChildProcess(Process process) => _process = process;

    public IReadOnlyList<string> Output => _output.ToArray();

    public int Id => _process.Id;

    public StreamWriter Input => _process.StandardInput;

    public static ChildProcess Start(
        string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string> environment, Action<string> onLine)
    {
        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var (name, value) in environment) startInfo.Environment[name] = value;

        var child = new ChildProcess(new Process { StartInfo = startInfo });
        void Receive(object sender, DataReceivedEventArgs received)
        {
            if (received.Data is not { } line) return;
            child._output.Enqueue(line);
            onLine(line);
        }
        child._process.OutputDataReceived += Receive;
        child._process.ErrorDataReceived += Receive;
        child._process.Start();
        child._process.BeginOutputReadLine();
        child._process.BeginErrorReadLine();
        return child;
    }

    public Task WaitForExitAsync() => _process.WaitForExitAsync();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, true)) return;
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync();
        _process.Dispose();
    }
}
