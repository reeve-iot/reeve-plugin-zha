import argparse
import asyncio
import fcntl
import json
import os
import pty
import struct
import termios
import tty

SREQ, AREQ, SRSP = 0x20, 0x40, 0x60
SYS, AF, ZDO, UTIL, APP = 0x01, 0x04, 0x05, 0x07, 0x0F
PORT_RELEASE_SECONDS = 0.1
COORDINATOR_IEEE = 0x00124B0011223344


def u16(value):
    return struct.pack("<H", value)


def u32(value):
    return struct.pack("<I", value)


def u64(value):
    return struct.pack("<Q", value)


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
            "attributes": {
                f"{cluster:04x}/{attribute:04x}": item.value
                for cluster, attributes in self.clusters.items()
                for attribute, item in attributes.items()
            },
        }


class Coordinator:
    def __init__(self, devices, storage):
        self.devices = devices
        self.storage = storage
        self.nv = {}
        self.extended = {}
        self.running = False
        self.permit = False
        self.sequence = 0
        self.write = None
        self.restore()

    def restore(self):
        if self.storage and os.path.exists(self.storage):
            with open(self.storage) as file:
                saved = json.load(file)
            self.nv = {int(key): bytes.fromhex(value) for key, value in saved["nv"].items()}
            self.extended = {key: bytes.fromhex(value) for key, value in saved["extended"].items()}
            for device in self.devices:
                device.joined = f"{device.ieee:016x}" in saved["joined"]

    def persist(self):
        if not self.storage:
            return
        with open(self.storage, "w") as file:
            json.dump({
                "nv": {key: value.hex() for key, value in self.nv.items()},
                "extended": {key: value.hex() for key, value in self.extended.items()},
                "joined": [f"{device.ieee:016x}" for device in self.devices if device.joined],
            }, file)

    def frame(self, kind, subsystem, command, data=b""):
        body = bytes([len(data), kind | subsystem, command]) + data
        check = 0
        for byte in body:
            check ^= byte
        if self.write:
            self.write(b"\xfe" + body + bytes([check]))

    def reply(self, subsystem, command, data=b"\x00"):
        self.frame(SRSP, subsystem, command, data)

    def indicate(self, subsystem, command, data):
        self.frame(AREQ, subsystem, command, data)

    def receive(self, first, command, data):
        kind, subsystem = first & 0xE0, first & 0x1F
        if (subsystem, command) == (SYS, 0x00):
            self.reset()
            return
        if kind != SREQ:
            return
        handler = {SYS: self.system, AF: self.application, ZDO: self.zdo, UTIL: self.util, APP: self.commission}
        handler[subsystem](command, data)

    def reset(self):
        options = self.nv.get(0x0003, b"\x00")[0]
        if options:
            for item in (0x003A, 0x0062, 0x0083, 0x0084, 0x002D, 0x0047, 0x0101):
                self.nv.pop(item, None)
            self.extended.clear()
            self.nv[0x0003] = b"\x00"
            for device in self.devices:
                device.joined = False
            self.persist()
        self.running = False
        self.permit = False
        self.indicate(SYS, 0x80, bytes([0, 2, 1, 2, 7, 1]))

    def ieee(self):
        return int.from_bytes(self.nv.get(0x0001, u64(COORDINATOR_IEEE)), "little")

    def system(self, command, data):
        if command == 0x01:
            self.reply(SYS, command, u16(0x0779))
        elif command == 0x02:
            self.reply(SYS, command, bytes([2, 1, 2, 7, 1]) + u32(20230507))
        elif command == 0x07:
            item = struct.unpack_from("<H", data)[0]
            existed = item in self.nv
            self.nv.setdefault(item, data[5:])
            self.reply(SYS, command, b"\x00" if existed else b"\x09")
        elif command == 0x08:
            item, offset = struct.unpack_from("<HB", data)
            value = self.nv.get(item)
            self.reply(SYS, command, b"\x02\x00" if value is None
                       else bytes([0, len(value[offset:])]) + value[offset:])
        elif command == 0x09:
            item, offset, length = struct.unpack_from("<HBB", data)
            self.nv[item] = self.nv.get(item, b"")[:offset] + data[4:4 + length]
            self.persist()
            self.reply(SYS, command)
        elif command == 0x12:
            self.nv.pop(struct.unpack_from("<H", data)[0], None)
            self.reply(SYS, command)
        elif command == 0x13:
            self.reply(SYS, command, u16(len(self.nv.get(struct.unpack_from("<H", data)[0], b""))))
        elif command in (0x30, 0x32, 0x33, 0x34):
            self.extended_storage(command, data)
        else:
            self.reply(SYS, command)

    def extended_storage(self, command, data):
        key = data[:5].hex()
        if command == 0x30:
            self.extended.setdefault(key, bytes(struct.unpack_from("<I", data, 5)[0]))
            self.reply(SYS, command)
        elif command == 0x32:
            self.reply(SYS, command, u32(len(self.extended.get(key, b""))))
        elif command == 0x33:
            offset, length = struct.unpack_from("<HB", data, 5)
            value = self.extended.get(key)
            self.reply(SYS, command, b"\x02\x00" if value is None
                       else bytes([0, len(value[offset:offset + length])]) + value[offset:offset + length])
        else:
            offset, length = struct.unpack_from("<HB", data, 5)
            self.extended[key] = self.extended.get(key, b"")[:offset] + data[8:8 + length]
            self.persist()
            self.reply(SYS, command)

    def util(self, command, data):
        self.reply(UTIL, command, b"\x00" + u64(self.ieee()) + u16(0) + bytes([7, 9 if self.running else 0, 0]))

    def commission(self, command, data):
        self.reply(APP, command)
        if command == 0x05 and data[0] & 0x04:
            extended = self.nv.get(0x002D, u64(1))
            self.nv[0x003A] = b"\x00" + self.nv.get(0x0062, bytes(16))
            self.extended["0107000000"] = u32(0) + extended
            self.persist()
            self.start()
            self.indicate(APP, 0x80, bytes([0, 0x04, 0]))

    def start(self):
        self.running = True
        self.indicate(ZDO, 0xC0, b"\x08")
        self.indicate(ZDO, 0xC0, b"\x09")

    def zdo(self, command, data):
        if command == 0x40:
            known = 0x003A in self.nv
            self.reply(ZDO, command, b"\x00" if known else b"\x02")
            if known:
                self.start()
        elif command == 0x50:
            mask = int.from_bytes(self.nv.get(0x0084, u32(1 << 11)), "little")
            self.reply(ZDO, command, u16(0) + bytes([9 if self.running else 0]) + self.nv.get(0x0083, u16(0xFFFF))
                       + u16(0) + self.nv.get(0x002D, u64(0)) + u64(0) + bytes([mask.bit_length() - 1]))
        elif command == 0x36:
            self.reply(ZDO, command)
            self.permit = data[3] > 0
            if self.permit:
                for device in self.devices:
                    if not device.joined and not device.waits:
                        self.join(device)
        elif command == 0x28:
            destination, sequence, cluster, length = struct.unpack_from("<HBHB", data)
            self.reply(ZDO, command)
            device = self.find(destination)
            if device:
                self.descriptor(device, sequence, cluster, data[6:6 + length])
        else:
            self.reply(ZDO, command)

    def join(self, device):
        device.joined = True
        self.persist()
        self.indicate(ZDO, 0xCA, u16(device.nwk) + u64(device.ieee) + u16(0))
        capabilities = 0x8E if device.router else 0x80
        self.zdo_message(device, 0x0013, 1, u16(device.nwk) + u64(device.ieee) + bytes([capabilities]))

    def find(self, nwk):
        return next((d for d in self.devices if d.nwk == nwk and d.joined and not d.silent), None)

    def zdo_message(self, device, cluster, sequence, data):
        self.indicate(ZDO, 0xFF, u16(device.nwk) + b"\x00" + u16(cluster) + b"\x00" + bytes([sequence])
                      + u16(0) + data)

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
            self.zdo_message(device, 0x8034, sequence, b"\x00")
            device.joined = False
            self.persist()
            self.indicate(ZDO, 0xC9, u16(device.nwk) + u64(device.ieee) + b"\x00\x00\x00")
            return
        else:
            answer = b"\x84"
        self.zdo_message(device, cluster | 0x8000, sequence, answer)

    def application(self, command, data):
        self.reply(AF, command)
        if command != 0x01:
            return
        destination, remote, local, cluster, transaction, _, _, length = struct.unpack_from("<HBBHBBBB", data)
        device = self.find(destination)
        self.indicate(AF, 0x80, bytes([0 if device else 0xE9, local, transaction]))
        if device:
            self.cluster_frame(device, cluster, data[10:10 + length])

    def cluster_message(self, device, cluster, payload):
        self.sequence = (self.sequence + 1) & 0xFF
        self.indicate(AF, 0x81, u16(0) + u16(cluster) + u16(device.nwk) + b"\x01\x01\x00\xc8\x00" + u32(0)
                      + bytes([self.sequence, len(payload)]) + payload)

    def cluster_frame(self, device, cluster, frame):
        control = frame[0]
        offset = 3 if control & 0x04 else 1
        sequence, command = frame[offset], frame[offset + 1]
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

    def report(self, device, cluster, attribute):
        item = device.clusters[cluster][attribute]
        self.cluster_message(device, cluster, bytes([0x18, 0x70, 0x0A]) + u16(attribute) + bytes([item.kind])
                             + item.encoded())

    def control(self, request):
        action = request["action"]
        if action == "state":
            return {"running": self.running, "permit": self.permit, "devices": [d.state() for d in self.devices]}
        device = next(d for d in self.devices if d.ieee == int(request["ieee"], 16))
        if action == "set":
            cluster, attribute = int(request["cluster"], 16), int(request["attribute"], 16)
            device.clusters[cluster][attribute].value = request["value"]
            self.report(device, cluster, attribute)
        elif action == "vendor":
            cluster, attribute = int(request["cluster"], 16), int(request["attribute"], 16)
            item = Attribute(device.clusters[cluster][attribute].kind, request["value"])
            self.cluster_message(device, cluster, b"\x1c\x5f\x11\x72\x0a" + u16(attribute) + bytes([item.kind]) + item.encoded())
        elif action == "send":
            body = bytes.fromhex(request.get("body", ""))
            first = 0x19 if request.get("server") else 0x11
            self.cluster_message(device, int(request["cluster"], 16), bytes([first, 0x71, request["command"]]) + body)
        elif action == "join":
            if not self.permit:
                return {"ok": False}
            self.join(device)
        elif action == "silent":
            device.silent = request["value"]
        elif action == "refuse":
            device.refuse = request["value"]
        elif action == "leave":
            device.joined = False
            self.persist()
            self.indicate(ZDO, 0xC9, u16(device.nwk) + u64(device.ieee) + b"\x00\x00\x00")
        return {"ok": True}


