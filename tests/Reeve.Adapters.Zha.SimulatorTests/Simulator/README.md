# Simulated coordinators

| File | Contents | Source |
|---|---|---|
| `devices.py` | The devices, their clusters, descriptors and Tuya datapoints | Zigbee Cluster Library, Zigbee specification, zigbee-herdsman (MIT) for cluster 0xEF00 |
| `znp.py` | A Z-Stack 3 coordinator | Texas Instruments, Z-Stack Monitor and Test API |
| `ezsp.py` | An EmberZNet coordinator: the serial protocol ASH and the commands EZSP | see below |
| `coordinator.py` | The serial or TCP port and the control connection of the tests | |

None of them contains code of the library that the radio process uses.

## EZSP

The frame numbers and layouts come from Silicon Labs'
[Simplicity SDK EZSP Reference Guide, Zigbee 8.2.2](https://docs.silabs.com/zigbee/8.2.2/sisdk-ezsp-reference-guide/). The
frame header is described in its section Protocol Format, with the legacy form of `version`; so are the structures and
the values of status, policy and join decision.

| Number | Frame | Section |
|---|---|---|
| `0x0000` | `version` | Configuration Frames |
| `0x0002` | `addEndpoint` | Configuration Frames |
| `0x0010` | `setConcentrator` | Networking Frames |
| `0x0015` | `setManufacturerCode` | Networking Frames |
| `0x0017` | `networkInit` | Networking Frames |
| `0x0018` | `networkState` | Networking Frames |
| `0x0019` | `stackStatusHandler` | Networking Frames |
| `0x001E` | `formNetwork` | Networking Frames |
| `0x0020` | `leaveNetwork` | Networking Frames |
| `0x0022` | `permitJoining` | Networking Frames |
| `0x0024` | `trustCenterPostJoinHandler` | Trust Center Frames |
| `0x0026` | `getEui64` | Utilities Frames |
| `0x0027` | `getNodeId` | Utilities Frames |
| `0x0028` | `getNetworkParameters` | Networking Frames |
| `0x0034` | `sendUnicast` | Messaging Frames |
| `0x0036` | `sendBroadcast` | Messaging Frames |
| `0x003F` | `messageSentHandler` | Messaging Frames |
| `0x0045` | `incomingMessageHandler` | Messaging Frames |
| `0x0052` | `getConfigurationValue` | Configuration Frames |
| `0x0053` | `setConfigurationValue` | Configuration Frames |
| `0x0055` | `setPolicy` | Configuration Frames |
| `0x0058` | `invalidCommand` | Utilities Frames |
| `0x005A` | `setSourceRouteDiscoveryMode` | Messaging Frames |
| `0x0068` | `setInitialSecurityState` | Security Frames |
| `0x006B` | `clearTransientLinkKeys` | Security Frames |
| `0x0076` | `eraseKeyTableEntry` | Security Frames |
| `0x0099` | `setRadioPower` | Networking Frames |
| `0x00AA` | `getValue` | Configuration Frames |
| `0x00AB` | `setValue` | Configuration Frames |
| `0x00B1` | `clearKeyTable` | Security Frames |
| `0x010F` | `secManExportLinkKeyByIndex` | Security Frames |
| `0x0111` | `secManImportTransientKey` | Security Frames |
| `0x0114` | `secManExportKey` | Security Frames |
| `0x0116` | `secManGetNetworkKeyInfo` | Security Frames |

`ember-7` speaks protocol 13, in which a status has one byte, message tags have one byte, and an incoming message carries
its origin in single fields. These layouts, and the status values of protocol 13, come from the driver in
[zigbee-herdsman](https://github.com/Koenkk/zigbee-herdsman) (MIT). Where that driver differs from the guide, the
simulator follows the driver: `leaveNetwork` takes one byte of options, `secManExportKey` answers with the context as well,
and the APS frame carries no radius.

A network that `formNetwork` has just started counts its frames without storing the counter, so a reset sends it back;
once `networkInit` has resumed the network, the counter is kept. This follows the description in `zigbee-host` (MIT).

## ASH

The framing follows Silicon Labs' UART Gateway Protocol Reference (UG101) as the zigbee-herdsman driver quotes it: control
bytes, CRC, byte stuffing, randomising, acknowledgement and repetition of frames.
