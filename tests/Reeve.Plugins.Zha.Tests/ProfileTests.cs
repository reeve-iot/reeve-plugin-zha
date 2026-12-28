using AwesomeAssertions;
using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;
using static Reeve.Plugins.Zha.Tests.TestDevices;

namespace Reeve.Plugins.Zha.Tests;

public sealed class ProfileTests
{
    [Theory]
    [InlineData(0x0100, 0x0104, typeof(DiscoveredLightDevice))]
    [InlineData(0x0000, 0xC05E, typeof(DiscoveredLightDevice))]
    [InlineData(0x0002, 0x0104, typeof(DiscoveredSwitchDevice))]
    [InlineData(0x0051, 0x0104, typeof(DiscoveredOutletDevice))]
    [InlineData(0x010A, 0x0104, typeof(DiscoveredOutletDevice))]
    public void An_on_off_device_is_what_its_device_id_says(int deviceId, int profile, Type expected) =>
        Device(Endpoint(1, deviceId, [ZhaClusters.OnOff], profile: profile)).Profile().Description.Should().BeOfType(expected);

    [Fact]
    public void A_wall_module_that_measures_power_is_an_outlet_because_only_an_outlet_carries_power()
    {
        var module = Device(Endpoint(1, 0x0002, [ZhaClusters.OnOff, ZhaClusters.ElectricalMeasurement])).With(("1/0b04/0604", 1), ("1/0b04/0605", 10));

        module.Profile().Description.Should().BeOfType<DiscoveredOutletDevice>().Which.PowerWatts.Should().NotBeNull();
        module.Read<OutletDevice>(("1/0006/0000", 1), ("1/0b04/050b", 125)).Power!.Power.Should().Be(12.5);
    }

    [Fact]
    public void Several_relays_are_channels_named_by_their_endpoint()
    {
        var relays = Device(Endpoint(1, 0x0002, [ZhaClusters.OnOff]), Endpoint(3, 0x0002, [ZhaClusters.OnOff]));

        relays.Profile().Description.Should().BeOfType<DiscoveredSwitchDevice>().Which.Channels.Select(channel => (channel.Index, channel.StateKey))
            .Should().Equal((1, "state"), (3, "state_ep3"));
        relays.Read<SwitchDevice>(("1/0006/0000", 0), ("3/0006/0000", 1)).Channels.Select(channel => (channel.Index, channel.IsOn)).Should().Equal((1, false), (3, true));
        relays.Read<SwitchDevice>(("3/0006/0000", 1)).Channels.Should().ContainSingle("the other relay has not reported").Which.Index.Should().Be(3);
    }

    [Fact]
    public void The_metering_cluster_counts_only_when_it_counts_electricity_and_its_scale_is_known()
    {
        var plug = Device(Endpoint(1, 0x0051, [ZhaClusters.OnOff, ZhaClusters.Metering]));
        (string, double)[] scale = [("1/0702/0301", 1), ("1/0702/0302", 3600)];

        plug.Profile().Description.Should().BeOfType<DiscoveredOutletDevice>().Which.EnergyKWh.Should().BeNull("the scale is unknown");
        plug.With([.. scale, ("1/0702/0300", 1)]).Profile().Description.Should().BeOfType<DiscoveredOutletDevice>().Which.EnergyKWh.Should().BeNull("unit 1 is cubic metres");
        var metered = plug.With([.. scale, ("1/0702/0300", 0)]);
        var power = metered.Read<OutletDevice>(("1/0006/0000", 1), ("1/0702/0000", 7200), ("1/0702/0400", 360)).Power!;
        power.Energy.Should().Be(2000);
        power.Power.Should().Be(100);
    }

    [Fact]
    public void Power_comes_from_the_electrical_measurement_when_a_plug_has_both()
    {
        var plug = Device(Endpoint(1, 0x0051, [ZhaClusters.OnOff, ZhaClusters.Metering, ZhaClusters.ElectricalMeasurement]))
            .With(("1/0702/0300", 0), ("1/0702/0301", 1), ("1/0702/0302", 1000), ("1/0b04/0604", 1), ("1/0b04/0605", 1));

        plug.Read<OutletDevice>(("1/0006/0000", 1), ("1/0702/0400", 5), ("1/0b04/050b", 42)).Power!.Power.Should().Be(42);
    }

