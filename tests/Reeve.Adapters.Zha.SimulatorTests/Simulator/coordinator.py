import argparse
import asyncio
import fcntl
import json
import os
import pty
import termios
import tty

from devices import Device
from ezsp import EmberCoordinator
from znp import ZStackCoordinator

PORT_RELEASE_SECONDS = 0.1


class OldZStackCoordinator(ZStackCoordinator):
    product = 2


COORDINATORS = {
    "z-stack": ZStackCoordinator,
    "z-stack-3.0": OldZStackCoordinator,
    "ember-6": lambda devices, storage: EmberCoordinator(devices, storage, 8, (6, 10, 3)),
    "ember-9": lambda devices, storage: EmberCoordinator(devices, storage, 19, (9, 0, 1)),
    "ember-7": lambda devices, storage: EmberCoordinator(devices, storage, 13, (7, 4, 3)),
    "ember-8": lambda devices, storage: EmberCoordinator(devices, storage, 14, (8, 0, 2)),
}


async def release_closed_port(secondary):
    while True:
        fcntl.ioctl(secondary, termios.TIOCNXCL)
        await asyncio.sleep(PORT_RELEASE_SECONDS)


def serial_port(coordinator):
    primary, secondary = pty.openpty()
    tty.setraw(secondary)
    os.set_blocking(primary, False)
    coordinator.write = lambda data: os.write(primary, data)
    asyncio.get_running_loop().add_reader(primary, lambda: coordinator.feed(os.read(primary, 4096)))
    return os.ttyname(secondary), release_closed_port(secondary)


class NetworkPort:
    def __init__(self, coordinator):
        self.coordinator = coordinator
        self.client = None
        self.cutting = False

    async def open(self):
        server = await asyncio.start_server(self.connected, "127.0.0.1", 0)
        return f"127.0.0.1:{server.sockets[0].getsockname()[1]}", server.serve_forever()

    async def connected(self, reader, writer):
        self.disconnect()
        self.client = writer
        self.coordinator.write = self.write
        while data := await reader.read(4096):
            if self.client is writer:
                self.coordinator.feed(data)
        writer.close()

    def write(self, data):
        if self.cutting:
            self.cutting = False
            self.client.write(data[:len(data) // 2])
            self.disconnect()
        else:
            self.client.write(data)

    def disconnect(self):
        self.coordinator.write = None
        if self.client:
            self.client.close()

    def control(self, action):
        if action == "cut":
            self.cutting = True
        else:
            self.disconnect()
            self.coordinator.restart()
        return {"ok": True}


async def main():
    arguments = argparse.ArgumentParser()
    arguments.add_argument("devices")
    arguments.add_argument("--storage")
    arguments.add_argument("--coordinator", choices=COORDINATORS, default="z-stack")
    arguments.add_argument("--network", action="store_true")
    options = arguments.parse_args()
    with open(options.devices) as file:
        devices = [Device(spec) for spec in json.load(file)]
    coordinator = COORDINATORS[options.coordinator](devices, options.storage)
    network = NetworkPort(coordinator)
    port, serving = await network.open() if options.network else serial_port(coordinator)

    async def answer(request):
        if request["action"] == "time":
            return await coordinator.ask_time(request)
        if request["action"] in ("cut", "restart"):
            return network.control(request["action"])
        return coordinator.control(request)

    async def control(reader, writer):
        while line := await reader.readline():
            writer.write(json.dumps(await answer(json.loads(line))).encode() + b"\n")
            await writer.drain()
        writer.close()

    server = await asyncio.start_server(control, "127.0.0.1", 0)
    print(json.dumps({"port": port, "control": server.sockets[0].getsockname()[1]}), flush=True)
    await asyncio.gather(server.serve_forever(), serving)


if __name__ == "__main__":
    asyncio.run(main())
