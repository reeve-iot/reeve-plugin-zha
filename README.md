# Zigbee for Reeve (ZHA)

Zigbee devices in Reeve through a USB coordinator, without MQTT and without Zigbee2MQTT.

It is named `zha` because it plays the same role in Reeve as the `zha` integration does in Home Assistant. It is Reeve's
own plugin: it contains no code of that integration or of the libraries it is built on.

> **Experimental.** The plugin has run only against simulated coordinators. No version has been tried on a real
> coordinator yet, and the Zigbee library it uses, [`zigbee-host`](https://crates.io/crates/zigbee-host), is young.
> Do not move a network you depend on to it.

## What it does

- Pairs devices for a limited time, with an install code if the device has one, and removes them again.
- Lights, switches, metering plugs, sensors, contacts, motion, smoke and carbon monoxide detectors, covers, locks,
  thermostats and remote controls appear as Reeve devices. The [mapping](docs/architecture/README.md#device-mapping)
  lists each Zigbee cluster and what becomes of it.
- State comes from the device only. A command succeeds when the device confirms it, and fails when it refuses or does
  not answer.

## What you need

- Reeve on SDK 1.16.0 or later, with the permissions `workloads.deploy` and `workloads.command`.
- A coordinator on a node that Reeve deploys workloads to, at a path under `/dev`:

| Coordinator | Firmware |
|---|---|
| Silicon Labs EFR32 | EmberZNet 7.4 to 8.x, or 6.7 to 6.10, as a network co-processor |
| Texas Instruments CC2652, CC1352 | Z-Stack 3.x.0 |
| ConBee II, ConBee III, RaspBee II | deCONZ 0x26580700 or newer |

The table is what the Zigbee library declares. Only the Z-Stack path has been run here, and only on a simulator.

## What is not supported

| Not supported | What happens |
|---|---|
| Devices that speak only a manufacturer's protocol, such as Tuya `TS0601` | They join, but appear as an unknown device. |
| Manufacturer-specific functions, for example of Aqara devices | The standard functions of the device work; the others are absent. |
| Coordinators in the network (`tcp://`) | Reeve accepts only a serial port under `/dev`. |
| ZiGate, XBee, CC2530, CC2531 | The adapter reports that no supported coordinator answered. |
| Taking over a network from Zigbee2MQTT, ZHA or deCONZ | The adapter refuses a coordinator that runs another network and leaves it as it is. |
| Groups, scenes, bindings between devices, firmware updates of devices | There is no function for them. |
| Sirens, fans, Green Power devices, a second light in one device | They are left out. |

## Documentation

- [Operations](docs/operations/README.md): installing, pairing, the network key, problems.
- [Architecture](docs/architecture/README.md): the parts, the mapping, the protocols.
- [FAQ](docs/faq.md)
- [Contributing](CONTRIBUTING.md) and [security](SECURITY.md)

The licence is [MIT](LICENSE). [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) describes the notices of what is shipped.
