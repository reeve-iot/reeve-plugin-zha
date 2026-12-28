import asyncio
import json
import os
import struct


def u16(value):
    return struct.pack("<H", value)


def u32(value):
    return struct.pack("<I", value)


def u64(value):
    return struct.pack("<Q", value)


TUYA = 0xEF00
TUYA_KINDS = {"raw": 0, "bool": 1, "value": 2, "enum": 4, "bitmap": 5}


class Datapoint:
    def __init__(self, kind, value):
        self.kind = TUYA_KINDS[kind]
        self.value = value

    def encoded(self):
        if self.kind == 0:
            data = bytes.fromhex(self.value)
        else:
            data = int(self.value).to_bytes(4 if self.kind == 2 else 1, "big", signed=self.kind == 2)
        return bytes([self.kind]) + len(data).to_bytes(2, "big") + data


class Attribute:
    def __init__(self, kind, value):
        self.kind = kind
        self.value = value

    def encoded(self):
        if self.kind == 0x42:
            text = self.value.encode()
            return bytes([len(text)]) + text
        size, signed = {
            0x10: (1, False), 0x18: (1, False), 0x19: (2, False), 0x20: (1, False), 0x21: (2, False),
            0x22: (3, False), 0x23: (4, False), 0x25: (6, False), 0x28: (1, True), 0x29: (2, True),
            0x2A: (3, True), 0x30: (1, False), 0x31: (2, False), 0xF0: (8, False),
        }[self.kind]
        return int(self.value).to_bytes(size, "little", signed=signed)


class Device:
    def __init__(self, spec):
        self.ieee = int(spec["ieee"], 16)
        self.nwk = int(spec["nwk"], 16)
        self.router = spec.get("router", False)
        self.device_id = int(spec.get("deviceId", "0x0000"), 16)
        self.outputs = [int(cluster, 16) for cluster in spec.get("outputs", [])]
        self.clusters = {
            int(cluster, 16): {
                int(attribute, 16): Attribute(int(definition[0], 16), definition[1])
                for attribute, definition in attributes.items()
            }
            for cluster, attributes in spec["clusters"].items()
        }
        self.datapoints = {int(number): Datapoint(*definition) for number, definition in spec.get("datapoints", {}).items()}
        self.time = None
        self.sequence = 0
        self.heard = -1
        self.collides = False
        self.told = asyncio.Event()
        self.joined = False
        self.waits = spec.get("waits", False)
        self.silent = False
        self.refuse = None
        self.commands = []
        self.reporting = []

    def state(self):
        return {
            "ieee": f"{self.ieee:016x}",
            "joined": self.joined,
            "commands": self.commands,
            "reporting": self.reporting,
            "datapoints": {str(number): item.value for number, item in self.datapoints.items()},
            "attributes": {
                f"{cluster:04x}/{attribute:04x}": item.value
                for cluster, attributes in self.clusters.items()
                for attribute, item in attributes.items()
            },
        }


