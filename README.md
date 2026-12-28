# Zigbee for Reeve (ZHA)

Zigbee devices in Reeve through a coordinator on USB or in the network, without MQTT and without Zigbee2MQTT.

It is named `zha` because it plays the same role in Reeve as the `zha` integration does in Home Assistant. It is Reeve's
own plugin: it contains no code of that integration or of the libraries it is built on.

## What it does

- Pairs devices for a limited time, with an install code if the device has one, and removes them again.
- Lights, switches, metering plugs, sensors, contacts, motion, smoke and carbon monoxide detectors, covers, locks,
  thermostats and remote controls appear as Reeve devices. The [mapping](docs/architecture/README.md#device-mapping)
  lists each Zigbee cluster and what becomes of it.
- Tuya devices of the model `TS0601` work when their manufacturer name is among the
  [supported models](src/Reeve.Adapters.Zha.Contracts/tuya-models.json): radiator and wall thermostats, dimmers, wall
  switches, cover motors, climate, soil, presence and motion sensors, smoke and gas detectors, energy meters and valves.
- State comes from the device only. A command succeeds when the device confirms it, and fails when it refuses or does
  not answer.

## What you need

- Reeve on SDK 1.16.0 or later, with the permissions `workloads.deploy` and `workloads.command`.
- A coordinator, either on USB at a node that Reeve deploys workloads to, or in the network at a host and port:

| Coordinator | Firmware |
|---|---|
| Silicon Labs EFR32 | EmberZNet 7.4 to 8.x, as a network co-processor |
| Texas Instruments CC2652, CC1352 | Z-Stack 3.x.0 |

A coordinator that already runs another Zigbee network is left alone. [The network
key](docs/operations/README.md#the-network-key) describes how to use it here.

## Documentation

- [Operations](docs/operations/README.md): installing, pairing, the network key, problems.
- [Architecture](docs/architecture/README.md): the parts, the mapping, the protocols.
- [FAQ](docs/faq.md)
- [Contributing](CONTRIBUTING.md) and [security](SECURITY.md)

The licence is [MIT](LICENSE). [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) describes the notices of what is shipped.
