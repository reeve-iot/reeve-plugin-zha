# Contributing

## Building

You need the .NET 11 SDK, and Rust through `rustup`, which takes the version from
`src/zigbee-radio/rust-toolchain.toml`.

```bash
dotnet build ReevePluginZha.slnx -c Release
cargo build --release --locked --manifest-path src/zigbee-radio/Cargo.toml
```

The version of the Reeve SDK is `ReeveSdkVersion` in `Directory.Build.props`. A host refuses a plugin built against a
newer SDK than its own. When you move it, set `minSdkVersion` in `reeve-plugin.json` and `PLUGINDEV_VERSION` in both
workflows to the same version.

`reeve-plugin.json` and the code agree on the names `zha`, `Reeve.Plugins.Zha.dll` and `zha-adapter`.

The Zigbee crates are pinned to exact versions, and `Cargo.lock` is committed. Move them by hand: read the changes of
the library, then run the simulator suite.

### Adapter image

```bash
docker buildx build -f src/Reeve.Adapters.Zha/Dockerfile --load -t zha-adapter:dev .
```

The image build writes the licence notices and fails when a package's licence is not permitted or carries no text; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

### Plugin package

```bash
dotnet tool install Reeve.PluginDev --version 1.16.0 --tool-path .reeve-tools
.reeve-tools/reeve-plugindev pack --project src/Reeve.Plugins.Zha/Reeve.Plugins.Zha.csproj \
  --manifest reeve-plugin.json --out pack-out --version 0.0.0-dev --unsigned
```

## Testing

| Suite | What it covers | Needs |
|---|---|---|
| `Reeve.Plugins.Zha.Tests` | Mapping, commands, ingest, replicas | .NET |
| `Reeve.Adapters.Zha.Tests` | Supervision, availability, pairing, traits, with fake time | .NET |
| `cargo test` in `src/zigbee-radio` | Values, network identity, device list | Rust |
| `Reeve.Adapters.Zha.SimulatorTests` | The whole chain from the plugin to a simulated coordinator | .NET, Rust, Python 3, Linux |
| `tools/third-party-notices` | The notices generators | sh, Python 3 |

The solution holds the first two. The simulator suite builds `zigbee-radio` first.

### Simulated coordinator

`Simulator/coordinator.py` plays a coordinator on a pseudo-terminal or a TCP port, without code of the library.
[Its documentation](tests/Reeve.Adapters.Zha.SimulatorTests/Simulator/README.md) names the source of each protocol. The coordinator
keeps its memory in a file, so it survives a restart. After a program ends, a pseudo-terminal keeps its exclusive lock;
the simulator therefore lifts that lock all the time. Tests instruct it over a local TCP port: set a value and report
it, send a command, fall silent, refuse, join, leave. `Simulator/check.py` checks the simulator alone.

`ZHA_SIMULATED_COORDINATOR` chooses the coordinator: `z-stack` (the default), `ember-7` or `ember-8`.
`ZHA_SIMULATED_CONNECTION=network` connects it over TCP instead of a serial port. Run the suite for each coordinator:

```bash
for coordinator in z-stack ember-7 ember-8; do
  ZHA_SIMULATED_COORDINATOR=$coordinator dotnet test tests/Reeve.Adapters.Zha.SimulatorTests -c Release
done
```

`ZIGBEE_WATCH_SECONDS` sets how often the radio process asks the coordinator for a sign of life; the suite shortens it.

To test an image, name it in `ZHA_ADAPTER_IMAGE`:

```bash
ZHA_ADAPTER_IMAGE=zha-adapter:dev dotnet test tests/Reeve.Adapters.Zha.SimulatorTests -c Release
```

## Adding a Tuya model

A model is an entry in `src/Reeve.Adapters.Zha.Contracts/tuya-models.json`, without code. If the datapoints are the same as
those of an existing entry, add the manufacturer name there. Otherwise add an entry:

| Field | Meaning |
|---|---|
| `name`, `origin` | What the device is, and where the knowledge comes from: the definition in zigbee-herdsman-converters, or `measured` |
| `type` | A device type of Reeve: `Climate`, `Light`, `Switch`, `Outlet`, `Cover`, `Valve`, `Sensor`, `SmokeCoDetector`, `GasDetector` |
| `manufacturers` | The manufacturer names, each in one entry only |
| `clock` | `1970` or `2000`, the year from which the device counts time; without it, its question for the time stays unanswered |
| `query` | `true` if the device reports only after it was asked |

| Field of a datapoint | Meaning |
|---|---|
| `dp`, `type` | Number and type: `bool`, `value`, `enum`, `bitmap` or `raw` |
| `reading` | A reading of `ZhaReadings`, or `cover_action`. With several datapoints for one reading, the first that has a value counts |
| `write` | `true` if commands set it |
| `divide`, `invert` | The reading is the raw value divided by this, and counted down from 100 |
| `values` | Raw values for each word: `off`, `auto`, `cool`, `heat`, `idle`, `open`, `stop`, `close`, or `yes` for a flag. A command sends the first |
| `channel` | The number of the gang, from 1 |
| `offset`, `length` | The bytes of a raw datapoint that hold the number, high byte first |

Take knowledge only from a source whose licence permits it, such as zigbee-herdsman-converters (MIT). Do not take it from
zigpy, Zigbee2MQTT itself or other projects under the GPL.

## Releasing

1. Move the changes under a new heading `## [X.Y.Z] - YYYY-MM-DD` in `CHANGELOG.md`.
2. Push the tag `vX.Y.Z` on a commit of `main`.

The Release workflow runs CI, builds the image for `linux/amd64` and `linux/arm64`, packs and signs the plugin, publishes
both to ghcr.io and creates the GitHub Release. It needs the environment `release` with the secret
`REEVE_PLUGIN_SIGNING_KEY`. Packages that ghcr.io creates on a first push are private, so on the first release the
anonymous pull check fails: make both packages public and run the failed job again.