    [Theory]
    [InlineData(0x000D, nameof(SensorDevice.MotionDetected))]
    [InlineData(0x0015, nameof(SensorDevice.ContactOpen))]
    [InlineData(0x002A, nameof(SensorDevice.LeakDetected))]
    [InlineData(0x002D, nameof(SensorDevice.VibrationDetected))]
    public void An_alarm_zone_reports_what_its_type_watches(int zoneType, string property)
    {
        var zone = Device(Endpoint(1, 0x0402, [ZhaClusters.IasZone])) with { ZoneType = zoneType };

        bool? Reading(double status) => (bool?)typeof(SensorDevice).GetProperty(property)!.GetValue(zone.Read<SensorDevice>(("1/0500/0002", status)));
        Reading(0b0001).Should().BeTrue();
        Reading(0b0010).Should().BeTrue();
        Reading(0b1100).Should().BeFalse();
        zone.Read<SensorDevice>(("1/0500/0002", 0b1100)).Should().BeEquivalentTo(new { TamperDetected = true, BatteryLow = true });
    }

    [Fact]
    public void A_smoke_zone_is_a_detector()
    {
        var detector = Device(Endpoint(1, 0x0402, [ZhaClusters.IasZone, ZhaClusters.Power])) with { ZoneType = 0x0028 };

        detector.Profile().Description.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>();
        detector.Read<SmokeCoDetectorDevice>(("1/0500/0002", 1), ("1/0001/0021", 150)).Should().BeEquivalentTo(new { SmokeDetected = true, CoDetected = (bool?)null, BatteryLevel = 75d });
    }

    [Fact]
    public void A_zone_of_an_unknown_type_is_not_given_a_meaning()
    {
        var zone = Device(Endpoint(1, 0x0402, [ZhaClusters.IasZone])) with { ZoneType = 0x0115 };

        zone.Profile().Description.Should().BeOfType<DiscoveredUnknownDevice>().Which.UnmappedProperties!.Select(property => property.Key)
            .Should().Contain("alarm");
    }

    [Fact]
    public void Measurements_arrive_in_the_units_of_the_canonical_model()
    {
        var sensor = Device(Endpoint(1, 0x0302,
            [ZhaClusters.Temperature, ZhaClusters.Humidity, ZhaClusters.Pressure, ZhaClusters.Illuminance, ZhaClusters.Occupancy, ZhaClusters.CarbonDioxide, ZhaClusters.Flow]));

        sensor.Read<SensorDevice>(("1/0402/0000", -505), ("1/0405/0000", 5512), ("1/0403/0000", 1013), ("1/0400/0000", 20001), ("1/0406/0000", 1),
            ("1/040d/0000", 0.000612), ("1/0404/0000", 25)).Should().BeEquivalentTo(new
        {
            Temperature = -5.05, Humidity = 55.12, Pressure = 1013d, Illuminance = 100d, OccupancyDetected = true, Co2 = 612d, Flow = 2.5,
            MotionDetected = (bool?)null,
        });
    }

