# Operations

## Installing

1. Connect the coordinator:
   - On USB: put it into a node, find its path under `/dev/serial/by-id/`, and label the node, for example
     `reeve-iot.dev/has-zigbee-radio=true`. Paths such as `/dev/ttyUSB0` can change when devices are plugged in.
   - In the network: find the host and port of its Zigbee radio on the coordinator's own web page, and give it a fixed
     address. Connect it by cable. The connection has neither encryption nor a password, and the network key crosses
     it, so keep the coordinator in a network segment that only trusted machines reach.
2. Create a network key and keep a copy of it in a safe place:

   ```bash
   openssl rand -hex 16
   ```

3. Install the plugin, create an instance and deploy its workload **Zigbee adapter** with these parameters:

| Parameter | Required | Default | Meaning |
|---|---|---|---|
| `nodeSelector` | on USB | none | The label of the node that holds the coordinator. |
| `serialPort` | on USB | none | The coordinator's path under `/dev`. |
| `networkAddress` | in the network | none | The coordinator's host and port, such as `192.0.2.10:6638`. |
| `networkKey` | yes | none | 32 hexadecimal characters. Reeve stores it as a password. |
| `channel` | no | `15` | Zigbee channel from 11 to 26, used when the network is formed. |
| `timeZone` | no | `Etc/UTC` | Time zone such as `Europe/Berlin`, for Tuya devices with a clock. |

Fill in either `serialPort` or `networkAddress`. The adapter finds out by itself which kind of coordinator answers, on USB
always at 115200 baud. This takes a few
seconds at every start. The health of the plugin instance shows whether the coordinator runs, and if not, why.

The adapter runs as root because it opens the serial device.

## The network key

The key names and protects the network. The adapter derives the network's identity from it, so the same key always opens
the same network, also after the adapter's volume is lost.

