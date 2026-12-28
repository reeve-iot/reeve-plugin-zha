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

## Proposing a change

Open a pull request against `main`.

CodeRabbit reviews a pull request once, when it is opened against `main`. Later pushes are not reviewed automatically:
comment `@coderabbitai review` to review the commits since the last review, or `@coderabbitai full review` to review the
whole change again. Renovate's pull requests are skipped. Its settings live in `.coderabbit.yaml`.

## SonarQube Cloud

The `CI` workflow also uploads a SonarQube Cloud analysis when the `SONAR_TOKEN` secret is present, on pull requests and on
`main`. Without the secret a notice in the run says that nothing was analysed. The project uses the
built-in **Sonar way comprehensive** quality profile, and everything else about the analysis lives in
`.github/sonarqube/SonarQube.Analysis.xml`, which the scanner reads through `/s:`: the coverage
settings and the rules the repository turns off. SonarQube Cloud raises only rules scoped to test code in the test
projects.

No method may exceed a cognitive complexity of 15 (S3776). The rule is on in SonarQube Cloud and reports on the pull
request; split the method rather than raising the limit.

| Rule | Why it is off |
|---|---|
| S108 empty block | An empty `catch` of a named exception is the deliberate form here, and the rule asks for a comment, which the code does not carry. Swallowing a generic exception is still caught by S2486. |
| S3267 loop to LINQ | A plain loop is kept where it allocates less; the choice is not a defect. |
| S3358 nested ternary | Style only. |
| S2325 could be static | Duplicates CA1822, which the build already reports. |
| S3265 bitwise on a non-flags enum | Some external APIs compose values of a non-flags enum by bitwise or. |
| S1994 loop counter not in the condition | Flags the `for (var attempt = 1; ; attempt++)` retry form. |
| S3871 exception type not public | Internal exceptions that never leave the assembly are deliberate. |
| S1075 hard-coded path | Flags documented default paths and URIs. |
| S2094 empty class | Flags marker types. |
| S2699 test without an assertion | Tests prove behaviour through awaited signals and shared helpers that the rule does not recognise. |
| S3236 caller information passed explicitly | A guard on a member of an argument passes the argument's name, so `ParamName` names a parameter, as S3928 asks. |
| S6667 exception not passed to the log call | An expected condition, such as a timeout the code waits for or a lost race, is logged as a sentence; its stack trace says nothing. |
| S107 too many parameters | Constructors take their injected dependencies, and internal helpers take the state they work on explicitly. A parameter object made only to lower the count adds a type without making the code clearer. |
| S7679 shell function parameters assigned to locals | Style only; short functions read `$1` directly. |

A rule is turned off here, with its reason in this table, never in the SonarQube Cloud quality profile. A single
finding that is wrong, or one the code keeps on purpose, is marked as a false positive or won't fix in SonarQube Cloud.

## Releasing

1. Move the changes under a new heading `## [X.Y.Z] - YYYY-MM-DD` in `CHANGELOG.md`.
2. Push the tag `vX.Y.Z` on a commit of `main`.

The Release workflow runs CI, builds the image for `linux/amd64` and `linux/arm64`, packs and signs the plugin, publishes
both to ghcr.io and creates the GitHub Release. It needs the environment `release` with the secret
`REEVE_PLUGIN_SIGNING_KEY`. Packages that ghcr.io creates on a first push are private, so on the first release the
anonymous pull check fails: make both packages public and run the failed job again.
