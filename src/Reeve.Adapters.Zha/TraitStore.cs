using System.Collections.Concurrent;
using System.Text.Json;

namespace Reeve.Adapters.Zha;

internal sealed record LearnedTraits(HashSet<string> Clusters, Dictionary<string, double> Values);

internal sealed class TraitStore
{
    private readonly string _path;
    private readonly ILogger<TraitStore> _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LearnedTraits> _devices;

    public TraitStore(ZhaAdapterOptions options, ILogger<TraitStore> logger)
    {
        _path = Path.Combine(options.DataDirectory, "traits.json");
        _logger = logger;
        _devices = Load();
    }

    public IReadOnlyDictionary<string, double> ValuesOf(string ieee)
    {
        lock (_gate) return _devices.TryGetValue(ieee, out var known) ? new Dictionary<string, double>(known.Values) : [];
    }

    public bool Knows(string ieee, int endpoint, int cluster)
    {
        lock (_gate) return _devices.TryGetValue(ieee, out var known) && known.Clusters.Contains(ClusterKey(endpoint, cluster));
    }

    public void Learn(string ieee, int endpoint, int cluster, IEnumerable<KeyValuePair<string, double>> values)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(ieee, out var known)) _devices[ieee] = known = new LearnedTraits([], []);
            known.Clusters.Add(ClusterKey(endpoint, cluster));
            foreach (var (key, value) in values) known.Values[key] = value;
            Save();
        }
    }

    public void Forget(string ieee)
    {
        lock (_gate)
        {
            if (_devices.Remove(ieee)) Save();
        }
    }

    private static string ClusterKey(int endpoint, int cluster) => $"{endpoint}/{cluster:x4}";

    private Dictionary<string, LearnedTraits> Load()
    {
        if (!File.Exists(_path)) return [];
        try
        {
            var stored = JsonSerializer.Deserialize(File.ReadAllText(_path), ZhaAdapterJson.Default.DictionaryStringLearnedTraits) ?? [];
            return stored.Where(entry => entry.Value is { Clusters: not null, Values: not null }).ToDictionary();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "{Path} cannot be read; the adapter asks the devices again", _path);
            return [];
        }
    }

    private void Save()
    {
        try
        {
            var written = _path + ".new";
            File.WriteAllText(written, JsonSerializer.Serialize(_devices, ZhaAdapterJson.Default.DictionaryStringLearnedTraits));
            File.Move(written, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "{Path} cannot be written; the adapter asks the devices again after a restart", _path);
        }
    }
}
