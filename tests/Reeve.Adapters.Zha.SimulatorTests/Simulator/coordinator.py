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
COORDINATORS = {
    "z-stack": ZStackCoordinator,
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


async def network_port(coordinator):
    async def connected(reader, writer):
        coordinator.write = writer.write
        while data := await reader.read(4096):
            coordinator.feed(data)
        writer.close()

    server = await asyncio.start_server(connected, "127.0.0.1", 0)
    return f"127.0.0.1:{server.sockets[0].getsockname()[1]}", server.serve_forever()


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
    port, serving = await network_port(coordinator) if options.network else serial_port(coordinator)

    async def control(reader, writer):
        while line := await reader.readline():
            request = json.loads(line)
            answer = await coordinator.ask_time(request) if request["action"] == "time" else coordinator.control(request)
            writer.write(json.dumps(answer).encode() + b"\n")
            await writer.drain()
        writer.close()

    server = await asyncio.start_server(control, "127.0.0.1", 0)
    print(json.dumps({"port": port, "control": server.sockets[0].getsockname()[1]}), flush=True)
    await asyncio.gather(server.serve_forever(), serving)


if __name__ == "__main__":
    asyncio.run(main())
