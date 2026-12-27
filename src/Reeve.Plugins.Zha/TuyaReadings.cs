using Reeve.Adapters.Zha.Contracts;
using static Reeve.Plugins.Zha.ZhaReadings;

namespace Reeve.Plugins.Zha;

internal static class TuyaReadings
{
    public const string CoverAction = "cover_action";
    public const string OpenCover = "open";
    public const string StopCover = "stop";
    public const string CloseCover = "close";

    private const string Yes = "yes";

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> Words =
        new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal)
        {
            [SystemMode] = new Dictionary<string, double> { ["off"] = 0, ["auto"] = 1, ["cool"] = 3, ["heat"] = 4 },
            [RunningState] = new Dictionary<string, double> { ["idle"] = 0, ["heat"] = 0b001, ["cool"] = 0b010 },
            [CoverAction] = new Dictionary<string, double> { [OpenCover] = 1, [StopCover] = 0, [CloseCover] = -1 },
        };

    private static readonly IReadOnlyDictionary<string, ReadingRule> Known = Rules
        .Append(new ReadingRule(ZhaClusters.Tuya, Gas, "Gas", null, ReadingUse.Flag, _ => null))
        .Append(new ReadingRule(ZhaClusters.Tuya, Open, "Open", null, ReadingUse.Primary, _ => null))
        .DistinctBy(rule => rule.Key).ToDictionary(rule => rule.Key, StringComparer.Ordinal);

    public static TuyaModel? ModelOf(ZhaDevice device) => EndpointOf(device) is null ? null : TuyaModels.Of(device.Manufacturer);

    public static IReadOnlyList<BoundReading>? Of(ZhaDevice device)
    {
        if (ModelOf(device) is not { } model || EndpointOf(device) is not { } endpoint) return null;
        return
        [
            .. model.Datapoints.Where(datapoint => datapoint.Reading != CoverAction)
                .GroupBy(datapoint => (datapoint.Reading, datapoint.Channel))
                .Select(sources => new BoundReading(
                    sources.Key.Channel == 1 ? sources.Key.Reading : $"{sources.Key.Reading}_ep{sources.Key.Channel}",
                    sources.Key.Channel,
                    RuleOf(sources.Key.Reading) with
                    {
                        Read = on => sources.Select(source => Read(source, endpoint, on.Values)).FirstOrDefault(value => value is not null),
                    })),
        ];
    }

    public static bool CanSet(TuyaModel model, string reading) => model.Datapoints.Any(datapoint => datapoint.Write && datapoint.Reading == reading);

    public static ZhaStep Set(ZhaDevice device, TuyaModel model, string reading, double value, int channel = 1) =>
        Step(device, model, reading, channel, datapoint => (datapoint.Invert ? 100 - value : value) * datapoint.Divide);

    public static ZhaStep Choose(ZhaDevice device, TuyaModel model, string reading, string word) =>
        Step(device, model, reading, 1, datapoint => datapoint.Values?.TryGetValue(word, out var raw) == true
            ? raw[0]
            : throw new InvalidOperationException($"This device cannot be commanded to '{word}'."));

    private static ZhaStep Step(ZhaDevice device, TuyaModel model, string reading, int channel, Func<TuyaDatapoint, double> toRaw)
    {
        var datapoint = model.Datapoints.FirstOrDefault(candidate => candidate.Write && candidate.Reading == reading && candidate.Channel == channel)
            ?? throw new InvalidOperationException("The device does not have the function that the command names.");
        return new ZhaStep(EndpointOf(device)!.Value, ZhaClusters.Tuya, null, datapoint.Dp, [Math.Round(toRaw(datapoint))], TuyaTypes.Codes[datapoint.Type]);
    }

    private static double? Read(TuyaDatapoint datapoint, int endpoint, IReadOnlyDictionary<string, double> values)
    {
        if (RawValue(datapoint, endpoint, values) is not { } raw) return null;
        if (datapoint.Values is { } words)
        {
            var word = words.FirstOrDefault(entry => entry.Value.Contains((int)raw)).Key;
            if (Words.TryGetValue(datapoint.Reading, out var numbers)) return word is null ? null : numbers[word];
            return word == Yes ? 1 : 0;
        }
        var number = raw / datapoint.Divide;
        return datapoint.Invert ? 100 - number : number;
    }

    private static double? RawValue(TuyaDatapoint datapoint, int endpoint, IReadOnlyDictionary<string, double> values)
    {
        if (datapoint.Length == 0)
        {
            return values.TryGetValue(ZhaAttributeKey.Of(endpoint, ZhaClusters.Tuya, datapoint.Dp), out var value) ? value : null;
        }
        var number = 0d;
        for (var position = datapoint.Offset; position < datapoint.Offset + datapoint.Length; position++)
        {
            if (!values.TryGetValue(ZhaAttributeKey.OfByte(endpoint, ZhaClusters.Tuya, datapoint.Dp, position), out var next)) return null;
            number = number * 256 + next;
        }
        return number;
    }

    private static ReadingRule RuleOf(string reading) => Known.TryGetValue(reading, out var rule)
        ? rule
        : throw new InvalidOperationException($"The table of Tuya models names the unknown reading '{reading}'.");

    private static int? EndpointOf(ZhaDevice device) =>
        ZhaDevices.ApplicationEndpoints(device).FirstOrDefault(endpoint => endpoint.Inputs.Contains(ZhaClusters.Tuya))?.Id;
}
