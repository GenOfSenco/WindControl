"""WindControl central relay. Python 3.9+, no third-party packages."""

import argparse
import asyncio
import collections
import hashlib
import hmac
import json
from pathlib import Path
import secrets
import shutil
import ssl
import struct
import subprocess
import uuid
import zipfile


FRAME_LIMIT = 128 * 1024
BUFFER = 256 * 1024
RELEASE_PEER = "00000000000000000000000000000000"


async def packet(reader):
    length, = struct.unpack("!I", await reader.readexactly(4))
    if not 2 <= length <= FRAME_LIMIT:
        raise ValueError("bad frame size")
    result = json.loads(await reader.readexactly(length))
    if not isinstance(result, dict):
        raise ValueError("bad frame")
    return result


async def reply(writer, status, **fields):
    body = json.dumps({"Status": status, **fields}, separators=(",", ":")).encode()
    writer.write(struct.pack("!I", len(body)) + body)
    await asyncio.wait_for(writer.drain(), 10)


async def copy(source, destination):
    while True:
        data = await asyncio.wait_for(source.read(BUFFER), 120)
        if not data:
            return
        destination.write(data)
        await asyncio.wait_for(destination.drain(), 120)


async def bridge(client, client_writer, receiver, receiver_writer):
    tasks = [asyncio.create_task(copy(client, receiver_writer)),
             asyncio.create_task(copy(receiver, client_writer))]
    try:
        await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
    finally:
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)


class Waiting:
    def __init__(self, reader, writer):
        self.reader = reader
        self.writer = writer
        self.taken = False
        self.finished = asyncio.Event()


class Relay:
    def __init__(self, state, config):
        self.state = state
        self.devices = config["devices"]
        self.waiting = collections.defaultdict(collections.deque)
        self.connections = 0
        self.per_device = collections.Counter()

    async def accept(self, reader, writer):
        if self.connections >= 96:
            writer.close()
            return
        self.connections += 1
        authenticated = None
        try:
            hello = await asyncio.wait_for(packet(reader), 5)
            device = hello.get("Id")
            token = hello.get("Token")
            if not isinstance(device, str) or not isinstance(token, str) or len(token) != 64:
                return
            expected = self.devices.get(device)
            actual = hashlib.sha256(token.encode()).hexdigest()
            if expected is None or not hmac.compare_digest(expected, actual) or self.per_device[device] >= 16:
                await reply(writer, "denied")
                return
            self.per_device[device] += 1
            authenticated = device
            if hello.get("Action") == "listen":
                await self.listen(device, reader, writer)
            elif hello.get("Action") == "dial":
                target = hello.get("Target")
                if target == RELEASE_PEER:
                    await self.serve_release(reader, writer)
                elif isinstance(target, str) and target in self.devices and target != device:
                    await self.dial(device, target, reader, writer)
        except (OSError, EOFError, ValueError, asyncio.TimeoutError):
            pass
        finally:
            self.connections -= 1
            if authenticated is not None:
                self.per_device[authenticated] -= 1
            writer.close()

    async def listen(self, device, reader, writer):
        queue = self.waiting[device]
        if len(queue) >= 3:
            await reply(writer, "busy")
            return
        await reply(writer, "ok")
        listening = Waiting(reader, writer)
        queue.append(listening)
        try:
            await asyncio.wait_for(listening.finished.wait(), 30)
        except asyncio.TimeoutError:
            if listening.taken:
                await listening.finished.wait()
            else:
                queue.remove(listening)
                await reply(writer, "renew")

    async def dial(self, device, target, reader, writer):
        queue = self.waiting[target]
        while queue:
            receiver = queue.popleft()
            receiver.taken = True
            if receiver.reader.at_eof() or receiver.writer.is_closing():
                receiver.finished.set()
                continue
            try:
                await reply(receiver.writer, "paired", Peer=device)
                await reply(writer, "paired", Peer=target)
                await bridge(reader, writer, receiver.reader, receiver.writer)
            finally:
                receiver.finished.set()
            return
        await reply(writer, "offline")

    async def serve_release(self, reader, writer):
        await reply(writer, "paired", Peer=RELEASE_PEER)
        request = await asyncio.wait_for(packet(reader), 5)
        if request.get("Protocol") != 1 or request.get("Target") != RELEASE_PEER:
            return
        release_dir = self.state / "releases"
        manifest_path = release_dir / "manifest.json"
        if not manifest_path.is_file():
            await reply(writer, "missing")
            return
        manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
        version = manifest.get("Version", "")
        size = manifest.get("Size")
        if not isinstance(version, str) or len(version.split(".")) != 4 or any(not part.isdecimal() for part in version.split(".")):
            return
        if not isinstance(size, int) or not 1 <= size <= 32 * 1024 * 1024:
            return
        if request.get("Action") == "manifest":
            await reply(writer, "ok", Release=manifest)
            return
        if request.get("Action") != "release" or request.get("Version") != version:
            await reply(writer, "missing")
            return
        with (release_dir / ("WindControl-" + version + ".exe")).open("rb") as payload:
            if payload.seek(0, 2) != size:
                await reply(writer, "missing")
                return
            payload.seek(0)
            await reply(writer, "ok", Release=manifest)
            while True:
                chunk = payload.read(BUFFER)
                if not chunk:
                    break
                writer.write(chunk)
                await asyncio.wait_for(writer.drain(), 15)


