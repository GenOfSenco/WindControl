"""WindControl HTTPS gateway. Uses only Python's standard library."""

import argparse
import collections
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import re
import secrets
import ssl
import sys
import threading
import time


CHUNK = 256 * 1024
CAPACITY = 4 * CHUNK
IDLE = 120


class Session:
    def __init__(self):
        self.id = secrets.token_hex(16)
        self.tokens = [secrets.token_hex(32), secrets.token_hex(32)]
        self.buffers = [collections.deque(), collections.deque()]
        self.sizes = [0, 0]
        self.closed = [False, False]
        self.condition = threading.Condition()
        self.activity = time.monotonic()
        self.accepted = False

    def result(self, role):
        return {"Id": self.id, "Token": self.tokens[role]}

    def close(self, role):
        with self.condition:
            self.closed[role] = True
            self.activity = time.monotonic()
            self.condition.notify_all()

    def read(self, role):
        with self.condition:
            self.condition.wait_for(lambda: self.buffers[role] or any(self.closed), 10)
            self.activity = time.monotonic()
            if not self.buffers[role]:
                return (410 if any(self.closed) else 204), b""
            data = self.buffers[role].popleft()
            self.sizes[role] -= len(data)
            self.condition.notify_all()
            return 200, data

    def write(self, role, data):
        target = 1 - role
        with self.condition:
            ready = self.condition.wait_for(lambda: any(self.closed) or self.sizes[target] + len(data) <= CAPACITY, 16)
            if any(self.closed):
                return 410
            if not ready:
                return 503
            self.buffers[target].append(data)
            self.sizes[target] += len(data)
            self.activity = time.monotonic()
            self.condition.notify_all()
            return 204


class Gateway:
    def __init__(self, owner, client):
        self.owner = owner
        self.client = client
        self.sessions = {}
        self.waiting = collections.deque()
        self.condition = threading.Condition()
        self.owner_seen = 0

    def open(self):
        with self.condition:
            now = time.monotonic()
            if now - self.owner_seen > 25:
                return None
            for key, session in list(self.sessions.items()):
                if all(session.closed) or now - session.activity > IDLE or (not session.accepted and (session.closed[0] or now - session.activity > 30)):
                    session.close(0)
                    session.close(1)
                    del self.sessions[key]
            self.waiting = collections.deque(item for item in self.waiting if item.id in self.sessions)
            if len(self.sessions) >= 512 or len(self.waiting) >= 64:
                return None
            session = Session()
            self.sessions[session.id] = session
            self.waiting.append(session)
            self.condition.notify()
            return session

    def accept(self):
        with self.condition:
            self.owner_seen = time.monotonic()
            until = time.monotonic() + 10
            while True:
                while self.waiting:
                    session = self.waiting.popleft()
                    if not any(session.closed) and time.monotonic() - session.activity < 30:
                        session.accepted = True
                        return session
                left = until - time.monotonic()
                if left <= 0:
                    return None
                self.condition.wait(left)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def setup(self):
        super().setup()
        self.connection.settimeout(24)

    def log_message(self, _format, *_args):
        # Session URLs are intentionally absent from standard access logs.
        pass

    def respond(self, status, data=b"", content_type="application/octet-stream"):
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        if self.close_connection:
            self.send_header("Connection", "close")
        self.end_headers()
        if data:
            self.wfile.write(data)

    def object(self, data, status=200):
        self.respond(status, json.dumps(data, separators=(",", ":")).encode(), "application/json")

    def authorized(self, value):
        return hmac.compare_digest(self.headers.get("Authorization", "").encode("utf-8"), ("Bearer " + value).encode("ascii"))

    def route(self):
        gateway = self.server.gateway
        if self.command == "GET" and self.path == "/health":
            self.object({"service": "WindControl Gateway", "protocol": 1})
            return
        if self.command == "POST" and self.path == "/v1/sessions":
            if not self.authorized(gateway.client):
                self.respond(403)
                return
            session = gateway.open()
            if session is None:
                self.respond(503)
            else:
                self.object(session.result(0), 201)
            return
        if self.command == "GET" and self.path == "/v1/accept":
            if not self.authorized(gateway.owner):
                self.respond(403)
                return
            session = gateway.accept()
            if session is None:
                self.respond(204)
            else:
                self.object(session.result(1))
            return
        match = re.fullmatch(r"/v1/sessions/([a-f0-9]{32})(?:/(read|write))?", self.path)
        if match is None:
            self.respond(404)
            return
        session = gateway.sessions.get(match[1])
        if session is None:
            self.close_connection |= self.command == "POST"
            self.respond(410)
            return
        role = next((role for role, token in enumerate(session.tokens) if self.authorized(token)), None)
        if role is None:
            self.close_connection |= self.command == "POST"
            self.respond(403)
            return
        if self.command == "GET" and match[2] == "read":
            status, data = session.read(role)
            self.respond(status, data)
        elif self.command == "POST" and match[2] == "write":
            try:
                size = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                size = 0
            if not 0 < size <= CHUNK or "Transfer-Encoding" in self.headers:
                self.close_connection = True
                self.respond(413)
                return
            payload = self.rfile.read(size)
            if len(payload) != size:
                self.close_connection = True
                return
            self.respond(session.write(role, payload))
        elif self.command == "DELETE" and match[2] is None:
            session.close(role)
            self.respond(204)
        else:
            self.respond(405)

    def handle_api(self):
        try:
            # Requests without a body can be reused. On rejected body requests the buffered bytes must be dropped.
            if self.command == "POST" and not re.fullmatch(r"/v1/sessions/[a-f0-9]{32}/write", self.path):
                if self.headers.get("Content-Length", "0") != "0" or "Transfer-Encoding" in self.headers:
                    self.close_connection = True
                    self.respond(400)
                    return
            self.route()
        except (BrokenPipeError, ConnectionResetError, TimeoutError, OSError):
            self.close_connection = True

    do_GET = handle_api
    do_POST = handle_api
    do_DELETE = handle_api


