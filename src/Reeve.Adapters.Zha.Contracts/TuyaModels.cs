using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Adapters.Zha.Contracts;

public static class TuyaTypes
{
    public static IReadOnlyDictionary<string, int> Codes { get; } = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["raw"] = 0, ["bool"] = 1, ["value"] = 2, ["string"] = 3, ["enum"] = 4, ["bitmap"] = 5,
    };
}

public sealed record TuyaDatapoint(
    int Dp,
    string Type,
    string Reading,
    bool Write = false,
    double Divide = 1,
    bool Invert = false,
    int Channel = 1,
    int Offset = 0,
    int Length = 0,
    IReadOnlyDictionary<string, IReadOnlyList<int>>? Values = null);

public sealed record TuyaModel(
    string Name,
    string Origin,
    string Type,
    IReadOnlyList<string> Manufacturers,
    IReadOnlyList<TuyaDatapoint> Datapoints,
    int? Clock = null,
    bool Query = false);

public sealed record TuyaModelTable(string Origin, IReadOnlyList<string> Licence, IReadOnlyList<TuyaModel> Models);

public static class TuyaModels
{
    private const string Resource = "tuya-models.json";

    private static readonly Lazy<IReadOnlyDictionary<string, TuyaModel>> ByManufacturer = new(() => Index(Table));

    private static readonly Lazy<TuyaModelTable> Loaded = new(Load);

    public static TuyaModelTable Table => Loaded.Value;

    public static TuyaModel? Of(string? manufacturer) =>
        manufacturer is not null && ByManufacturer.Value.TryGetValue(manufacturer, out var model) ? model : null;

    private static TuyaModelTable Load()
    {
        using var stream = typeof(TuyaModels).Assembly.GetManifestResourceStream(Resource)!;
        return JsonSerializer.Deserialize(stream, TuyaModelJson.Default.TuyaModelTable)!;
    }

    private static Dictionary<string, TuyaModel> Index(TuyaModelTable table) => table.Models
        .SelectMany(model => model.Manufacturers.Select(name => (name, model)))
        .ToDictionary(entry => entry.name, entry => entry.model, StringComparer.Ordinal);
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(TuyaModelTable))]
internal sealed partial class TuyaModelJson : JsonSerializerContext;