class Parser:
    def __init__(self, receive):
        self.receive = receive
        self.buffer = b""

    def feed(self, data):
        self.buffer += data
        while True:
            start = self.buffer.find(b"\xfe")
            if start < 0:
                self.buffer = b""
                return
            self.buffer = self.buffer[start:]
            if len(self.buffer) < 5 or len(self.buffer) < 5 + self.buffer[1]:
                return
            size = self.buffer[1]
            frame, self.buffer = self.buffer[1:4 + size], self.buffer[5 + size:]
            self.receive(frame[1], frame[2], frame[3:])


async def release_closed_port(secondary):
    while True:
        fcntl.ioctl(secondary, termios.TIOCNXCL)
        await asyncio.sleep(PORT_RELEASE_SECONDS)


async def main():
    arguments = argparse.ArgumentParser()
    arguments.add_argument("devices")
    arguments.add_argument("--storage")
    options = arguments.parse_args()
    with open(options.devices) as file:
        devices = [Device(spec) for spec in json.load(file)]
    coordinator = Coordinator(devices, options.storage)
    primary, secondary = pty.openpty()
    tty.setraw(secondary)
    os.set_blocking(primary, False)
    parser = Parser(coordinator.receive)
    coordinator.write = lambda data: os.write(primary, data)
    asyncio.get_running_loop().add_reader(primary, lambda: parser.feed(os.read(primary, 4096)))

    async def control(reader, writer):
        while line := await reader.readline():
            writer.write(json.dumps(coordinator.control(json.loads(line))).encode() + b"\n")
            await writer.drain()
        writer.close()

    server = await asyncio.start_server(control, "127.0.0.1", 0)
    print(json.dumps({"port": os.ttyname(secondary), "control": server.sockets[0].getsockname()[1]}), flush=True)
    await asyncio.gather(server.serve_forever(), release_closed_port(secondary))


asyncio.run(main())