class GatewayServer(ThreadingHTTPServer):
    def __init__(self, address):
        super().__init__(address, Handler)
        self.slots = threading.BoundedSemaphore(192)

    def process_request(self, request, client_address):
        if not self.slots.acquire(blocking=False):
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, client_address)
        except Exception:
            self.slots.release()
            raise

    def process_request_thread(self, request, client_address):
        try:
            super().process_request_thread(request, client_address)
        finally:
            self.slots.release()

    def handle_error(self, request, client_address):
        if not isinstance(sys.exc_info()[1], (ConnectionError, TimeoutError, ssl.SSLError)):
            super().handle_error(request, client_address)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", default="gateway-credentials.json", type=Path)
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", default=8765, type=int)
    parser.add_argument("--cert")
    parser.add_argument("--key")
    args = parser.parse_args()
    secrets_config = json.loads(args.config.read_text(encoding="utf-8-sig"))
    owner, client = secrets_config["OwnerSecret"], secrets_config["ClientSecret"]
    if owner == client or not all(re.fullmatch(r"[A-Fa-f0-9]{64}", item) for item in (owner, client)):
        parser.error("The gateway credentials are invalid")
    if bool(args.cert) != bool(args.key) or (args.bind not in ("127.0.0.1", "localhost") and not args.cert):
        parser.error("Public bind requires a TLS certificate and key. For a reverse proxy, bind to 127.0.0.1.")
    with GatewayServer((args.bind, args.port)) as server:
        server.gateway = Gateway(owner, client)
        if args.cert:
            tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            tls.minimum_version = ssl.TLSVersion.TLSv1_2
            tls.load_cert_chain(args.cert, args.key)
            server.socket = tls.wrap_socket(server.socket, server_side=True)
        print(f"READY {server.server_address}", flush=True)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pass


if __name__ == "__main__":
    main()