- At the first start with an empty coordinator, the adapter forms a new network. It never does so again by itself.
- With a coordinator that runs the network of this key, it continues that network.
- With a coordinator that has lost the network, it changes nothing and says so. See
  [a lost or replaced coordinator](#a-lost-or-replaced-coordinator).
- With a coordinator that runs any other network, it changes nothing and reports the network it found. This protects a
  network of Zigbee2MQTT, ZHA or deCONZ from being erased. To use such a coordinator here, erase
  its network with its own tool first. Every device of that network then stops working until it is paired again.

A new key does not change the key of a running network. It belongs to a new network, which starts only when you confirm
it. Use every key for one network only. Trivial and well-known keys are refused.

Only one program can use a coordinator at a time. Stop any other one before you deploy the adapter.

### A lost or replaced coordinator

A firmware update can erase the memory of a coordinator, and another coordinator does not have the network. If you still
have the former coordinator with its memory, connect it again. Otherwise start a new network:

1. Create a new network key and enter it in the parameters of the workload **Zigbee adapter**. The former key is
   refused, because reusing it with a new network would weaken its encryption.
2. Choose **Start a new Zigbee network** and confirm it.
3. Reset each device and pair it again. It keeps its identity in Reeve.
4. Remove the devices you do not pair again with **Remove a Zigbee device**, and choose to remove them even if they do
   not answer.

If the volume `data` is lost together with the coordinator's memory, the adapter cannot know that the key was used. Enter
a new key in that case too.

## Pairing a device

1. Choose **Add a Zigbee device** and how long the network stays open. If the device has an install code printed on it,
   enter the code and the IEEE address next to it; then only that device may join.
2. Put the device into pairing mode as its manual describes. Keep a battery device awake by pressing its button until
   the action ends.
3. The device appears in Reeve when it has answered every question. The network closes as soon as the first device has
   been paired, when you cancel, and at the latest when the time has passed.

A device that joined but fell asleep before it had answered appears later, once it answers. Devices older than Zigbee
3.0 are accepted; they receive the network key protected only by a key that is publicly known, so pair them where
nobody listens.

### Tuya devices

Many Tuya devices report the model `TS0601` and speak a protocol of their own, in which every function is a numbered
datapoint. Reeve recognises them by their manufacturer name, such as `_TZE200_bvu2wnxz`, in the list
of [supported models](../../src/Reeve.Adapters.Zha.Contracts/tuya-models.json). Most of them show their
state when they report next. For a name that is not in the list, the adapter's log lists each datapoint with its number, type and
value; [CONTRIBUTING.md](../../CONTRIBUTING.md#adding-a-tuya-model) describes how to add a model with them.

To pair a device again that Reeve knows already, reset it and use the same action. It keeps its identity.

## Removing a device

**Remove a Zigbee device** tells the device to leave and removes it from Reeve. Wake a battery device just before. If the
device is broken or gone, choose to remove it even if it does not answer. A device removed that way still holds the
network key; if somebody could use it, start a new network with a new key.

A device that says it leaves, for example because it was reset, becomes unavailable in Reeve but is not deleted. If it
reports again, it is available again.

## Availability

- A mains-powered device that has been silent for 15 minutes is asked for a sign of life. It counts as offline when it
  does not answer, and is asked again every 5 minutes or more.
- A battery device is never asked. It counts as offline after 25 hours without a word, because it may report its battery
  only every 17 hours. Until it first speaks after a restart of the adapter, Reeve is told nothing about it.
- When the coordinator is lost, every device is offline. The adapter asks it for a sign of life every minute.

## Data and backup

The volume `data` holds `devices.json`, the list of devices, `devices.previous.json`, its copy from the last start, and
`traits.json`, scales and abilities the devices reported. `network.json` says which network was formed. None of them holds a key.

| Lost | Consequence |
|---|---|
| The adapter, or an update of it | None. |
| The volume `data` | The network continues, but the adapter does not know its devices. Pair each of them again; they keep their identity. |
| The coordinator, or its memory | The coordinator holds the network. See [a lost or replaced coordinator](#a-lost-or-replaced-coordinator). |
| The network key | The adapter cannot open the network any more. |

If `devices.json` is damaged or missing, or `network.json` cannot be read, the adapter refuses to start and says so,
instead of forgetting every device. To repair the list, copy `devices.previous.json` to `devices.json` in the volume. For
`network.json`, restore the volume from a copy.

## Problems

| Health or message | Cause and remedy |
|---|---|
| `No Zigbee coordinator answered` | Wrong port or address, unsupported firmware, or another program uses the port. |
| `The coordinator's firmware is not supported` | The message names the firmware found and the supported ones. Update the coordinator or use another one. |
| `The coordinator already runs another Zigbee network` | See [the network key](#the-network-key). |
| `The coordinator reports no network` | See [a lost or replaced coordinator](#a-lost-or-replaced-coordinator). |
| `The adapter's stored data cannot be used` | The message names the file. See [data and backup](#data-and-backup). |
| `The coordinator's frame counter is lower than before` | An old backup was restored to the coordinator. Devices ignore it until the counter has passed its former value. If they do not come back, [start a new network](#a-lost-or-replaced-coordinator). |
| `The coordinator runs the network of this plugin with another network key` | Another program changed the key. Erase the network with the coordinator's own tool, then [start a new network](#a-lost-or-replaced-coordinator). |
| `The network key is not the one of the network` | Enter the former key, or start a new network as described there. |
| `Neither a serial port nor a network address`, `Both a serial port and a network address` | Fill in exactly one of them. |
| `The coordinator at … cannot be reached` | The path or address is wrong, or the coordinator has no power. |
| `The network key is not 32 hexadecimal characters` | Enter the key again. |
| `The device did not confirm the command in time` | The device has no power, is out of range, or sleeps. |
| Power or energy is missing | The device has not told its scale yet. The adapter asks again when it next hears the device, after 5 minutes at the earliest. |
| `The Zigbee coordinator failed` during a command | The connection to the coordinator broke. Check in Reeve whether the device carried the command out. |
| The coordinator in the network is lost and comes back again and again | Another program is connected to it. Stop that program. |
| Many devices are lost at once | USB 3 ports and drives disturb Zigbee. Put the coordinator on an extension cable. |

The adapter's log holds the messages of the radio process with the prefix `zigbee-radio:`.
