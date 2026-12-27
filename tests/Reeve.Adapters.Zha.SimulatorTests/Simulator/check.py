import json
import os
import pathlib
import socket
import subprocess
import sys
import tempfile
import tty

HERE = pathlib.Path(__file__).parent


class Host:
    def __init__(self, storage):
        self.process = subprocess.Popen(
            [sys.executable, HERE / "coordinator.py", HERE / "network.json", "--storage", storage],
            stdout=subprocess.PIPE, text=True)
        endpoints = json.loads(self.process.stdout.readline())
        self.port = os.open(endpoints["port"], os.O_RDWR | os.O_NOCTTY)
        tty.setraw(self.port)
        self.control = socket.create_connection(("127.0.0.1", endpoints["control"])).makefile("rw")
        self.pending = []

    def close(self):
        self.process.kill()
        self.process.wait()
        os.close(self.port)

    def exactly(self, count):
        data = b""
        while len(data) < count:
            data += os.read(self.port, count - len(data))
        return data

    def frame(self):
        assert self.exactly(1) == b"\xfe"
        head = self.exactly(3)
        data = self.exactly(head[0])
        check = 0
        for byte in head + data:
            check ^= byte
        assert self.exactly(1)[0] == check
        return head[1:], data

    def until(self, wanted, accept=lambda data: True):
        for index, (command, data) in enumerate(self.pending):
            if command == wanted and accept(data):
                self.pending.pop(index)
                return data
        while True:
            command, data = self.frame()
            if command == wanted and accept(data):
                return data
            self.pending.append((command, data))

    def request(self, first, command, data=b""):
        body = bytes([len(data), first, command]) + data
        check = 0
        for byte in body:
            check ^= byte
        os.write(self.port, b"\xfe" + body + bytes([check]))
        if first & 0xE0 == 0x20:
            return self.until(bytes([first | 0x40, command]))

    def ask(self, **request):
        self.control.write(json.dumps(request) + "\n")
        self.control.flush()
        return json.loads(self.control.readline())


with tempfile.TemporaryDirectory() as folder:
    storage = os.path.join(folder, "nv.json")
    host = Host(storage)
    host.request(0x41, 0x00, b"\x01")
    host.until(b"\x41\x80")
    assert host.request(0x25, 0x40, b"\x64\x00") == b"\x02"
    key = bytes(range(16))
    for item, value in ((0x62, key), (0x83, b"\x21\x4a"), (0x84, (1 << 15).to_bytes(4, "little"))):
        assert host.request(0x21, 0x09, item.to_bytes(2, "little") + bytes([0, len(value)]) + value) == b"\x00"
    host.request(0x2F, 0x05, b"\x04")
    assert host.until(b"\x4f\x80")[:2] == b"\x00\x04"
    print("formed on channel", host.request(0x25, 0x50)[-1])
    host.request(0x25, 0x36, b"\x02\x00\x00\x3c\x00")
    print("joined", host.until(b"\x45\xca")[2:10][::-1].hex())
    host.ask(action="set", ieee="00158d0000000002", cluster="0402", attribute="0000", value=2315)
    report = host.until(b"\x44\x81", lambda data: data[2:4] == b"\x02\x04")
    print("temperature report", int.from_bytes(report[-4:-2] if report[-2:] == b"" else report[-2:], "little"))
    host.request(0x24, 0x01, b"\x01\x1a\x01\x01\x06\x00\x09\x30\x1e\x03" + b"\x01\x05\x01")
    assert host.until(b"\x44\x80") == b"\x00\x01\x09"
    answer = host.until(b"\x44\x81", lambda data: data[2:4] == b"\x06\x00")
    assert answer[17:] == b"\x18\x05\x0b\x01\x00"
    print("plug confirmed on, state", host.ask(action="state")["devices"][0]["attributes"]["0006/0000"])
    host.close()
    host = Host(storage)
    host.request(0x41, 0x00, b"\x01")
    host.until(b"\x41\x80")
    assert host.request(0x25, 0x40, b"\x64\x00") == b"\x00"
    print("resumed with", sum(d["joined"] for d in host.ask(action="state")["devices"]), "devices")
    host.close()
