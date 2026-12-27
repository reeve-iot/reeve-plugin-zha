# Zigbee for Reeve

Zigbee devices in Reeve through a USB coordinator, without MQTT and without Zigbee2MQTT. The plugin type id is `zha`.

This is Reeve's own plugin. Despite the similar name, it contains no code of Home Assistant's `zha` integration or of the
libraries that integration is built on.

The repository holds only the simulated coordinator so far. There is no plugin to install yet.

## Simulated coordinator

`tests/simulator/coordinator.py` plays a Z-Stack coordinator with two devices on a pseudo-terminal. It shares no
protocol code with the adapter. Its own check needs only Python 3 on Linux:

```bash
python3 tests/simulator/check.py
```
