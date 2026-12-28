# FAQ

**How does this differ from the Zigbee2MQTT plugin?**
That plugin connects Reeve to a Zigbee2MQTT that you run, with an MQTT broker. Here Reeve runs the network itself.

**Can I use both?**
Yes, with two coordinators and two networks. One coordinator serves one program.

**How do I move from Zigbee2MQTT or ZHA?**
Use a second coordinator, or erase the network of the present one with its own tool, after which its devices stop working.
Then pair the devices with Reeve. See
[the network key](operations/README.md#the-network-key).

**Is this Home Assistant's ZHA?**
It has the same purpose, and its own code.

**Does the plugin itself access the coordinator?**
No. Reeve deploys the adapter as a workload. For a coordinator on USB it runs on that node, and only its container gets
the device.

**Why does a remote control show single clicks although I pressed "off"?**
Zigbee remotes send commands, not buttons. Each command counts as a button: 0 is on or toggle, 1 is off, 2 is brighter,
3 is darker. See [the mapping](architecture/README.md#remote-controls).

**Why does a wall switch appear as an outlet?**
It measures power, and only an outlet has a place for power in Reeve.
