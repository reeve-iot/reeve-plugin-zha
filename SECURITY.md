# Security policy

## Reporting a vulnerability

Report privately through GitHub private vulnerability reporting: use **Report a vulnerability** on this
repository's **Security** tab, or open
[a new advisory](https://github.com/reeve-iot/reeve-plugin-zha/security/advisories/new). Do not open a public
issue or pull request for a vulnerability.

Include the affected version, how to reproduce the problem, and what an attacker gains. We discuss the fix in the
advisory and publish it once a fixed release is out.

A vulnerability in Reeve itself belongs to [`reeve-iot/reeve`](https://github.com/reeve-iot/reeve/security).

## Supported versions

Security fixes go into the newest release. Upgrade to it before reporting a problem found on an older one.

## What the integration trusts

- The plugin runs inside the Reeve backend with the trust of any native plugin.
- The adapter runs as root, because it opens the Zigbee coordinator's serial device. Run it only on nodes where that is
  acceptable.
- The adapter talks to the backend over an outbound workload session, authenticated with a per-instance bearer token
  that Reeve issues. The token is sent as a header only and read again on every connect.
- The radio process opens no port. It talks to the adapter over its standard input and output, and to a coordinator in
  the network over an outbound TCP connection.
- That TCP connection has neither encryption nor a password, and the network key crosses it. Whoever reaches the
  coordinator's port controls the Zigbee network, so keep it in a network segment that only trusted machines reach.

## The network key

You supply the network key. Reeve passes it to the adapter as an environment variable, and the adapter hands it to the
radio process the same way. It is never logged, sent in a payload or written to a file by this project. The coordinator
stores it, as every Zigbee coordinator does. A key is used for one network only: a coordinator that lost its network
gets a new one only with a new key, because the frame counters start again. The network's identity, which is public in
the air, is derived from the key with a one-way function.

Anyone who holds the key and can hear the network can read and control it. A device that joins without an install code
receives the key protected only by a publicly known key. Use install codes where the device has one, and pair where
nobody listens.

An install code you enter is passed to the coordinator and kept in memory only until the device joins or the radio
process ends. A Texas Instruments coordinator keeps the code in its own memory, also when the pairing is cancelled.
