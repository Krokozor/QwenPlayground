#!/usr/bin/env python3
"""
Minimal standalone QCP client for testing QCP modules over TCP.

Speaks the QCP protocol (qcp/docs/QCP-MODULE.md): length-prefixed frames
([4-byte LE length][1-byte kind][payload]) over a TCP socket. The harness is the
TCP client; this script plays the same role so a module can be tested without the
harness (and without the tool being in the agent's function list).

Usage:
    python test_qcp_client.py --port 8766 --tool shell --args "{\"command\":\"echo hello\"}"
    python test_qcp_client.py --port 8766 --tool shell            # default: echo test

Reads the capabilities frame, sends a tool request, prints the response (and any
BIN frames). Exit code 0 on success.
"""
import argparse
import json
import socket
import struct
import sys

MIME_NAMES = {0: "unknown", 1: "png", 2: "glb", 3: "obj", 4: "stl", 5: "txt"}


def write_frame(sock, kind, payload):
    sock.sendall(struct.pack("<I", len(payload)) + bytes([kind]) + payload)


def write_json(sock, obj):
    write_frame(sock, 0x01, json.dumps(obj).encode("utf-8"))


def read_exact(sock, n):
    data = b""
    while len(data) < n:
        chunk = sock.recv(n - len(data))
        if not chunk:
            return None
        data += chunk
    return data


def read_frame(sock):
    header = read_exact(sock, 5)
    if header is None:
        return None
    length = struct.unpack("<I", header[:4])[0]
    kind = header[4]
    payload = read_exact(sock, length) if length else b""
    if payload is None:
        return None
    return kind, payload


def parse_bin(payload):
    mime = payload[0]
    id_len = struct.unpack("<H", payload[1:3])[0]
    fid = payload[3 : 3 + id_len].decode("utf-8", "replace")
    data = payload[3 + id_len :]
    return fid, mime, data


def main():
    ap = argparse.ArgumentParser(description="Minimal QCP-over-TCP client for testing modules.")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--tool", default="shell")
    ap.add_argument("--args", default='{"command":"echo hello from qcp remote"}')
    ap.add_argument("--token", default=None, help="R6a: auth token to send in the auth frame")
    ap.add_argument("--timeout", type=float, default=30.0)
    args = ap.parse_args()

    try:
        sock = socket.create_connection((args.host, args.port), timeout=10)
    except OSError as e:
        print(f"ERROR: cannot connect to {args.host}:{args.port}: {e}", file=sys.stderr)
        return 2
    sock.settimeout(args.timeout)

    try:
        # 0) R6a auth: если задан токен — отправляем auth-кадр до capabilities.
        if args.token is not None:
            write_json(sock, {"id": "auth-test-1", "type": "auth", "payload": {"token": args.token}})

        # 1) Первый кадр: capabilities (или error — отказ в авторизации).
        frame = read_frame(sock)
        if frame is None or frame[0] != 0x01:
            print("ERROR: expected a JSON frame (capabilities or error)", file=sys.stderr)
            return 1
        env = json.loads(frame[1].decode("utf-8"))
        if env.get("type") == "error":
            print(f"ERROR: connection rejected: {env.get('payload', {}).get('message', '?')}", file=sys.stderr)
            return 3
        if env.get("type") != "capabilities":
            print(f"ERROR: expected capabilities, got type={env.get('type')}", file=sys.stderr)
            return 1
        caps = env.get("payload", {})
        tool_names = [t.get("name") for t in caps.get("tools", [])]
        print(f"capabilities: name={caps.get('name')} version={caps.get('version')} tools={tool_names}")
        if args.tool not in tool_names:
            print(f"WARNING: tool '{args.tool}' not in capabilities {tool_names}", file=sys.stderr)

        # 2) Tool request.
        write_json(
            sock,
            {
                "id": "req-test-1",
                "type": "request",
                "name": args.tool,
                "chat": "qcp-client-test",
                "payload": json.loads(args.args),
            },
        )

        # 3) Response (+ any BIN frames / state / events along the way).
        while True:
            frame = read_frame(sock)
            if frame is None:
                print("ERROR: EOF waiting for response", file=sys.stderr)
                return 1
            kind, payload = frame
            if kind == 0x02:
                fid, mime, data = parse_bin(payload)
                print(f"[BIN {fid}: {MIME_NAMES.get(mime, mime)}, {len(data)} bytes]")
                continue
            env = json.loads(payload.decode("utf-8"))
            etype = env.get("type")
            if etype == "response":
                print(f"response ({env.get('name')}, ref={env.get('ref')}):")
                print(env.get("payload", {}).get("text", ""))
                return 0
            if etype in ("state", "event"):
                print(f"[{etype} {env.get('name', '')}: {json.dumps(env.get('payload', {}))[:120]}]")
                continue
            print(f"[skipped {etype}]")
    finally:
        sock.close()


if __name__ == "__main__":
    sys.exit(main())
