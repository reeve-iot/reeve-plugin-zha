using System.Reflection;

namespace Reeve.Adapters.Zha.SimulatorTests;

internal static class BuildOutput
{
    public static string AdapterAssembly { get; } = Read(nameof(AdapterAssembly));

    public static string PluginAssembly { get; } = Read(nameof(PluginAssembly));

    public static string Radio { get; } = Read(nameof(Radio));

    public static string Simulator { get; } = Read(nameof(Simulator));

    private static string Read(string key) =>
        typeof(BuildOutput).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(metadata => metadata.Key == key).Value!;
}
