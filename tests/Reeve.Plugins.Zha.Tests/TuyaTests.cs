using AwesomeAssertions;
using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;
using static Reeve.Plugins.Zha.Tests.TestDevices;

namespace Reeve.Plugins.Zha.Tests;

public sealed class TuyaTests
{
    public static TheoryData<string> Manufacturers => [.. TuyaModels.Table.Models.Select(model => model.Manufacturers[0])];

    private static ZhaDevice Tuya(string manufacturer) =>
        Device(Endpoint(1, 0x0051, [ZhaClusters.Basic, ZhaClusters.Tuya])) with { Manufacturer = manufacturer, Model = "TS0601" };

    private static string Set(string manufacturer, DeviceType type, params DeviceCommandValue[] values) =>
        string.Join(' ', ZhaCommandTranslator.Translate(new DeviceCommand(type, values), Tuya(manufacturer).Profile()).Steps
            .Select(step => $"{step.Attribute}:{step.DataType}={step.Values.Single()}"));

    [Theory]
    [MemberData(nameof(Manufacturers))]
    public void Every_model_in_the_table_becomes_a_device_whose_datapoints_all_show(string manufacturer)
    {
        var model = TuyaModels.Of(manufacturer)!;
        var profile = Tuya(manufacturer).Profile();
        var raw = model.Datapoints.SelectMany(datapoint => datapoint.Length == 0
            ? [ZhaAttributeKey.Of(1, ZhaClusters.Tuya, datapoint.Dp)]
            : Enumerable.Range(datapoint.Offset, datapoint.Length).Select(position => ZhaAttributeKey.OfByte(1, ZhaClusters.Tuya, datapoint.Dp, position)));

        var (state, json) = profile.Read(raw.Distinct().ToDictionary(key => key, _ => 1d), true, null);

        profile.Description.GetType().Name.Should().Be($"Discovered{model.Type}Device");
        state!.GetType().Name.Should().Be($"{model.Type}Device");
        foreach (var reading in model.Datapoints.Select(datapoint => datapoint.Reading).Where(reading => reading != TuyaReadings.CoverAction).Distinct())
        {
            json.Should().Contain($"\"{reading}\"");
        }
        model.Datapoints.Where(datapoint => datapoint.Write).Should().OnlyContain(datapoint => datapoint.Type == "bool" || datapoint.Type == "enum" || datapoint.Type == "value");
    }

    [Fact]
    public void A_manufacturer_that_is_not_in_the_table_is_an_unknown_device() =>
        Tuya("_TZE200_unheardof").Profile().Description.Should().BeOfType<DiscoveredUnknownDevice>();

    [Fact]
    public void A_thermostat_is_read_and_set_in_its_own_words()
    {
        const string manufacturer = "_TZE200_bvu2wnxz";

        var climate = Tuya(manufacturer).Read<ClimateDevice>(("1/ef00/0002", 1), ("1/ef00/0003", 0), ("1/ef00/0004", 215), ("1/ef00/0005", 198), ("1/ef00/0023", 1));

        climate.Should().BeEquivalentTo(new
        {
            Mode = ClimateModeTokens.Heat, RunningState = ClimateRunningStateTokens.Heat, TargetTemperature = 21.5, CurrentTemperature = 19.8, BatteryLow = true,
        });
        Set(manufacturer, DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Auto), DeviceCommandValue.Number("climate.targetTemperature", 20.5))
            .Should().Be("2:4=0 4:2=205");
    }

    [Fact]
    public void A_thermostat_whose_mode_cannot_be_set_says_so()
    {
        const string manufacturer = "_TZE200_hue3yfsn";

        Tuya(manufacturer).Profile().Description.Should().BeOfType<DiscoveredClimateDevice>().Which.Mode!.IsControllable.Should().BeFalse();
        FluentActions.Invoking(() => Set(manufacturer, DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Heat)))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_dimmer_is_set_in_thousandths_and_switched_on()
    {
        var manufacturer = TuyaModels.Table.Models.First(model => model.Type == "Light").Manufacturers[0];

        Set(manufacturer, DeviceType.Light, DeviceCommandValue.Number("light.brightness", 40)).Should().Be("2:2=400 1:1=1");
        Set(manufacturer, DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", false)).Should().Be("1:1=0");
        Tuya(manufacturer).Read<LightDevice>(("1/ef00/0001", 1), ("1/ef00/0002", 400)).Brightness.Should().Be(40);
    }

    [Fact]
    public void A_cover_that_counts_backwards_is_turned_round_in_both_directions()
    {
        var model = TuyaModels.Table.Models.First(candidate => candidate.Datapoints.Any(datapoint => datapoint.Invert));

        Tuya(model.Manufacturers[0]).Read<CoverDevice>(("1/ef00/0003", 30), ("1/ef00/0002", 100)).Position.Should().Be(70, "the position reached counts before the one ordered");
        Set(model.Manufacturers[0], DeviceType.Cover, DeviceCommandValue.Number("cover.position", 70)).Should().Be("2:2=30");
        Set(model.Manufacturers[0], DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Close)).Should().Be("1:4=2");
    }

    [Fact]
    public void Voltage_and_current_are_taken_out_of_a_raw_datapoint()
    {
        var manufacturer = TuyaModels.Table.Models.First(model => model.Datapoints.Any(datapoint => datapoint.Reading == "power" && datapoint.Length > 0)).Manufacturers[0];
        byte[] phase = [0x09, 0x26, 0x00, 0x04, 0xD2, 0x00, 0x01, 0x1C];
        var readings = phase.Select((value, position) => ($"1/ef00/0006/{position:x2}", (double)value)).Append(("1/ef00/0010", 1));

        var power = Tuya(manufacturer).Read<OutletDevice>([.. readings]).Power!;

        power.Voltage.Should().Be(234.2);
        power.Current.Should().Be(1.234);
        power.Power.Should().Be(284);
    }

    [Fact]
    public void A_gang_is_switched_by_its_own_datapoint() =>
        Set("_TZE200_aqnazj70", DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[4].isOn", true)).Should().Be("4:1=1");
}
