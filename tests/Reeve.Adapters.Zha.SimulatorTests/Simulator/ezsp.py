import struct

from devices import Network, u16, u32, u64

FLAG, ESCAPE, CANCEL, SUBSTITUTE = 0x7E, 0x7D, 0x1A, 0x18
RESERVED = (FLAG, ESCAPE, 0x11, 0x13, SUBSTITUTE, CANCEL)
COORDINATOR_IEEE = 0x0CEFF6FFFE112233
ANY_DEVICE = 0xFFFFFFFFFFFFFFFF
WELL_KNOWN_KEY = b"ZigBeeAlliance09"
FIRST_SL_STATUS_VERSION = 14
WINDOW = 3

OK, INVALID_STATE, NETWORK_UP, NETWORK_DOWN, NOT_JOINED, NOT_FOUND, DELIVERY_FAILED = (
    0x0000, 0x0002, 0x0015, 0x0016, 0x0017, 0x002D, 0x0C02)
EMBER_STATUS = {
    OK: 0x00, INVALID_STATE: 0x70, NETWORK_UP: 0x90, NETWORK_DOWN: 0x91, NOT_JOINED: 0x93, NOT_FOUND: 0xB1,
    DELIVERY_FAILED: 0x66}

ALLOW_JOINS, INSTALL_CODE_ONLY = 0x01, 0x10
SECURED_BY_DEFAULT = 0x0100 | 0x0200


def crc(data):
    value = 0xFFFF
    for byte in data:
        value ^= byte << 8
        for _ in range(8):
            value = (value << 1) ^ 0x1021 if value & 0x8000 else value << 1
            value &= 0xFFFF
    return value


def randomized(data):
    mask, result = 0x42, bytearray()
    for byte in data:
        result.append(byte ^ mask)
        mask = (mask >> 1) ^ 0xB8 if mask & 1 else mask >> 1
    return bytes(result)


def stuffed(content):
    result = bytearray()
    for byte in content + crc(content).to_bytes(2, "big"):
        result += bytes([ESCAPE, byte ^ 0x20]) if byte in RESERVED else bytes([byte])
    return bytes(result) + bytes([FLAG])


class SerialLink:
    def __init__(self, receive, restarted):
        self.receive = receive
        self.restarted = restarted
        self.buffer = bytearray()
        self.escaped = False
        self.damaged = 0
        self.disconnect()

    def disconnect(self):
        self.connected = False
        self.expected = 0
        self.next = 0
        self.unconfirmed = []
        self.waiting = []

    def feed(self, data):
        for byte in data:
            if byte == CANCEL:
                self.buffer.clear()
                self.escaped = False
            elif byte == FLAG:
                content, self.buffer = bytes(self.buffer), bytearray()
                if content:
                    self.frame(content)
            elif byte == ESCAPE:
                self.escaped = True
            elif byte not in RESERVED:
                self.buffer.append(byte ^ 0x20 if self.escaped else byte)
                self.escaped = False

    def frame(self, content):
        body, check = content[:-2], content[-2:]
        if len(content) < 3 or crc(body).to_bytes(2, "big") != check:
            if self.connected:
                self.transmit(bytes([0xA0 | self.expected]))
            return
        first = body[0]
        if first == 0xC0:
            self.disconnect()
            self.restarted()
            self.connected = True
            self.transmit(b"\xc1\x02\x0b")
        elif not self.connected:
            return
        elif first & 0x80 == 0:
            self.confirmed(first & 7)
            if (first >> 4) & 7 == self.expected:
                self.expected = (self.expected + 1) & 7
                self.transmit(bytes([0x80 | self.expected]))
                self.receive(randomized(body[1:]))
            elif first & 0x08:
                self.transmit(bytes([0x80 | self.expected]))
            else:
                self.transmit(bytes([0xA0 | self.expected]))
        elif first & 0xE0 == 0x80:
            self.confirmed(first & 7)
        elif first & 0xE0 == 0xA0:
            self.confirmed(first & 7)
            for number, data in self.unconfirmed:
                self.data(number, data, 0x08)

    def confirmed(self, number):
        while self.unconfirmed and self.unconfirmed[0][0] != number:
            if (number - self.unconfirmed[0][0]) & 7 > WINDOW:
                return
            self.unconfirmed.pop(0)
        self.advance()

    def send(self, data):
        if self.connected:
            self.waiting.append(data)
            self.advance()

    def advance(self):
        while self.waiting and len(self.unconfirmed) < WINDOW:
            number, data = self.next, self.waiting.pop(0)
            self.next = (self.next + 1) & 7
            self.unconfirmed.append((number, data))
            self.data(number, data, 0)

    def data(self, number, data, repeated):
        content = bytes([number << 4 | repeated | self.expected]) + randomized(data)
        if self.damaged and not repeated:
            self.damaged -= 1
            self.write(stuffed(content)[:-3] + b"\x00\x00" + bytes([FLAG]))
        else:
            self.transmit(content)

    def transmit(self, content):
        self.write(stuffed(content))


