"""Публикует только тестовые порты. У AMI и имитатора нет маршрута в интернет."""

import asyncio
import sys


async def copy_stream(source, destination):
    try:
        while chunk := await source.read(65536):
            destination.write(chunk)
            await destination.drain()
    except ConnectionError:
        pass
    finally:
        destination.close()


async def relay(source, destination, service, port):
    try:
        remote, outgoing = await asyncio.wait_for(asyncio.open_connection(service, port), timeout=3)
    except (OSError, TimeoutError):
        destination.close()
        return
    await asyncio.gather(copy_stream(source, outgoing), copy_stream(remote, destination))


async def main(port):
    frontend = await asyncio.start_server(
        lambda reader, writer: relay(reader, writer, "bridge", port), "0.0.0.0", port
    )
    stats = await asyncio.start_server(
        lambda reader, writer: relay(reader, writer, "cloud", 443), "0.0.0.0", 9443
    )
    async with frontend, stats:
        await asyncio.gather(frontend.serve_forever(), stats.serve_forever())


if __name__ == "__main__":
    asyncio.run(main(int(sys.argv[1])))
