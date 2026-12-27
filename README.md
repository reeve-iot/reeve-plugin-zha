# Zigbee for Reeve

Zigbee devices in Reeve through a USB coordinator, without MQTT and without Zigbee2MQTT. The plugin type id is `zha`.

It is named `zha` because it plays the same role in Reeve as the `zha` integration does in Home Assistant. It is Reeve's
own plugin: it contains no code of that integration or of the libraries it is built on.

The repository holds only the simulated coordinator so far. There is no plugin to install yet.

## Simulated coordinator

`tests/Reeve.Adapters.Zha.SimulatorTests/Simulator/coordinator.py` plays a Z-Stack coordinator and its devices on a pseudo-terminal. It shares no
protocol code with the adapter. Its own check needs only Python 3 on Linux:

```bash
python3 tests/Reeve.Adapters.Zha.SimulatorTests/Simulator/check.py
```
