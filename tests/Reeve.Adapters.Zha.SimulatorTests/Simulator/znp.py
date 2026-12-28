import struct

from devices import Network, u16, u32, u64

SREQ, AREQ, SRSP = 0x20, 0x40, 0x60
SYS, AF, ZDO, UTIL, APP = 0x01, 0x04, 0x05, 0x07, 0x0F
COORDINATOR_IEEE = 0x00124B0011223344


SECURITY_MATERIAL = "0107000000"


class ZStackCoordinator(Network):
    product = 1

    def count(self):
        item = self.extended.get(SECURITY_MATERIAL, bytes(12))
        counter = int.from_bytes(item[:4], "little") + 1
        self.extended[SECURITY_MATERIAL] = u32(counter) + item[4:]
        return counter

    def rewind(self):
        self.extended[SECURITY_MATERIAL] = u32(0) + self.extended[SECURITY_MATERIAL][4:]

    def admits(self, device):
        return not self.codes_only or device.ieee in self.codes

    def load(self, memory):
        self.buffer = b""
        self.codes_only = False
        self.codes = set()
        self.nv = {int(key): bytes.fromhex(value) for key, value in memory.get("nv", {}).items()}
        self.extended = {key: bytes.fromhex(value) for key, value in memory.get("extended", {}).items()}

    def save(self):
        return {
            "nv": {key: value.hex() for key, value in self.nv.items()},
            "extended": {key: value.hex() for key, value in self.extended.items()},
        }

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

    def frame(self, kind, subsystem, command, data=b""):
        body = bytes([len(data), kind | subsystem, command]) + data
        check = 0
        for byte in body:
            check ^= byte
        if self.write and not self.muted:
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

    def erase(self):
        self.nv.clear()
        self.extended.clear()

    def move(self):
        self.nv[0x0083] = bytes(byte ^ 0x5A for byte in self.nv[0x0083])

    def restart(self):
        self.buffer = b""
        self.reset()

    def reset(self):
        options = self.nv.get(0x0003, b"\x00")[0]
        if options:
            for item in (0x003A, 0x0062, 0x0083, 0x0084, 0x002D, 0x0047, 0x0101):
                self.nv.pop(item, None)
            self.extended.clear()
            self.nv[0x0003] = b"\x00"
            self.forget_devices()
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
            self.reply(SYS, command, bytes([2, self.product, 2, 7, 1]) + u32(20230507))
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
            self.changes += item == 0x0003 and any(data[4:4 + length])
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
        if command == 0x04:
            self.codes.add(int.from_bytes(data[1:9], "little"))
        elif command == 0x06:
            self.codes_only = bool(data[0])
        if command == 0x05 and data[0] & 0x04:
            extended = self.nv.get(0x002D, u64(1))
            if self.occupied:
                self.nv[0x0083] = u16(int.from_bytes(self.nv[0x0083], "little") + 1)
            self.nv[0x003A] = b"\x00" + self.nv.get(0x0062, bytes(16))
            self.extended[SECURITY_MATERIAL] = u32(0) + extended
            self.persist()
            self.start()
            self.indicate(APP, 0x80, bytes([0, 0x04, 0]))

    def start(self):
        self.running = True
        self.indicate(ZDO, 0xC0, b"\x08")
        self.indicate(ZDO, 0xC0, b"\x09")

    def zdo(self, command, data):
        if command == 0x40:
            known = 0x003A in self.nv and not self.denied
            self.denied = False
            self.reply(ZDO, command, b"\x00" if known else b"\x02")
            if known:
                self.start()
        elif command == 0x50:
            mask = int.from_bytes(self.nv.get(0x0084, u32(1 << 11)), "little")
            self.reply(ZDO, command, u16(0) + bytes([9 if self.running else 0]) + self.nv.get(0x0083, u16(0xFFFF))
                       + u16(0) + self.nv.get(0x002D, u64(0)) + u64(0) + bytes([mask.bit_length() - 1]))
        elif command == 0x36:
            self.reply(ZDO, command)
            self.open(data[3])
        elif command == 0x28:
            destination, sequence, cluster, length = struct.unpack_from("<HBHB", data)
            self.reply(ZDO, command)
            device = self.find(destination)
            if device:
                self.descriptor(device, sequence, cluster, data[6:6 + length])
        else:
            self.reply(ZDO, command)

    def arrived(self, device, rejoin=False):
        self.indicate(ZDO, 0xCA, u16(device.nwk) + u64(device.ieee) + u16(0))

    def departed(self, device):
        self.indicate(ZDO, 0xC9, u16(device.nwk) + u64(device.ieee) + b"\x00\x00\x00")

    def descriptor_message(self, device, cluster, sequence, data):
        self.indicate(ZDO, 0xFF, u16(device.nwk) + b"\x00" + u16(cluster) + b"\x00" + bytes([sequence])
                      + u16(0) + data)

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
