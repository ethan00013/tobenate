"""python -I rcon.py <command...>: one command over rcon, the reply printed.

port and password: RCON_PORT / RCON_PASSWORD from the environment, else rcon.port / rcon.password from a server.properties
(RCON_PROPERTIES, or the server folder next to bot/: ../../../server/server.properties). nothing is written into this file."""
import os, socket, struct, sys

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_PROPS = os.path.join(HERE, "..", "..", "..", "server", "server.properties")


def settings():
    props = {}
    path = os.environ.get("RCON_PROPERTIES") or DEFAULT_PROPS
    if os.path.isfile(path):
        with open(path, encoding="utf-8", errors="replace") as f:
            for line in f:
                line = line.strip()
                if line and line[0] not in "#!" and "=" in line:
                    k, v = line.split("=", 1)
                    props[k.strip()] = v.strip()
    port = int(os.environ.get("RCON_PORT") or props.get("rcon.port") or 25575)
    pw = os.environ.get("RCON_PASSWORD") or props.get("rcon.password")
    if not pw:
        raise SystemExit("no rcon password: set RCON_PASSWORD, or RCON_PROPERTIES to a server.properties with rcon.password")
    return port, pw


def rcon(cmd, port=None, pw=None):
    if port is None or pw is None:
        p, w = settings()
        port, pw = port or p, pw or w
    s = socket.create_connection(("127.0.0.1", port), timeout=10)

    def send(i, t, b):
        p = struct.pack("<ii", i, t) + b.encode() + b"\0\0"
        s.sendall(struct.pack("<i", len(p)) + p)

    def exactly(n):
        d = b""
        while len(d) < n:
            chunk = s.recv(n - len(d))
            if not chunk:
                raise ConnectionError("rcon connection closed")
            d += chunk
        return d

    def recv():
        n = struct.unpack("<i", exactly(4))[0]
        d = exactly(n)
        return struct.unpack("<ii", d[:8]) + (d[8:-2].decode(errors="replace"),)

    send(1, 3, pw)
    if recv()[0] == -1:
        raise SystemExit("the rcon password was refused")
    send(2, 2, cmd)
    r = recv()
    s.close()
    return r[2]


if __name__ == "__main__":
    print(rcon(" ".join(sys.argv[1:])))
