# QCP Module Developer Guide

> **How to implement a QCP module.** This is the API reference for building a module that
> connects to the QwenPlayground harness over QCP.
>
> - **Protocol rationale & decisions** → [`QCP.md`](QCP.md) (the design doc).
> - **Reference implementation** → [`qcp_test_server.py`](../modules/demo/qcp_test_server.py) (a working Python module).
> - This doc answers *"how do I build a module"*, not *"why is the protocol designed this way"*.
>
> QCP is the harness's **internal** protocol for *our* external processes (Sandbox3D, future
> modules). It is **not** MCP — MCP is for third-party servers. A QCP module is a child process
> the harness spawns; it talks length-prefixed frames over stdio.

---

## 1. Overview

A QCP module is a **stdio process** the harness launches. The lifecycle:

```
harness spawns:  <command> <args...>          (e.g. python my_module.py)
   ↓
module sends:    capabilities                  (first message, on connect)
   ↓
harness ⇄ module:  request/response (tool calls)
module → harness:  event (wake), state (ambient), query (reverse)
   ↓
harness kills the process on disconnect / shutdown
```

**What a module provides:**
- **Tools** — functions the agent can call (the main capability).
- **Binary frames** — renders / binary observations attached to tool responses (0..N).
- **Events** — module-initiated messages that can wake the agent.
- **Ambient state** — a one-line status shown in the agent's `<state>` block.
- **Reverse queries** — the module asks the harness for its own state (read-only).

**What the harness provides to the module:**
- A stdin/stdout pipe (the transport).
- Tool calls (`request` frames) with a `chat` GUID.
- Responses to the module's reverse queries.

---

## 2. Transport & Framing

The transport is **stdio**. The whole stream is a sequence of **length-prefixed frames**
(not NDJSON). Every frame:

```
[4-byte LE length][1-byte kind][payload]
```

- `length` — number of bytes in `payload` (little-endian uint32), **excluding** the 5-byte header.
- `kind` — `0x01` = JSON frame, `0x02` = BIN frame.
- `payload` — the frame body.

### 2.1 JSON frame (`kind = 0x01`)

`payload` = UTF-8 encoded JSON **envelope** (see §3). This is how all messages (request,
response, event, state, capabilities, query) are carried.

### 2.2 BIN frame (`kind = 0x02`)

`payload` = a binary frame:

```
[1-byte mime][2-byte LE id_len][id][raw]
```

- `mime` — MIME tag (uint8): `1`=png, `2`=glb, `3`=obj, `4`=stl, `5`=txt, `0`=unknown.
- `id_len` — length of `id` (little-endian uint16).
- `id` — a short string (e.g. `"bin-1"`), referenced by the envelope's `binary_refs`.
- `raw` — the raw bytes (the render / binary data).

Binary frames are **not** base64-in-JSON; they are separate frames on the same stream.

### 2.3 Reading frames

Read exactly `length` payload bytes after the 5-byte header. **EOF** (0 bytes read) means the
peer closed the stream — the connection is over. A **partial frame** (stream closed mid-payload)
is a protocol error.

### 2.4 Size limits (shared constants)

Every frame's payload is capped at **64 MB** (`QcpProtocolLimits.MaxFramePayloadBytes`) — the
SAME limit on both sides. A frame larger than the cap is a protocol error: the receiver refuses
it and closes the connection. The largest legitimate payloads are a full-virtual-screen PNG
screenshot and a 40 MB file transfer (get_file/put_file) — if your data can exceed the cap,
chunk it or refuse gracefully with a text response (never send an oversized frame).

The canonical values live in **`qcp/shared/QcpProtocolLimits.cs`** — one file compiled into the
harness AND every module (frame kinds, header size, frame cap, mime tags, handshake-timeout
invariants). Do NOT re-declare these numbers privately on either side: two copies of a number
diverge (history: the remote module capped at 128 MB while the harness rejected >64 MB — a
screenshot between the caps killed the connection; bughunt iter-2 H1). The values are pinned by
unit tests on both sides, so a careless edit fails the build.

