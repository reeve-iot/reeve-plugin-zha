# FAQ

**How does this differ from the Zigbee2MQTT plugin?**
That plugin connects Reeve to a Zigbee2MQTT that you run, with an MQTT broker. Here Reeve runs the network itself.
Zigbee2MQTT knows thousands of devices individually; this plugin knows the standard functions of Zigbee and nothing
about single products. If your devices work with Zigbee2MQTT, there is no reason to change.

**Can I use both?**
Yes, with two coordinators and two networks. One coordinator serves one program.

**Can I take my existing network with me?**
No. The devices must be paired again.

**Is this Home Assistant's ZHA?**
No. It has the same purpose, and its own code.

**Does the plugin itself access the USB port?**
No. Reeve deploys the adapter as a workload on the node with the coordinator and gives only that container the device.

**Why does a remote control show single clicks although I pressed "off"?**
Zigbee remotes send commands, not buttons. Each command counts as a button: 0 is on or toggle, 1 is off, 2 is brighter,
3 is darker. See [the mapping](architecture/README.md#remote-controls).

**Why does a wall switch appear as an outlet?**
It measures power, and only an outlet has a place for power in Reeve.
