using System.Buffers.Binary;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Adapters.Zha.SimulatorTests;

[Collection(SimulationCollection.Name)]
public sealed class DeviceTests(ZigbeeSimulation simulation)
{
    [Fact]
    public async Task A_metering_plug_switches_and_measures_in_real_units()
    {
        await simulation.DiscoveredAsync<DiscoveredOutletDevice>(Devices.Plug);
        await simulation.CommandAsync(Devices.Plug, DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", true));
        await simulation.StateAsync<OutletDevice>(Devices.Plug, plug => plug.Channels.Single().IsOn);

        await simulation.Coordinator.SetAsync(Devices.Plug, 0x0B04, 0x050B, 605);

        var measured = await simulation.StateAsync<OutletDevice>(Devices.Plug, plug => plug.Power?.Power == 60.5);
        measured.Power!.Voltage.Should().Be(230);
        measured.Power.Energy.Should().BeApproximately(123456, 0.001);
        measured.Power.Current.Should().BeNull("the plug has no current reading");
    }

    [Fact]
    public async Task A_command_the_device_refuses_fails_and_leaves_the_state_as_the_device_reports_it()
    {
        await simulation.StateAsync<LightDevice>(Devices.Bulb, _ => true);
        await simulation.CommandAsync(Devices.Bulb, DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", false));
        await simulation.StateAsync<LightDevice>(Devices.Bulb, light => !light.IsOn);
        await simulation.Coordinator.RefuseAsync(Devices.Bulb, 0x01);
        try
        {
            var refused = () => simulation.CommandAsync(Devices.Bulb, DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true));
            await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*refused*");
        }
        finally
        {
            await simulation.Coordinator.RefuseAsync(Devices.Bulb, null);
        }
        ((LightDevice)simulation.LastState(Devices.Bulb)!).IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_bulb_takes_brightness_and_colour_temperature()
    {
        var bulb = await simulation.DiscoveredAsync<DiscoveredLightDevice>(Devices.Bulb);
        bulb.ColorTemperature.Should().BeEquivalentTo(new { MinValue = 2000d, MaxValue = 6536d, IsControllable = true });
        bulb.Color.Should().NotBeNull();

        await simulation.CommandAsync(Devices.Bulb, DeviceType.Light,
            DeviceCommandValue.Number("light.brightness", 50), DeviceCommandValue.Number("light.colorTemperature", 4000));

        var lit = await simulation.StateAsync<LightDevice>(Devices.Bulb, light => light is { IsOn: true, Brightness: 50, ColorTemperature: 4000 });
        lit.Color.Should().BeNull("the bulb shows a white tone");
    }

    [Fact]
    public async Task A_tuya_sensor_that_must_be_asked_tells_its_datapoints_after_it_joined()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(Devices.TuyaClimate);

        await simulation.StateAsync<SensorDevice>(Devices.TuyaClimate, sensor => sensor is { Temperature: -5.3, Humidity: 61, BatteryLow: false });
    }

    [Fact]
    public async Task A_tuya_switch_confirms_a_command_with_its_datapoint()
    {
        await simulation.DiscoveredAsync<DiscoveredSwitchDevice>(Devices.TuyaSwitch);
        await simulation.Coordinator.SetDatapointAsync(Devices.TuyaSwitch, 2, 1);
        await simulation.StateAsync<SwitchDevice>(Devices.TuyaSwitch, relay => relay.Channels.Any(channel => channel is { Index: 2, IsOn: true }));

        await simulation.CommandAsync(Devices.TuyaSwitch, DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[3].isOn", true));

        ((int)(await simulation.Coordinator.DeviceAsync(Devices.TuyaSwitch))["datapoints"]!["3"]!).Should().Be(1);
        await simulation.StateAsync<SwitchDevice>(Devices.TuyaSwitch, relay => relay.Channels.Any(channel => channel is { Index: 3, IsOn: true }));
    }

    [Fact]
    public async Task A_tuya_thermostat_reports_takes_a_setpoint_and_gets_the_time()
    {
        var described = await simulation.DiscoveredAsync<DiscoveredClimateDevice>(Devices.TuyaThermostat);
        described.Mode!.AllowedValues.Should().Contain(ClimateModeTokens.Auto);
        await simulation.Coordinator.SetDatapointAsync(Devices.TuyaThermostat, 5, 187);
        await simulation.StateAsync<ClimateDevice>(Devices.TuyaThermostat, climate => climate.CurrentTemperature == 18.7);

        await simulation.CommandAsync(Devices.TuyaThermostat, DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 22.5));

        await simulation.StateAsync<ClimateDevice>(Devices.TuyaThermostat, climate => climate.TargetTemperature == 22.5);
        var time = Convert.FromHexString(await simulation.Coordinator.AskTimeAsync(Devices.TuyaThermostat));
        var (universal, local) = (BinaryPrimitives.ReadUInt32BigEndian(time.AsSpan(2)), BinaryPrimitives.ReadUInt32BigEndian(time.AsSpan(6)));
        TimeSpan.FromSeconds(local - universal).Should().Be(TimeSpan.FromHours(9), "the adapter runs with the time zone of Tokyo");
    }

    [Fact]
    public async Task A_sleepy_sensor_reports_climate_and_battery()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(Devices.Climate);
        await simulation.Coordinator.SetAsync(Devices.Climate, 0x0402, 0x0000, -1234);

        var reading = await simulation.StateAsync<SensorDevice>(Devices.Climate, sensor => sensor.Temperature == -12.34);
        reading.Humidity.Should().Be(48.7);
        reading.BatteryLevel.Should().Be(90);
    }