---

## 3. Envelope

Every JSON frame carries one **envelope** — a single JSON object:

```json
{
  "id": "req-1",
  "type": "request",
  "ref": null,
  "chat": "523105e8b25e42529bfd1ab8f4481d54",
  "name": "add_object",
  "payload": { "shape": "cube", "position": [0, 0, 0] },
  "binary_refs": []
}
```

| field | type | required | meaning |
|---|---|---|---|
| `id` | string | yes | Unique message id. |
| `type` | string | yes | `request` / `response` / `event` / `state` / `capabilities` / `query`. |
| `ref` | string? | no | For `response`: the `id` of the `request`/`query` it answers. |
| `chat` | string? | no | Chat GUID (harness→module). Lets the module differentiate chats. |
| `name` | string? | no | Tool name (request/response) or event name (event). |
| `payload` | object? | no | The message content (tool args / result / event data / state line). |
| `binary_refs` | string[] | no | Ids of BIN frames attached to this message. |

Fields that are null/empty are **omitted** on the wire (the harness only writes present fields).

---

## 4. Message Types

| type | direction | when | purpose |
|---|---|---|---|
| `capabilities` | module → harness | **first**, on connect | Declare tools, events, state, shelf. |
| `request` | harness → module | any time | The agent calls a tool. |
| `response` | module → harness | after a `request`/`query` | The result (text + 0..N binary frames). |
| `event` | module → harness | any time (module-initiated) | Wake the agent / notify. |
| `state` | module → harness | any time | Update the ambient state line. |
| `query` | module → harness | any time | Reverse query: ask the harness for its state. |

### 4.1 Capabilities (module → harness, first message)

The **first** frame the module sends must be `capabilities`. The harness waits for it
(15 s timeout). Format:

```json
{
  "id": "cap-1",
  "type": "capabilities",
  "payload": {
    "name": "my_module",
    "version": "0.1.0",
    "tools": [
      {
        "name": "add_object",
        "description": "Add a 3D object to the scene.",
        "input": {
          "type": "object",
          "properties": {
            "shape": { "type": "string" },
            "position": { "type": "array" }
          }
        }
      }
    ],
    "events": [
      { "name": "build_done", "wake": true, "description": "A build finished." },
      { "name": "log", "wake": false, "description": "A log line (ambient only)." }
    ],
    "state": { "branchable": true, "snapshots": true, "max_objects": 100 },
    "shelf": {
      "short": "3D modeling: add objects, render, build.",
      "long": "A full 3D scene editor. Activate to model, render, and build."
    }
  }
}
```

- **`tools`** — each has `name`, `description`, and `input` (a JSON Schema for the args).
  These become the agent's tools, namespaced `{module}_{tool}`.
- **`events`** — each has `name`, `wake` (bool), `description`. `wake: true` means the event
  wakes the agent; `wake: false` means it's ambient only. **`error` always wakes** (regardless).
- **`state`** — optional. `branchable`/`snapshots` gate state-management tools (see §10 of the
  design doc). `max_objects` is a hint.
- **`shelf`** — optional. `short`/`long` descriptions for the shelf table in the agent's prompt.

### 4.2 Request (harness → module)

The agent calls a tool. `name` is the tool name, `payload` is the args (matching the tool's
`input` schema), `chat` is the chat GUID.

```json
{ "id": "req-1", "type": "request", "name": "add_object",
  "chat": "523105e8...", "payload": { "shape": "cube", "position": [0, 0, 0] } }
```

### 4.3 Response (module → harness)

Answer a `request` (or `query`) with `ref` = the request's `id`. `payload` should include a
`text` field (the human/agent-readable result). Attach binary frames via `binary_refs`.

