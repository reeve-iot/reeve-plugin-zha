# Architecture

```text
Reeve backend                          Node with the coordinator
┌──────────────────┐  workload gateway ┌──────────────────────────────────────┐
│ Reeve.Plugins.Zha│◄─────────────────►│ Reeve.Adapters.Zha ◄─────► zigbee-radio ──► /dev/… or host:port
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

The adapter starts `zigbee-radio <port> <directory> <channel>`, where the port is a path under `/dev` or
`tcp://host:port`, with the network key in `ZIGBEE_NETWORK_KEY`, and removes the workload token and its own key variable
from that environment. Requests go to standard input and events come from standard output, one JSON object per line; the
log goes to standard error. The process ends when its standard input closes, on SIGTERM, and when the coordinator fails;
it then sends `failed` with the reason. It asks the coordinator for its network every 60 seconds, so that a coordinator
that vanished from the network without closing the connection is noticed too.

The adapter starts it again after a pause that doubles from 1 to 60 seconds, and resets the pause once a run has lasted
longer than a minute. A process that does not report a running network within 60 seconds is stopped. When the process
ends, every open request fails at once.

PAN id and extended PAN id are derived from the network key with a one-way function. A network is recognised by its
extended PAN id and key; the PAN id is taken from the coordinator, because a network may change it.

`network.json` in the adapter's volume records the extended PAN id of the network, whether it has been formed, and the
former ones, whose keys are refused. A network may be formed only while the volume knows neither a formed network nor a
device. It also keeps the highest frame counter of the network, which the process reads at the start and every hour; a
lower one is reported. EmberZNet keeps that counter over a reset only after it has resumed the network, so the process
connects to such a coordinator anew right after forming, before any device can join. While forming is not allowed, the
radio process examines each command to the coordinator and stops before one that would form or erase a network, so that
a coordinator that wrongly reports no network loses nothing. The action **Start a new Zigbee network** starts the
process once with the additional argument `new-network`: it first makes sure that the coordinator holds no network, then
forgets the devices and forms the new one.

A frame with a manufacturer code is ignored, because its attribute numbers overlap the standard ones. A value that
Zigbee defines as invalid is sent as `null` and removes the reading.

## State and commands

The adapter keeps the latest raw readings of a device under keys of the form `<endpoint>/<cluster>/<attribute>` and
sends the whole set with every change. So any backend replica that receives one message knows the full state, and a
partial report never replaces a complete one. A replica that only observes the session follows the state without
publishing it.

Fixed properties, such as the scale of a meter, are *traits*. The adapter reads them once, keeps them in `traits.json`
and sends them with the description of the device. A meter whose scale is unknown has no power and energy yet.

A command is a list of steps for one device. The adapter sends them in order and stops at the first that fails; commands
for one device wait for each other, those for different devices do not. A step succeeds when the device answers with
success: a default response that names the command, the response of a lock with its status, or the response to a write.
Anything else the device sends meanwhile, such as a report with the same sequence number, is not an answer. A battery
device has up to 20 seconds to wake, and a whole command ends after 40 seconds at the latest. The command itself never
changes the state. After a successful command the adapter reads the changed attributes back, except for covers, which
report while they move. Reports and the answers to reads change the state in the order in which the device sent them.

A Tuya datapoint is confirmed only by the device's own report of the ordered value, for which the adapter waits up to 10
seconds.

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

Every further light or cover of one device is a device of its own, whose id ends in `_ep<n>`.

The table `ZhaReadings.Rules` holds every reading. A reading the device type has no place for is an unmapped, read-only
property. The first endpoint that has a reading gives it its plain name; on another endpoint it gets the suffix
`_ep<n>`.

| Cluster | Reading | Conversion |
|---|---|---|
| 0x0001 Power Configuration | Battery | half percents |
| 0x0006 On/Off | State | |
| 0x0008 Level | Brightness | 0 to 254 becomes percent |
| 0x0101 Door Lock | Lock state | |
| 0x0102 Window Covering | Position, tilt | Zigbee counts how far it is closed, Reeve how far it is open. Tilt only for types that have it |
| 0x0201 Thermostat | Temperature, setpoints, mode, running state | hundredths of °C. Setpoints as the control sequence allows |
| 0x0300 Color | Colour temperature, colour | mireds become kelvin; x and y become RGB. Hue and saturation serve lamps that know nothing else |
| 0x0400 Illuminance | Illuminance | logarithmic value becomes lux |
| 0x0402, 0x0403, 0x0404, 0x0405, 0x0408 | Temperature, pressure, flow, humidity, soil moisture | fixed scales |
| 0x0406 Occupancy | Occupancy | |
| 0x040D, 0x042A | CO₂, PM2.5 | CO₂ share becomes ppm |
| 0x0500 IAS Zone | Motion, contact, leak, vibration, smoke or CO by zone type; tamper; battery low | an unknown type gives the unmapped reading `alarm` |
| 0x0702 Metering | Energy, power | with the device's scale, only if it counts kWh |
| 0x0B04 Electrical Measurement | Power, voltage, current | with the device's scale. Its power is preferred to that of Metering |

### Tuya datapoints

The radio process passes the frames of cluster 0xEF00 on as they are, and the adapter takes them apart. A datapoint is a
raw reading `<endpoint>/ef00/<number>`; the bytes of a raw datapoint of up to 16 bytes are separate readings
`<endpoint>/ef00/<number>/<position>`. If the table says that a model must be asked, the adapter asks for all datapoints
when the device joins, and a mains-powered one also when the adapter starts and when the device announces itself. The
state of any other device shows with its next report. The adapter answers their question for the time and for the
connection.

`tuya-models.json` is the only place that knows what a datapoint means. It is embedded in the contracts, which the plugin
and the adapter share. The device type of the table replaces the classification above, and its readings have the names
of the readings above, so commands and state take the same way.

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