class Reader:
    def __init__(self, data):
        self.data = data

    def take(self, count):
        if len(self.data) < count:
            raise ValueError("the command is too short")
        value, self.data = self.data[:count], self.data[count:]
        return value

    def number(self, count):
        return int.from_bytes(self.take(count), "little")

    def end(self):
        if self.data:
            raise ValueError("the command is too long")


class EmberCoordinator(Network):
    def __init__(self, devices, storage, version, release):
        self.version = version
        self.release = release
        self.link = SerialLink(self.receive, self.restart)
        self.link.write = lambda data: self.write and not self.muted and self.write(data)
        self.commands = {
            0x0002: self.add_endpoint, 0x0010: self.set_concentrator, 0x0015: self.set_manufacturer_code,
            0x0017: self.network_init, 0x0018: self.network_state, 0x001E: self.form_network,
            0x0020: self.leave_network, 0x0022: self.permit_joining, 0x0026: self.get_eui64, 0x0027: self.get_node_id,
            0x0028: self.get_network_parameters, 0x0034: self.send_unicast, 0x0036: self.send_broadcast,
            0x0052: self.get_configuration, 0x0053: self.set_configuration, 0x0055: self.set_policy,
            0x005A: self.set_source_routes, 0x0068: self.set_security, 0x006B: self.clear_transient_keys,
            0x0076: self.erase_key, 0x0099: self.set_power, 0x00AA: self.get_value, 0x00AB: self.set_value,
            0x00B1: self.clear_keys, 0x010F: self.export_link_key, 0x0111: self.import_transient_key,
            0x0114: self.export_key, 0x0116: self.get_key_info,
        }
        self.stored_counter = 0
        self.restart()
        super().__init__(devices, storage)

    def load(self, memory):
        self.parameters = bytes.fromhex(memory.get("parameters", ""))
        self.key = bytes.fromhex(memory.get("key", ""))
        self.counter = self.stored_counter = memory.get("counter", 0)

    def save(self):
        return {"parameters": self.parameters.hex(), "key": self.key.hex(), "counter": self.stored_counter}

    def erase(self):
        self.parameters = self.key = b""
        self.counter = self.stored_counter = 0

    def count(self):
        self.counter += 1
        if self.resumed:
            self.stored_counter = self.counter
        return self.counter

    def rewind(self):
        self.counter = self.stored_counter = 0

    def move(self):
        self.parameters = self.parameters[:8] + bytes(byte ^ 0x5A for byte in self.parameters[8:10]) + self.parameters[10:]

    def restart(self):
        self.running = False
        self.resumed = False
        self.counter = self.stored_counter
        self.permit = False
        self.latest = 0
        self.negotiated = False
        self.security = None
        self.endpoints = {}
        self.configuration = {}
        self.policies = {}
        self.transient = {}
        self.sequence = 0

    def feed(self, data):
        self.link.feed(data)

    def receive(self, frame):
        self.latest = frame[0]
        if len(frame) == 4 and frame[1:3] == b"\x00\x00":
            self.link.send(bytes([frame[0], 0x80, 0x00]) + self.version_report())
            self.negotiated = frame[3] == self.version
            return
        sequence, control, format, identifier = frame[0], frame[1], frame[2], int.from_bytes(frame[3:5], "little")
        if control != 0 or format != 1:
            raise ValueError("the frame control is not that of a command")
        if identifier == 0x0000:
            self.negotiated = frame[5:] == bytes([self.version])
            answer = self.version_report()
        elif not self.negotiated or identifier not in self.commands:
            identifier, answer = 0x0058, b"\x36"
        else:
            reader = Reader(frame[5:])
            self.after = []
            answer = self.commands[identifier](reader)
            reader.end()
        self.link.send(bytes([sequence, 0x80, 0x01]) + u16(identifier) + answer)
        if identifier in self.commands:
            for action in self.after:
                action()

    def callback(self, identifier, data):
        self.link.send(bytes([self.latest, 0x90, 0x01]) + u16(identifier) + data)

    def version_report(self):
        major, minor, patch = self.release
        return bytes([self.version, 2]) + u16(major << 12 | minor << 8 | patch << 4)

    def status(self, status):
        return bytes([EMBER_STATUS[status]]) if self.version < FIRST_SL_STATUS_VERSION else u32(status)

    def before_start(self, status=OK):
        return self.status(INVALID_STATE if self.running else status)

    def add_endpoint(self, reader):
        endpoint = reader.number(1)
        reader.take(5)
        inputs, outputs = reader.number(1), reader.number(1)
        reader.take(2 * (inputs + outputs))
        self.endpoints[endpoint] = (inputs, outputs)
        return self.before_start()

    def set_concentrator(self, reader):
        reader.take(10)
        return self.status(OK)

    def set_manufacturer_code(self, reader):
        reader.take(2)
        return b"" if self.version < FIRST_SL_STATUS_VERSION else u32(OK)

    def network_init(self, reader):
        reader.take(2)
        denied, self.denied = self.denied, False
        if not self.parameters or denied:
            return self.status(NOT_JOINED)
        self.resumed = True
        self.after.append(self.start)
        return self.status(OK)

    def start(self):
        self.running = True
        self.callback(0x0019, self.status(NETWORK_UP))

    def network_state(self, reader):
        return bytes([2 if self.running else 0])

    def set_security(self, reader):
        self.changes += 1
        bitmask = reader.number(2)
        reader.take(16)
        key = reader.take(16)
        reader.take(9)
        if bitmask & SECURED_BY_DEFAULT != SECURED_BY_DEFAULT:
            raise ValueError("the network would have no key")
        self.security = key
        return self.before_start()

    def form_network(self, reader):
        parameters = reader.take(20)
        if self.running or self.security is None or 1 not in self.endpoints or self.configuration.get(0x0C) != 2:
            return self.status(INVALID_STATE)
        self.parameters, self.key = parameters, self.security
        self.forget_devices()
        self.persist()
        self.after.append(self.start)
        return self.status(OK)

    def leave_network(self, reader):
        if self.version >= FIRST_SL_STATUS_VERSION:
            reader.take(1)
        self.changes += 1
        if not self.running:
            return self.status(INVALID_STATE)
        self.erase()
        self.running = False
        self.persist()
        self.after.append(lambda: self.callback(0x0019, self.status(NETWORK_DOWN)))
        return self.status(OK)

    def permit_joining(self, reader):
        seconds = reader.number(1)
        self.after.append(lambda: self.open(seconds))
        return self.status(OK if self.running else INVALID_STATE)

    def admits(self, device):
        policy = self.policies.get(0x00, 0)
        own = device.ieee in self.transient
        known = self.transient.get(ANY_DEVICE) == WELL_KNOWN_KEY and not policy & INSTALL_CODE_ONLY
        return bool(policy & ALLOW_JOINS) and (own or known)

    def arrived(self, device, rejoin=False):
        self.callback(0x0024, u16(device.nwk) + u64(device.ieee) + (b"\x00\x03" if rejoin else b"\x01\x00") + u16(0))

    def departed(self, device):
        self.callback(0x0024, u16(device.nwk) + u64(device.ieee) + b"\x02\x03" + u16(0))

    def get_eui64(self, reader):
        return u64(COORDINATOR_IEEE)

    def get_node_id(self, reader):
        return u16(0 if self.running else 0xFFFE)

    def get_network_parameters(self, reader):
        return self.status(OK if self.running else NOT_JOINED) + b"\x01" + (self.parameters or bytes(20))

    def aps_frame(self, reader):
        profile, cluster, source, target = struct.unpack("<HHBB", reader.take(6))
        options, group = reader.number(2), reader.number(2)
        reader.take(1)
        return profile, cluster, source, target, options, group

    def aps_bytes(self, profile, cluster, source, target, options=0, group=0):
        self.sequence = (self.sequence + 1) & 0xFF
        return struct.pack("<HHBBHHB", profile, cluster, source, target, options, group, self.sequence)

    def tag(self, reader):
        return reader.take(1 if self.version < FIRST_SL_STATUS_VERSION else 2)

    def send_unicast(self, reader):
        kind, destination = reader.number(1), reader.number(2)
        profile, cluster, source, target, options, group = self.aps_frame(reader)
        tag = self.tag(reader)
        content = reader.take(reader.number(1))
        if not self.running or kind != 0:
            return self.status(INVALID_STATE) + b"\x00"
        frame = self.aps_bytes(profile, cluster, source, target, options, group)
        device = self.find(destination)
        self.after.append(lambda: self.sent(kind, destination, frame, tag, OK if device else DELIVERY_FAILED))
        if device and profile == 0:
            self.after.append(lambda: self.descriptor(device, content[0], cluster, content[1:]))
        elif device:
            self.after.append(lambda: self.cluster_frame(device, cluster, content))
        return self.status(OK) + bytes([self.sequence])

    def sent(self, kind, destination, frame, tag, status):
        body = bytes([kind]) + u16(destination) + frame + tag
        self.callback(0x003F, (body + self.status(status) if self.version < FIRST_SL_STATUS_VERSION
                               else self.status(status) + body) + b"\x00")

    def send_broadcast(self, reader):
        modern = self.version >= FIRST_SL_STATUS_VERSION
        if modern:
            reader.take(2)
        destination = reader.number(2)
        if modern:
            reader.take(1)
        frame = self.aps_bytes(*self.aps_frame(reader))
        reader.take(1)
        tag = self.tag(reader)
        reader.take(reader.number(1))
        self.after.append(lambda: self.sent(6, destination, frame, tag, OK))
        return self.status(OK if self.running else INVALID_STATE) + bytes([self.sequence])

    def incoming(self, device, frame, content):
        if self.version < FIRST_SL_STATUS_VERSION:
            origin = b"\xc8\xce" + u16(device.nwk) + b"\xff\xff"
        else:
            origin = u16(device.nwk) + u64(device.ieee) + b"\xff\xff\xc8\xce" + u32(0)
        self.callback(0x0045, b"\x00" + frame + origin + bytes([len(content)]) + content)

    def descriptor_message(self, device, cluster, sequence, data):
        self.incoming(device, self.aps_bytes(0, cluster, 0, 0), bytes([sequence]) + data)

    def cluster_message(self, device, cluster, payload):
        self.incoming(device, self.aps_bytes(0x0104, cluster, 1, 1), payload)

    def get_configuration(self, reader):
        return self.status(OK) + u16(self.configuration.get(reader.number(1), 0))

    def set_configuration(self, reader):
        item, value = reader.number(1), reader.number(2)
        if not self.running:
            self.configuration[item] = value
        return self.before_start()

    def set_policy(self, reader):
        policy, decision = reader.number(1), reader.number(1)
        self.policies[policy] = decision
        return self.status(OK)

    def set_source_routes(self, reader):
        reader.take(1)
        return u32(0)

    def clear_transient_keys(self, reader):
        self.transient.clear()
        return b""

    def import_transient_key(self, reader):
        ieee, key = reader.number(8), reader.take(16)
        if self.version < FIRST_SL_STATUS_VERSION:
            reader.take(1)
        self.transient[ieee] = key
        return u32(OK)

    def erase_key(self, reader):
        reader.take(1)
        return self.status(NOT_FOUND)

    def clear_keys(self, reader):
        self.changes += 1
        return self.status(OK)

    def export_link_key(self, reader):
        index = reader.number(1)
        if self.version < FIRST_SL_STATUS_VERSION:
            return bytes(8 + 16 + 12) + u32(NOT_FOUND)
        return u32(NOT_FOUND) + bytes([4, index]) + bytes(16) + bytes(16 + 12)

    def export_key(self, reader):
        context = reader.take(18)
        status, key = (OK, {1: self.key, 2: bytes(16)}[context[0]]) if context[0] in (1, 2) and self.key else (NOT_FOUND, bytes(16))
        return key + u32(status) if self.version < FIRST_SL_STATUS_VERSION else u32(status) + key + context

    def get_key_info(self, reader):
        return u32(OK) + bytes([bool(self.key), 0, 0, 0]) + u32(self.counter)

    def set_power(self, reader):
        reader.take(1)
        return self.status(OK)

    def get_value(self, reader):
        if reader.number(1) != 0x11:
            return self.status(NOT_FOUND) + b"\x00"
        return self.status(OK) + b"\x07" + u16(397) + bytes([*self.release, 0, 0xAA])

    def set_value(self, reader):
        reader.take(1)
        reader.take(reader.number(1))
        return self.status(OK)

    def control(self, request):
        if request["action"] == "damage":
            self.link.damaged = request["frames"]
            return {"ok": True}
        return super().control(request) | {"undamaged": self.link.damaged}