def initialize(args):
    state = args.state.resolve()
    executable = args.app.resolve()
    if not executable.is_file():
        raise SystemExit("WindControl.exe is missing from this bundle")
    update_key = args.update_key.read_text(encoding="utf-8-sig").strip() if args.update_key else ""
    if update_key and ("<D>" in update_key or "<Modulus>" not in update_key or "<Exponent>" not in update_key):
        raise SystemExit("--update-key requires the PUBLIC key XML")
    state.mkdir(mode=0o700, parents=True, exist_ok=True)
    if (state / "server.json").exists():
        raise SystemExit("Server profiles already exist. Keep server.json and reuse the generated archives.")
    certificate = state / "certificate.pem"
    private = state / "certificate-key.pem"
    if certificate.exists() != private.exists():
        raise SystemExit("TLS certificate and key must be generated together")
    if not certificate.exists():
        openssl = args.openssl or shutil.which("openssl")
        if not openssl:
            raise SystemExit("Install OpenSSL on the server or supply --openssl with the executable path")
        subprocess.run([openssl, "req", "-x509", "-newkey", "rsa:3072", "-sha256", "-nodes", "-days", "3650",
                        "-subj", "/CN=WindControl relay", "-keyout", str(private), "-out", str(certificate)], check=True)
        private.chmod(0o600)
    fingerprint = hashlib.sha256(ssl.PEM_cert_to_DER_cert(certificate.read_text(encoding="ascii"))).hexdigest()

    clients = state / "clients"
    clients.mkdir(mode=0o700, exist_ok=True)
    (state / "releases").mkdir(exist_ok=True)
    profiles = [{"Id": uuid.uuid4().hex, "Name": name, "Token": secrets.token_hex(32)} for name in args.devices]
    for index, owner in enumerate(profiles, 1):
        contacts = [{"Id": peer["Id"], "Name": peer["Name"]} for peer in profiles if owner is not peer]
        if update_key:
            contacts.append({"Id": RELEASE_PEER, "Name": "Выпуски WindControl"})
        config = {**owner, "Host": args.public_host, "Port": args.port, "Certificate": fingerprint,
                  "Contacts": contacts, "UpdateKey": update_key}
        with zipfile.ZipFile(clients / f"WindControl-device-{index}.zip", "w", zipfile.ZIP_DEFLATED) as bundle:
            bundle.write(executable, "WindControl.exe")
            bundle.writestr("portable.json", json.dumps(config, ensure_ascii=False))
            bundle.writestr("START.txt", "Распакуйте оба файла в одну папку и запустите WindControl.exe.\n".encode("utf-8-sig"))
    config = {"port": args.port, "devices": {profile["Id"]: hashlib.sha256(profile["Token"].encode()).hexdigest() for profile in profiles}}
    with (state / "server.json").open("x", encoding="utf-8") as file:
        json.dump(config, file, indent=2)
    print(f"Created {len(profiles)} private client ZIPs in {clients}")


async def run_server(args):
    state = args.state.resolve()
    config = json.loads((state / "server.json").read_text(encoding="utf-8-sig"))
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.minimum_version = ssl.TLSVersion.TLSv1_2
    tls.load_cert_chain(state / "certificate.pem", state / "certificate-key.pem")
    listener = Relay(state, config)
    server = await asyncio.start_server(listener.accept, args.bind, args.listen_port or config["port"], ssl=tls, ssl_handshake_timeout=5)
    async with server:
        addresses = ", ".join(str(socket.getsockname()) for socket in server.sockets)
        print("READY " + addresses, flush=True)
        await server.serve_forever()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    init = commands.add_parser("init", help="make a TLS identity and one portable ZIP per device")
    init.add_argument("--state", type=Path, default=Path("state"))
    init.add_argument("--app", type=Path, default=Path(__file__).with_name("WindControl.exe"))
    init.add_argument("--public-host", required=True, help="public IP address or DNS name without protocol or port")
    init.add_argument("--port", type=int, default=443)
    init.add_argument("--devices", nargs="+", required=True)
    init.add_argument("--openssl")
    init.add_argument("--update-key", type=Path)
    serve = commands.add_parser("serve", help="start the encrypted relay")
    serve.add_argument("--state", type=Path, default=Path("state"))
    serve.add_argument("--bind", default="0.0.0.0")
    serve.add_argument("--listen-port", type=int)
    args = parser.parse_args()
    if args.command == "init":
        if not 1 <= args.port <= 65535 or not 2 <= len(args.devices) <= 10 or len(set(args.devices)) != len(args.devices):
            parser.error("Enter a TCP port and 2–10 unique device names")
        initialize(args)
    else:
        try:
            asyncio.run(run_server(args))
        except KeyboardInterrupt:
            pass


if __name__ == "__main__":
    main()