    [Fact]
    public async Task A_value_the_sensor_marks_invalid_is_unknown_instead_of_the_last_one()
    {
        await simulation.Coordinator.SetAsync(Devices.Climate, 0x0405, 0x0000, 5000);
        await simulation.StateAsync<SensorDevice>(Devices.Climate, sensor => sensor.Humidity == 50);
        await simulation.Coordinator.SetAsync(Devices.Climate, 0x0405, 0x0000, 0xFFFF);
        await simulation.StateAsync<SensorDevice>(Devices.Climate, sensor => sensor.Humidity is null);
        await simulation.Coordinator.SetAsync(Devices.Climate, 0x0405, 0x0000, 4870);
        await simulation.StateAsync<SensorDevice>(Devices.Climate, sensor => sensor.Humidity == 48.7);
    }

    [Fact]
    public async Task A_manufacturers_own_attribute_is_not_taken_for_the_standard_one_with_the_same_number()
    {
        await simulation.Coordinator.SetAsync(Devices.Climate, 0x0001, 0x0021, 180);
        await simulation.Coordinator.AskAsync(new { action = "vendor", ieee = Devices.Climate, cluster = "0001", attribute = "0021", value = 20 });
        await simulation.Coordinator.SetAsync(Devices.Climate, 0x0402, 0x0000, 333);

        (await simulation.StateAsync<SensorDevice>(Devices.Climate, sensor => sensor.Temperature == 3.33)).BatteryLevel.Should().Be(90);
    }

    [Fact]
    public async Task A_contact_opens_closes_and_warns_about_its_battery()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(Devices.Contact);
        await simulation.Coordinator.SendAsync(Devices.Contact, 0x0500, 0, "090000000000", server: true);
        var opened = await simulation.StateAsync<SensorDevice>(Devices.Contact, contact => contact.ContactOpen == true);
        opened.BatteryLow.Should().BeTrue();
        opened.TamperDetected.Should().BeFalse();

        await simulation.Coordinator.SendAsync(Devices.Contact, 0x0500, 0, "000000000000", server: true);
        await simulation.StateAsync<SensorDevice>(Devices.Contact, contact => contact is { ContactOpen: false, BatteryLow: false });
    }

    [Fact]
    public async Task A_blind_moves_to_an_open_percentage()
    {
        await simulation.StateAsync<CoverDevice>(Devices.Blind, blind => blind.Position is not null);

        await simulation.CommandAsync(Devices.Blind, DeviceType.Cover, DeviceCommandValue.Number("cover.position", 30));

        await simulation.StateAsync<CoverDevice>(Devices.Blind, blind => blind.Position == 30);
        ((int)(await simulation.Coordinator.DeviceAsync(Devices.Blind))["attributes"]!["0102/0008"]!).Should().Be(70, "Zigbee counts how far a cover is closed");
    }

    [Fact]
    public async Task A_lock_unlocks_and_locks()
    {
        await simulation.CommandAsync(Devices.Lock, DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Unlocked));
        await simulation.StateAsync<LockDevice>(Devices.Lock, door => door.LockState == LockStateTokens.Unlocked);

        await simulation.CommandAsync(Devices.Lock, DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked));
        (await simulation.StateAsync<LockDevice>(Devices.Lock, door => door.LockState == LockStateTokens.Locked)).BatteryLevel.Should().Be(50);
    }

    [Fact]
    public async Task A_heating_thermostat_offers_heating_only_and_takes_a_setpoint_and_a_mode()
    {
        var thermostat = await simulation.DiscoveredAsync<DiscoveredClimateDevice>(Devices.Thermostat);
        thermostat.CoolingSetpoint.Should().BeNull();
        thermostat.Mode!.AllowedValues.Should().Equal(ClimateModeTokens.SystemOff, ClimateModeTokens.Heat);

        await simulation.CommandAsync(Devices.Thermostat, DeviceType.Climate,
            DeviceCommandValue.Number("climate.targetTemperature", 22.5), DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.SystemOff));

        await simulation.StateAsync<ClimateDevice>(Devices.Thermostat,
            state => state is { TargetTemperature: 22.5, Mode: ClimateModeTokens.SystemOff, CurrentTemperature: 19.8 });
    }

    [Fact]
    public async Task A_remote_control_sends_its_buttons()
    {
        await simulation.DiscoveredAsync<DiscoveredSceneControllerDevice>(Devices.Remote);

        await simulation.Coordinator.SendAsync(Devices.Remote, 0x0006, 1);
        await simulation.EventAsync(Devices.Remote, sent => sent is { EventType: DeviceEventTypeTokens.ButtonSingleClick, Payload.ButtonIndex: 0 });
        await simulation.Coordinator.SendAsync(Devices.Remote, 0x0008, 5, "0132");
        await simulation.EventAsync(Devices.Remote, sent => sent is { EventType: DeviceEventTypeTokens.ButtonHold, Payload.ButtonIndex: 3 });
        await simulation.Coordinator.SendAsync(Devices.Remote, 0x0008, 7);
        await simulation.EventAsync(Devices.Remote, sent => sent is { EventType: DeviceEventTypeTokens.ButtonRelease, Payload.ButtonIndex: 3 });
        await simulation.Coordinator.SendAsync(Devices.Remote, 0x0005, 5, "000007");
        await simulation.EventAsync(Devices.Remote, sent => sent is { EventType: DeviceEventTypeTokens.SceneControllerScene, Payload.SceneId: "7" });
    }
}