```json
{ "id": "resp-1", "type": "response", "ref": "req-1", "name": "add_object",
  "payload": { "text": "Added cube at (0,0,0)" },
  "binary_refs": ["bin-1"] }
```

Followed by the BIN frame(s) (order on the stream does not matter — they are bound by `id`):

```
[4-byte LE len][0x02][1-byte mime=1][2-byte LE id_len=5]["bin-1"][PNG bytes]
```

### 4.4 Event (module → harness)

Module-initiated. Can carry a payload and 0..N binary frames. Whether it wakes the agent is
governed by the `wake` flag declared in capabilities (and `error` always wakes).

```json
{ "id": "ev-1", "type": "event", "name": "build_done",
  "payload": { "note": "Build finished in 42s" }, "binary_refs": ["bin-ev"] }
```

### 4.5 State (module → harness)

Update the ambient state line. `payload.line` is the one-line status shown in the agent's
`<state>` block (label `qcp:<module>`).

```json
{ "id": "st-1", "type": "state", "payload": { "line": "scene=base, objects=7" } }
```

### 4.6 Query (module → harness)

Reverse query: the module asks the harness for its state. The harness answers with a
`response` (see §10).

```json
{ "id": "q-1", "type": "query", "name": "chat.status", "payload": {} }
```

---

## 5. Implementing a Tool

A tool is a function the agent can call. The flow:

1. The harness sends a `request` frame with `name` = your tool and `payload` = the args.
2. You execute the tool.
3. You send a `response` frame with `ref` = the request's `id`, `payload.text` = the result,
   and (optionally) `binary_refs` + BIN frames for renders.

