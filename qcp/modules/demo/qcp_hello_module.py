import json, struct, sys

def write_json(obj):
    payload = json.dumps(obj).encode("utf-8")
    sys.stdout.buffer.write(struct.pack("<IB", len(payload), 0x01) + payload)
    sys.stdout.buffer.flush()

def read_frame():
    header = sys.stdin.buffer.read(5)
    if len(header) < 5:
        return None
    length, kind = struct.unpack("<IB", header)
    payload = sys.stdin.buffer.read(length) if length else b""
    return kind, payload

def main():
    write_json({
        "id": "cap-1", "type": "capabilities",
        "payload": {
            "name": "hello", "version": "0.1.0",
            "tools": [{
                "name": "ping",
                "description": "Echo the input.",
                "input": {"type": "object", "properties": {"text": {"type": "string"}}}
            }],
            "events": [], "shelf": {"short": "Hello module.", "long": "A minimal QCP module."}
        }
    })
    while True:
        frame = read_frame()
        if frame is None:
            break
        kind, payload = frame
        if kind != 0x01:
            continue
        req = json.loads(payload.decode("utf-8"))
        if req.get("type") == "request" and req.get("name") == "ping":
            text = req.get("payload", {}).get("text", "")
            write_json({
                "id": "resp-" + req["id"], "type": "response", "ref": req["id"],
                "name": "ping", "payload": {"text": f"You said: {text}"}
            })

if __name__ == "__main__":
    main()