class Network:
    def __init__(self, devices, storage):
        self.devices = devices
        self.storage = storage
        self.running = False
        self.permit = False
        self.sequence = 0
        self.write = None
        self.denied = False
        self.occupied = False
        self.muted = False
        self.changes = 0
        self.openings = 0
        self.restore()

    def restore(self):
        saved = {}
        if self.storage and os.path.exists(self.storage):
            with open(self.storage) as file:
                saved = json.load(file)
        self.load(saved.get("memory", {}))
        for device in self.devices:
            device.joined = f"{device.ieee:016x}" in saved.get("joined", [])

    def persist(self):
        if not self.storage:
            return
        with open(self.storage, "w") as file:
            json.dump({
                "memory": self.save(),
                "joined": [f"{device.ieee:016x}" for device in self.devices if device.joined],
            }, file)

    def forget_devices(self):
        for device in self.devices:
            device.joined = False

    def open(self, seconds):
        self.permit = seconds > 0
        self.openings += 1
        if self.permit:
            asyncio.get_running_loop().call_later(seconds, self.close, self.openings)
            for device in self.devices:
                if not device.joined and not device.waits:
                    self.join(device)

    def close(self, opening):
        if opening == self.openings:
            self.permit = False

    def hears(self, device):
        counter = self.count()
        if counter <= device.heard:
            return False
        device.heard = counter
        return True

    def rejoin(self, device):
        device.nwk = (device.nwk + 0x0100) & 0xFFF7
        self.arrived(device, rejoin=True)
        capabilities = 0x8E if device.router else 0x80
        self.descriptor_message(device, 0x0013, 1, u16(device.nwk) + u64(device.ieee) + bytes([capabilities]))

    def join(self, device):
        if not self.admits(device):
            return False
        device.joined = True
        device.heard = -1
        self.persist()
        self.arrived(device)
        capabilities = 0x8E if device.router else 0x80
        self.descriptor_message(device, 0x0013, 1, u16(device.nwk) + u64(device.ieee) + bytes([capabilities]))
        return True

    def admits(self, device):
        return True

    def leave(self, device):
        device.joined = False
        self.persist()
        self.departed(device)

    def find(self, nwk):
        return next((d for d in self.devices if d.nwk == nwk and d.joined and not d.silent), None)

    def descriptor(self, device, sequence, cluster, data):
        address = b"\x00" + u16(device.nwk)
        if cluster == 0x0000 or cluster == 0x0001:
            answer = b"\x00" + u64(device.ieee) + u16(device.nwk)
        elif cluster == 0x0002:
            kind = 0x01 if device.router else 0x02
            answer = address + bytes([kind, 0x40, 0x8E if device.router else 0x80]) + u16(0x1234) \
                + bytes([82]) + u16(82) + u16(0) + u16(82) + b"\x00"
        elif cluster == 0x0004:
            inputs = sorted(device.clusters)
            simple = b"\x01" + u16(0x0104) + u16(device.device_id) + b"\x01" + bytes([len(inputs)]) \
                + b"".join(map(u16, inputs)) + bytes([len(device.outputs)]) + b"".join(map(u16, device.outputs))
            answer = address + bytes([len(simple)]) + simple
        elif cluster == 0x0005:
            answer = address + b"\x01\x01"
        elif cluster in (0x0021, 0x0022):
            answer = b"\x00"
        elif cluster == 0x0034:
            self.descriptor_message(device, 0x8034, sequence, b"\x00")
            self.leave(device)
            return
        else:
            answer = b"\x84"
        self.descriptor_message(device, cluster | 0x8000, sequence, answer)

    def cluster_frame(self, device, cluster, frame):
        if not self.hears(device):
            return
        control = frame[0]
        offset = 3 if control & 0x04 else 1
        sequence, command = frame[offset], frame[offset + 1]
        if device.collides and cluster in device.clusters and device.clusters[cluster]:
            device.sequence = (sequence - 1) & 0xFF
            self.report(device, cluster, min(device.clusters[cluster]))
        body = frame[offset + 2:]
        attributes = device.clusters.get(cluster, {})
        answer = lambda code, data: self.cluster_message(device, cluster, bytes([0x18, sequence, code]) + data)
        if control & 0x03 == 0x01:
            self.cluster_command(device, cluster, sequence, command, body, control)
        elif command == 0x00:
            records = b""
            for (attribute,) in struct.iter_unpack("<H", body):
                item = attributes.get(attribute)
                records += u16(attribute) + (b"\x86" if item is None
                                             else b"\x00" + bytes([item.kind]) + item.encoded())
            answer(0x01, records)
        elif command == 0x02:
            self.write_attribute(device, cluster, answer, body)
        elif command == 0x06:
            device.reporting.append(f"{cluster:04x}")
            answer(0x07, b"\x00")
        elif command not in (0x01, 0x04, 0x07, 0x0A, 0x0B):
            answer(0x0B, bytes([command, 0x81]))

    def write_attribute(self, device, cluster, answer, body):
        attribute, kind = struct.unpack_from("<HB", body)
        item = device.clusters.get(cluster, {}).get(attribute)
        if item is None or item.kind != kind:
            answer(0x04, (b"\x86" if item is None else b"\x8d") + u16(attribute))
            return
        if device.refuse is not None:
            answer(0x04, bytes([device.refuse]) + u16(attribute))
            return
        item.value = int.from_bytes(body[3:], "little", signed=kind in (0x28, 0x29, 0x2A))
        answer(0x04, b"\x00")

    def cluster_command(self, device, cluster, sequence, command, body, control):
        device.commands.append({"cluster": f"{cluster:04x}", "command": command, "body": body.hex()})
        if cluster == TUYA:
            self.tuya_command(device, command, body)
            return
        status = device.refuse if device.refuse is not None else 0
        changed = []
        if status == 0 and cluster == 0x0006 and command in (0, 1, 2):
            item = device.clusters[cluster][0]
            item.value = command if command < 2 else 1 - item.value
            changed.append((cluster, 0))
        elif status == 0 and cluster == 0x0008 and command in (0, 4):
            device.clusters[cluster][0].value = body[0]
            changed.append((cluster, 0))
            if command == 4:
                device.clusters[0x0006][0].value = 1 if body[0] else 0
                changed.append((0x0006, 0))
        elif status == 0 and cluster == 0x0300 and command == 0x0A:
            device.clusters[cluster][7].value = struct.unpack_from("<H", body)[0]
            changed.append((cluster, 7))
        elif status == 0 and cluster == 0x0102 and command in (0, 1, 5):
            device.clusters[cluster][8].value = {0: 0, 1: 100}.get(command, body[0] if body else 0)
            changed.append((cluster, 8))
        elif status == 0 and cluster == 0x0101 and command in (0, 1):
            device.clusters[cluster][0].value = 1 if command == 0 else 2
            self.cluster_message(device, cluster, bytes([0x19, sequence, command, 0]))
            changed.append((cluster, 0))
        elif status == 0 and cluster not in (0x0003, 0x0004, 0x0500):
            status = 0x81
        answered = cluster == 0x0101 and command in (0, 1) and status == 0
        if not control & 0x10 and not answered:
            self.cluster_message(device, cluster, bytes([0x18, sequence, 0x0B, command, status]))
        elif status and not answered:
            self.cluster_message(device, cluster, bytes([0x18, sequence, 0x0B, command, status]))
        for changed_cluster, attribute in changed:
            self.report(device, changed_cluster, attribute)

    def tuya_command(self, device, command, body):
        if command == 0x24:
            device.time = body.hex()
            device.told.set()
        elif command == 0x03:
            self.tuya_report(device, sorted(device.datapoints))
        elif command == 0x00 and device.refuse is None:
            number, kind, length = body[2], body[3], int.from_bytes(body[4:6], "big")
            item = device.datapoints.get(number)
            if item and item.kind == kind and len(body) == 6 + length:
                item.value = int.from_bytes(body[6:], "big", signed=kind == 2)
                self.tuya_report(device, [number])

    def tuya_report(self, device, numbers):
        body = b"".join(bytes([number]) + device.datapoints[number].encoded() for number in numbers)
        self.cluster_message(device, TUYA, b"\x09\x72\x02\x00\x01" + body)

    def report(self, device, cluster, attribute):
        item = device.clusters[cluster][attribute]
        device.sequence = (device.sequence + 1) & 0xFF
        self.cluster_message(device, cluster, bytes([0x18, device.sequence, 0x0A]) + u16(attribute) + bytes([item.kind])
                             + item.encoded())

    async def ask_time(self, request):
        device = next(d for d in self.devices if d.ieee == int(request["ieee"], 16))
        device.told.clear()
        self.cluster_message(device, TUYA, b"\x09\x73\x24\x00\x01")
        await device.told.wait()
        return {"time": device.time}

    def control(self, request):
        action = request["action"]
        if action == "state":
            return {"changes": self.changes, "running": self.running, "permit": self.permit, "devices": [d.state() for d in self.devices]}
        if action in ("erase", "move", "deny", "occupy", "rewind", "mute"):
            if action == "erase":
                self.erase()
                self.forget_devices()
            elif action == "move":
                self.move()
            elif action == "rewind":
                self.rewind()
            elif action == "occupy":
                self.occupied = True
            elif action == "mute":
                self.muted = True
            else:
                self.denied = True
            self.persist()
            return {"ok": True}
        device = next(d for d in self.devices if d.ieee == int(request["ieee"], 16))
        if action == "set":
            cluster, attribute = int(request["cluster"], 16), int(request["attribute"], 16)
            device.clusters[cluster][attribute].value = request["value"]
            self.report(device, cluster, attribute)
        elif action == "datapoint":
            device.datapoints[request["number"]].value = request["value"]
            self.tuya_report(device, [request["number"]])
        elif action == "vendor":
            cluster, attribute = int(request["cluster"], 16), int(request["attribute"], 16)
            item = Attribute(device.clusters[cluster][attribute].kind, request["value"])
            self.cluster_message(device, cluster, b"\x1c\x5f\x11\x72\x0a" + u16(attribute) + bytes([item.kind]) + item.encoded())
        elif action == "send":
            body = bytes.fromhex(request.get("body", ""))
            first = 0x19 if request.get("server") else 0x11
            self.cluster_message(device, int(request["cluster"], 16), bytes([first, 0x71, request["command"]]) + body)
        elif action == "join":
            return {"ok": self.permit and self.join(device)}
        elif action == "rejoin":
            self.rejoin(device)
        elif action == "collide":
            device.collides = request["value"]
        elif action == "silent":
            device.silent = request["value"]
        elif action == "refuse":
            device.refuse = request["value"]
        elif action == "leave":
            self.leave(device)
        elif action == "return":
            self.leave(device)
            device.joined = True
            self.arrived(device, rejoin=True)
        return {"ok": True}
