# Architecture

```text
Reeve backend                          Node with the coordinator
┌──────────────────┐  workload gateway ┌──────────────────────────────────────┐
│ Reeve.Plugins.Zha│◄─────────────────►│ Reeve.Adapters.Zha ◄─────► zigbee-radio ──► /dev/…
└──────────────────┘      session      └────────────────  JSON lines  ────────┘
```

| Part | Task |
|---|---|
| `Reeve.Plugins.Zha` | Runs in the backend. Turns raw Zigbee readings into Reeve's canonical devices and commands into Zigbee commands. Offers the pairing and removal actions. |
| `Reeve.Adapters.Zha` | .NET worker in the workload `zha-adapter`. Holds the session with Reeve, supervises the radio process, knows which devices exist, reads and keeps their state, watches their availability. |
| `zigbee-radio` | Rust program around the library `zigbee-host`. Talks to the coordinator, forms or resumes the network, interviews devices, sets up their reports. Holds no Reeve logic. |
| `Reeve.Adapters.Zha.Contracts` | The types that plugin and adapter exchange. |

The plugin and the adapter of different versions talk to each other during an upgrade, so the contracts grow only by
appending.

## The radio process

The adapter starts `zigbee-radio <port> <directory> <channel>` with the network key in `ZIGBEE_NETWORK_KEY`, and removes
the workload token and its own key variable from that environment. Requests go to standard input and events come from
standard output, one JSON object per line; the log goes to standard error. The process ends when its standard input
closes, on SIGTERM, and when the coordinator fails; it then sends `failed` with the reason.

The adapter starts it again after a pause that doubles from 1 to 60 seconds, and resets the pause once a run has lasted
longer than a minute. A process that does not report a running network within 60 seconds is stopped. When the process
ends, every open request fails at once.

PAN id and extended PAN id are derived from the network key with a one-way function. No other network state is kept
outside the coordinator.

A frame with a manufacturer code is ignored, because its attribute numbers overlap the standard ones. A value that Zigbee
defines as invalid is sent as `null` and removes the reading.

## State and commands

The adapter keeps the latest raw readings of a device under keys of the form `<endpoint>/<cluster>/<attribute>` and sends
the whole set with every change. So any backend replica that receives one message knows the full state, and a partial
report never replaces a complete one. A replica that only observes the session follows the state without publishing it.

Fixed properties, such as the scale of a meter, are *traits*. The adapter reads them once, keeps them in `traits.json` and
sends them with the description of the device. A meter whose scale is unknown has no power and energy yet.

A command is a list of steps for one device. The adapter sends them in order and stops at the first that fails; commands
for one device wait for each other, those for different devices do not. A step succeeds when the device answers with
success. The command itself never changes the state. After a successful command the adapter reads the changed attributes
back, except for covers, which report while they move.

At most four devices are described, read or asked in the background at a time.

## Device mapping

The first line that fits decides the type. Only endpoints of the profiles Home Automation and Light Link count.

| Device has | Becomes |
|---|---|
| Window Covering | Cover |
| Door Lock | Lock |
| Thermostat | Climate |
| On/Off with a light's device id, Color or Level, and not the device id of a plug | Light |
| On/Off with the device id of a plug, or with power or energy | Outlet, one channel for each endpoint |
| On/Off | Switch, one channel for each endpoint |
| IAS Zone of the type fire or carbon monoxide | Smoke and CO detector |
| Any other reading in the table below, apart from battery, tamper and alarm | Sensor |
| On/Off, Level or Scenes as a client | Scene controller |
| None of these | Unknown |

The table `ZhaReadings.Rules` holds every reading. A reading the device type has no place for is an unmapped, read-only
property. The first endpoint that has a reading gives it its plain name; on another endpoint it gets the suffix `_ep<n>`.

| Cluster | Reading | Conversion |
|---|---|---|
| 0x0001 Power Configuration | Battery | half percents |
| 0x0006 On/Off | State | |
| 0x0008 Level | Brightness | 0 to 254 becomes percent |
| 0x0101 Door Lock | Lock state | |
| 0x0102 Window Covering | Position, tilt | Zigbee counts how far it is closed, Reeve how far it is open. Tilt only for types that have it |
| 0x0201 Thermostat | Temperature, setpoints, mode, running state | hundredths of °C. Setpoints as the control sequence allows |
| 0x0300 Color | Colour temperature, colour | mireds become kelvin; x and y become RGB. Lamps that know only hue and saturation have no colour |
| 0x0400 Illuminance | Illuminance | logarithmic value becomes lux |
| 0x0402, 0x0403, 0x0404, 0x0405, 0x0408 | Temperature, pressure, flow, humidity, soil moisture | fixed scales |
| 0x0406 Occupancy | Occupancy | |
| 0x040D, 0x042A | CO₂, PM2.5 | CO₂ share becomes ppm |
| 0x0500 IAS Zone | Motion, contact, leak, vibration, smoke or CO by zone type; tamper; battery low | an unknown type gives the unmapped reading `alarm` |
| 0x0702 Metering | Energy, power | with the device's scale, only if it counts kWh |
| 0x0B04 Electrical Measurement | Power, voltage, current | with the device's scale. Its power is preferred to that of Metering |

Everything else a device offers is left out.

### Remote controls

| Command from the remote | Event |
|---|---|
| on, toggle | single click, button 0 |
| off | single click, button 1 |
| step up, step down | single click, button 2 or 3 |
| move up, move down | hold, button 2 or 3 |
| stop | release of the button that was held |
| recall scene | scene with its number |
| any other command of these clusters | raw |

On a remote with several endpoints, the buttons of the next endpoint begin at 4, then 8.

## Known limitations

- The library ignores the status in a device's answer to the request to leave.
- A command to a battery device waits up to 20 seconds for it to wake.
- The simulator covers the Z-Stack protocol only. The EmberZNet and deCONZ paths of the library are not tested here.
