# Changelog

The format follows [Keep a Changelog](https://keepachangelog.com/), and versions follow
[Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.0.0] - 2026-12-28

### Added

- Zigbee networks on Silicon Labs and Texas Instruments coordinators, on USB or in the network, run by an
  adapter that Reeve deploys.
- Tuya `TS0601` devices, described by a table of models.
- A network is formed only at the first start on an empty coordinator, or after the operator confirms it. A network
  that is already on a coordinator is never erased.
- Pairing with a time limit and install codes, and removal of devices.
- Lights, switches, outlets, sensors, detectors, covers, locks, thermostats and remote controls.
