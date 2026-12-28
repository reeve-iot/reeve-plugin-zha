using AwesomeAssertions;
using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Xunit;
using static Reeve.Plugins.Zha.Tests.TestDevices;

namespace Reeve.Plugins.Zha.Tests;

public sealed class CommandTests
{
    private static readonly ZhaDevice Bulb =
        Device(Endpoint(1, 0x010D, [ZhaClusters.OnOff, ZhaClusters.Level, ZhaClusters.Color])).With(("1/0300/400a", 0x18));

    private static List<string> Translate(ZhaDevice device, DeviceType type, params DeviceCommandValue[] values) =>
        [.. ZhaCommandTranslator.Translate(new DeviceCommand(type, values), device.Profile()).Steps.Select(step =>
            $"{step.Endpoint}/{step.Cluster:x4} {step.Command ?? $"write {step.Attribute:x4}"} {string.Join(',', step.Values)}".Trim())];

    [Fact]
    public void Brightness_switches_a_light_on_and_zero_switches_it_off()
    {
        Translate(Bulb, DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true), DeviceCommandValue.Number("light.brightness", 100))
            .Should().Equal("1/0008 move_to_level_with_on_off 254,0");
        Translate(Bulb, DeviceType.Light, DeviceCommandValue.Number("light.brightness", 0.2)).Should().Equal("1/0008 move_to_level_with_on_off 1,0");
        Translate(Bulb, DeviceType.Light, DeviceCommandValue.Number("light.brightness", 0)).Should().Equal("1/0006 off");
    }

    [Fact]
    public void Switching_off_wins_over_everything_else_in_the_command() =>
        Translate(Bulb, DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", false), DeviceCommandValue.Number("light.brightness", 80),
            DeviceCommandValue.Number("light.colorTemperature", 3000)).Should().Equal("1/0006 off");

    [Fact]
    public void A_colour_is_sent_as_coordinates() =>
        Translate(Bulb, DeviceType.Light, DeviceCommandValue.Color("light.color", new ColorValue(0, 0, 0, ColorModel.Xy, X: 0.5, Y: 0.25)))
            .Should().Equal("1/0300 move_to_color 32768,16384,0");

    [Fact]
    public void A_lamp_that_knows_only_hue_and_saturation_shows_and_takes_colours()
    {
        var lamp = Device(Endpoint(1, 0x0102, [ZhaClusters.OnOff, ZhaClusters.Level, ZhaClusters.Color])).With(("1/0300/400a", 0x01));

        Translate(lamp, DeviceType.Light, DeviceCommandValue.Color("light.color", new ColorValue(0, 255, 0))).Should().Equal("1/0300 move_to_hue_and_saturation 85,254,0");
        var color = lamp.Read<LightDevice>(("1/0006/0000", 1), ("1/0300/0000", 169), ("1/0300/0001", 254), ("1/0300/0008", 0)).Color!;
        (color.Red, color.Blue).Should().Be((0, 255));
        color.Green.Should().BeLessThan(5);
    }

    [Fact]
    public void A_channel_command_reaches_its_own_endpoint()
    {
        var relays = Device(Endpoint(1, 0x0002, [ZhaClusters.OnOff]), Endpoint(3, 0x0002, [ZhaClusters.OnOff]));

        Translate(relays, DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[3].isOn", true)).Should().Equal("3/0006 on");
        FluentActions.Invoking(() => Translate(relays, DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[2].isOn", true))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_cover_takes_open_close_stop_and_an_open_percentage()
    {
        var blind = Device(Endpoint(1, 0x0202, [ZhaClusters.WindowCovering])).With(("1/0102/0000", 8));

        Translate(blind, DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Open)).Should().Equal("1/0102 up_open");
        Translate(blind, DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop)).Should().Equal("1/0102 stop");
        Translate(blind, DeviceType.Cover, DeviceCommandValue.Number("cover.position", 100), DeviceCommandValue.Number("cover.tiltPercent", 25))
            .Should().Equal("1/0102 go_to_lift_percentage 0", "1/0102 go_to_tilt_percentage 75");
        FluentActions.Invoking(() => Translate(blind, DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Opening))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_target_temperature_sets_the_only_setpoint_the_thermostat_has()
    {
        var cooler = Device(Endpoint(1, 0x0301, [ZhaClusters.Thermostat])).With(("1/0201/001b", 0));
        var both = Device(Endpoint(1, 0x0301, [ZhaClusters.Thermostat])).With(("1/0201/001b", 4));

        Translate(cooler, DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 24.5)).Should().Equal("1/0201 write 0011 2450");
        Translate(both, DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21)).Should().Equal("1/0201 write 0012 2100");
        Translate(both, DeviceType.Climate, DeviceCommandValue.Number("climate.heatingSetpoint", 20), DeviceCommandValue.Number("climate.coolingSetpoint", 26),
            DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Cool)).Should().Equal("1/0201 write 001c 3", "1/0201 write 0012 2000", "1/0201 write 0011 2600");
    }

    [Fact]
    public void A_command_for_another_kind_of_device_is_refused() =>
        FluentActions.Invoking(() => Translate(Bulb, DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked)))
            .Should().Throw<InvalidOperationException>();
}