**Rules:**
- The tool name in capabilities must match the `name` you handle.
- The `input` schema in capabilities is what the agent sees — keep it accurate.
- Always include a `text` field in the response payload (the agent reads it).
- If the tool fails, return a `text` describing the error (don't crash the process).

---

## 6. Binary Frames (Renders)

To attach a render (or any binary) to a tool response or event:

1. Write a **BIN frame** with a short `id` (e.g. `"bin-1"`), the `mime` tag, and the raw bytes.
2. Reference the `id` in the envelope's `binary_refs`.

The harness binds BIN frames to the envelope **by id** (order on the stream does not matter;
a BIN frame may even arrive before its envelope). The harness attaches them to the tool
message, so the agent **sees the render** in the next render (like a browser screenshot).

**MIME tags:** `1`=png (image), `2`=glb, `3`=obj, `4`=stl (3D models), `5`=txt (text),
`0`=unknown.

**You can attach 0..N frames** — a response with no binary is a normal text response.

---

## 7. Events & Wake

An **event** is a module-initiated message. Whether it **wakes** the agent:

- `wake: true` (declared in capabilities) → the agent is woken **if idle** (busy-guard:
  if the agent is mid-turn, the wake is dropped).
- `wake: false` → ambient only (no wake; the agent may see it in state).
- `name == "error"` → **always** wakes (regardless of the flag).

**Tip:** before emitting a wake event, you can query `chat.status` (§10) to check if the agent
is idle, and avoid "shooting into the smoke".

---

## 8. Ambient State

Send a `state` frame to update your one-line status. It appears in the agent's `<state>` block
as `qcp:<module>: <line>`. Update it when meaningful state changes (e.g. "building…",
"scene=base, objects=7"). The agent sees it **without** a tool call or wake.

---

## 9. Reverse Query

The module can ask the harness for its state (read-only). Send a `query` frame; the harness
answers with a `response` (`ref` = your query's `id`).

**Query types (MVP):**

| name | response payload |
|---|---|
| `chat.status` | `{"busy": bool}` — is the agent mid-turn? |
| `chat.focused` | `{"sessionId": "...", "busy": bool}` — the active chat. |
| `chat.list` | `[{"sessionId","busy","role"}]` — all chats. |

Unknown `name` → `{"error": "..."}`. This is **informational only** — the module cannot
control the harness.

---

## 10. Minimal Module (Python)

A "hello world" QCP module — framing + capabilities + one tool. The working file is
[`qcp_hello_module.py`](../qcp_hello_module.py) (verified: capabilities + ping + clean shutdown).

```python
import json, struct, sys

def write_json(obj):
    payload = json.dumps(obj).encode("utf-8")
    sys.stdout.buffer.write(struct.pack("<IB", len(payload), 0x01) + payload)
    sys.stdout.buffer.flush()

def read_frame():
    header = sys.stdin.buffer.read(5)
    if len(header) < 5:
        return None                      # EOF
    length, kind = struct.unpack("<IB", header)
    payload = sys.stdin.buffer.read(length) if length else b""
    return kind, payload

def main():
    # 1) Capabilities (first message).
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
    # 2) Read loop.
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
```

To run it in the harness, add to `settings.json`:

```json
"QcpModules": [
  { "Name": "hello", "Enabled": true, "Command": "python",
    "Args": ["path/to/hello_module.py"], "Description": "Hello module",
    "AutoRestart": false }
]
```

Then `qcp_reload` (or restart) to connect. **The module name must not contain `_`**
(namespaced tools are `{module}_{tool}`, parsed at the first underscore).

---

## 11. Reference Implementation

[`qcp_test_server.py`](../modules/demo/qcp_test_server.py) is a complete working module demonstrating:
- capabilities (tools, events, state, shelf),
- text tools (`echo`, `counter`),
- binary frames (`png` = 1 frame, `multi_png` = 2 frames),
- events (`emit_event`, and a spontaneous `spontaneous.event` gated by `QCP_SPONTANEOUS=1`),
- ambient state (`set_state`),
- reverse query (`query_chat`).

Read it as the canonical example.

---

## 12. Common Gotchas

- **Module name must not contain `_`** — namespaced tools are `{module}_{tool}`, parsed at the
  first underscore. A `_` in the name breaks tool routing (the harness rejects it on connect).
- **Flush stdout** — when stdout is a pipe it's block-buffered; flush after every frame
  (`sys.stdout.buffer.flush()` in Python), or the harness never sees your frames.
- **Drain stderr** — the harness pumps stderr to a log, but if you write more than the pipe
  buffer to stderr and the harness isn't reading, you'll block. Keep stderr output reasonable.
- **Capabilities first** — the harness waits for `capabilities` (15 s timeout,
  `QcpProtocolLimits.HarnessHandshakeTimeoutSeconds`). Send it immediately on connect, before
  reading any request. Token-gated modules: your auth-frame wait MUST be shorter than that
  (`ModuleAuthTimeoutSeconds` = 10 s), or your auth-error frame arrives after the timeout.
- **Respond to every request** — if you don't send a `response`, the agent's tool call hangs
  (until the harness tool-call timeout).
- **EOF = shutdown** — when stdin hits EOF, the harness is going away; exit cleanly.
- **Don't crash on a bad request** — return a `text` error in the response; a crashed process
  loses the in-flight call (it is restarted only if `AutoRestart` is enabled).
- **The harness does not auto-restart you by default.** Auto-restart is opt-in
  (`AutoRestart: true` in the module settings); manual disconnect through the harness
  (`qcp_disconnect`) suppresses it until the module is explicitly connected again. Don't rely on the harness
  keeping your process alive — persist state if it matters.

---

## 13. Quick Reference

| I want to… | I send… |
|---|---|
| Declare my tools/events | `capabilities` (first, on connect) |
| Answer a tool call | `response` (`ref` = request id, `payload.text`, optional `binary_refs`) |
| Attach a render | a BIN frame + its `id` in `binary_refs` |
| Wake the agent | `event` (`wake: true` in capabilities; `error` always wakes) |
| Update my status line | `state` (`payload.line`) |
| Ask if the agent is idle | `query` (`name: chat.status`) |
| Ask which chat is active | `query` (`name: chat.focused`) |
