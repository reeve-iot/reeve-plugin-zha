# CLAUDE.md

This file guides Claude Code and contributors working in this repository. [README.md](README.md) introduces the plugin,
[CONTRIBUTING.md](CONTRIBUTING.md) covers building, testing and releasing, and [docs/](docs/README.md) holds operations,
architecture and the FAQ.

## What this repository is

The Zigbee integration for Reeve: an in-process .NET plugin and an adapter image, released together. The adapter is a
.NET worker that supervises `zigbee-radio`, a Rust process around the library `zigbee-host`. The platform lives in
[reeve-iot/reeve](https://github.com/reeve-iot/reeve). This repository compiles only against the published Reeve
packages.

## Origin of code

Do not open, copy or reproduce code of zigpy, its radio libraries (bellows, zigpy-znp, zigpy-deconz, zigpy-xbee,
zigpy-zigate), Zigbee2MQTT or zigbee-on-host: they are under the GPL and this project is under MIT. Work from the
Zigbee specifications and the vendors' protocol documents. Check the origin of a new dependency, not only its declared
licence.

## Build and test

```bash
dotnet test ReevePluginZha.slnx -c Release
cargo test --locked --manifest-path src/zigbee-radio/Cargo.toml
dotnet test tests/Reeve.Adapters.Zha.SimulatorTests -c Release
```

Run the simulator suite after every change to the radio process, the adapter, the mapping or the library's version.

## Rules to read before changing code

Every type that plugin and adapter exchange lives in `Reeve.Adapters.Zha.Contracts` and grows only by appending. The
[device mapping](docs/architecture/README.md#device-mapping) is behaviour: change the table and the code together. The
network key travels by environment variable only and is never logged, put in a payload or written to a file.

## Engineering principles

Refuse rare cases instead of building mechanisms for them. Source code carries no comments: names, types and tests carry
the meaning, and the documentation what code cannot show. When review finds a serious defect, fix its cause and every
other place that relies on the same assumption. Every loop has a bounded pause. Never claim that a build or a test
passed without its output.

## Tests

A test proves behaviour, never a value. No fixed sleeps and no wall-clock assertions; use fake time or an awaited
signal. The simulator shares no code with the library or the adapter, so that both cannot make the same mistake.

## Documentation

Update the documentation a change affects in the same change. Describe the system as it is now, without history. Use no
internal hostnames, private addresses, home paths or credentials. Do not commit plans, task lists or notes.
