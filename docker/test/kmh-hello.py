#!/usr/bin/env python3
# Speaks the first step of the Colony Nexus client protocol to a server, as the mod does when it joins: one
# kmh.api.hello frame. With no RimWorld Together session behind it, a working server answers with a well-formed
# refusal (kmh.api.hello.ack, ok false), which shows that the protocol works through this port, not only that it is open.
#
#   kmh-hello.py <host> <port>
import json
import socket
import struct
import sys

host, port = sys.argv[1], int(sys.argv[2])
body = json.dumps({"kind": "kmh.api.hello", "v": 3, "data": {"v": 3, "username": "cn-image-test"}}).encode()

with socket.create_connection((host, port), timeout=15) as s:
    s.settimeout(15)
    s.sendall(struct.pack(">I", len(body)) + body)

    def read(n):
        buf = b""
        while len(buf) < n:
            chunk = s.recv(n - len(buf))
            if not chunk:
                sys.exit("the server closed the connection without answering")
            buf += chunk
        return buf

    header = struct.unpack(">I", read(4))[0]
    if header & 0x80000000:
        sys.exit("the answer is compressed, which a hello without a session never gets")
    reply = json.loads(read(header).decode())

print(json.dumps(reply))
data = reply.get("data") or {}
ok = reply.get("kind") == "kmh.api.hello.ack" and data.get("ok") is False and data.get("reason") in ("auth", "no_session")
sys.exit(0 if ok else 1)