    [Fact]
    public void A_second_sensor_of_the_same_kind_stays_visible_beside_the_first()
    {
        var probe = Device(Endpoint(1, 0x0302, [ZhaClusters.Temperature]), Endpoint(2, 0x0302, [ZhaClusters.Temperature]));

        var state = probe.Read<SensorDevice>(("1/0402/0000", 2000), ("2/0402/0000", -1800));
        state.Temperature.Should().Be(20);
        state.UnmappedProperties.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Key = "temperature_ep2", CurrentValue = "-18", Unit = "°C" });
    }

    [Fact]
    public void A_light_shows_colour_or_white_but_never_both()
    {
        var bulb = Device(Endpoint(1, 0x010D, [ZhaClusters.OnOff, ZhaClusters.Level, ZhaClusters.Color])).With(("1/0300/400a", 0x18));
        (string, double)[] state = [("1/0006/0000", 1), ("1/0300/0003", 45914), ("1/0300/0004", 19615), ("1/0300/0007", 250)];

        var white = bulb.Read<LightDevice>([.. state, ("1/0300/0008", 2)]);
        white.ColorTemperature.Should().Be(4000);
        white.Color.Should().BeNull();
        var red = bulb.Read<LightDevice>([.. state, ("1/0300/0008", 1)]);
        red.ColorTemperature.Should().BeNull();
        red.Color.Should().BeEquivalentTo(new { Red = 255, Model = ColorModel.Xy });
        red.Color!.Green.Should().BeLessThan(40);
    }

    [Fact]
    public void A_white_bulb_offers_no_colour() =>
        Device(Endpoint(1, 0x010C, [ZhaClusters.OnOff, ZhaClusters.Level, ZhaClusters.Color])).With(("1/0300/400a", 0x10)).Profile().Description
            .Should().BeOfType<DiscoveredLightDevice>().Which.Color.Should().BeNull();

    [Fact]
    public void Nothing_is_published_for_a_light_whose_state_is_unknown() =>
        Device(Endpoint(1, 0x0101, [ZhaClusters.OnOff, ZhaClusters.Level])).Read<LightDevice>(("1/0008/0000", 100)).Should().BeNull();

    [Fact]
    public void A_heat_pump_offers_both_setpoints_and_the_automatic_mode()
    {
        var pump = Device(Endpoint(1, 0x0301, [ZhaClusters.Thermostat])).With(("1/0201/001b", 4));

        pump.Profile().Description.Should().BeOfType<DiscoveredClimateDevice>().Which.Mode!.AllowedValues.Should().Contain(ClimateModeTokens.Auto);
        pump.Read<ClimateDevice>(("1/0201/0000", 1980), ("1/0201/0011", 2500), ("1/0201/0012", 2000), ("1/0201/001c", 1), ("1/0201/0029", 0b10)).Should()
            .BeEquivalentTo(new { CurrentTemperature = 19.8, HeatingSetpoint = 20d, CoolingSetpoint = 25d, TargetTemperature = 20d, Mode = ClimateModeTokens.Auto, RunningState = ClimateRunningStateTokens.Cool });
    }

    [Fact]
    public void Endpoints_of_other_profiles_are_left_out() =>
        Device(Endpoint(242, 0x0061, [ZhaClusters.OnOff], profile: 0xA1E0)).Profile().Description.Should().BeOfType<DiscoveredUnknownDevice>();

    [Theory]
    [InlineData(200, 100, 0, 30, 100)]
    [InlineData(200, 0, 100, 330, 100)]
    [InlineData(100, 200, 100, 120, 50)]
    [InlineData(0, 100, 200, 210, 100)]
    [InlineData(80, 80, 80, 0, 0)]
    public void A_colour_has_the_hue_of_its_highest_channel(int red, int green, int blue, double hue, double saturation)
    {
        var actual = ColorConversion.ToHue((byte)red, (byte)green, (byte)blue);

        actual.Hue.Should().BeApproximately(hue, 1e-9);
        actual.Saturation.Should().BeApproximately(saturation, 1e-9);
    }

    [Fact]
    public void A_colour_survives_the_way_to_the_device_and_back()
    {
        foreach (var (red, green, blue) in new[] { (255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 128, 0), (255, 255, 255) })
        {
            var (x, y) = ColorConversion.ToXy((byte)red, (byte)green, (byte)blue);
            var (backRed, backGreen, backBlue) = ColorConversion.ToRgb(x, y);
            ((int)backRed).Should().BeCloseTo(red, 2);
            ((int)backGreen).Should().BeCloseTo(green, 2);
            ((int)backBlue).Should().BeCloseTo(blue, 2);
        }
    }
}
