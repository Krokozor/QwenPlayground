#!/usr/bin/env python3
"""
QCP test module (stdio transport).

Speaks QCP (docs/QCP.md): length-prefixed frames on stdin/stdout.
  [4-byte LE length][1-byte kind][payload]
    kind=0x01 JSON  -> UTF-8 JSON envelope
    kind=0x02 BIN   -> [1-byte mime][2-byte LE id_len][id][raw bytes]

Tools:
  echo       -> response with text payload
  counter    -> increments a counter, response with the count
  png        -> response with ONE binary frame (a small generated PNG)
  multi_png  -> response with TWO binary frames (0..N test)
  emit_event -> emits an `event` (wake=true) + one PNG, then responds
  set_state  -> sends a `state` message, then responds

On connect the module sends `capabilities` first (handshake).
"""

import json
import os
import struct
import sys
import threading
import time
import zlib
from collections import deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


# ── PNG generation (no external deps) ────────────────────────────────────────
def make_png(width, height, rgb):
    """Minimal valid RGB PNG."""

    def chunk(typ, data):
        c = typ + data
        return (
            struct.pack(">I", len(data))
            + c
            + struct.pack(">I", zlib.crc32(c) & 0xFFFFFFFF)
        )

    sig = b"\x89PNG\r\n\x1a\n"
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)  # 8-bit RGB
    raw = bytearray()
    for _y in range(height):
        raw.append(0)  # filter: none
        for _x in range(width):
            raw.extend(bytes(rgb))
    idat = zlib.compress(bytes(raw))
    return sig + chunk(b"IHDR", ihdr) + chunk(b"IDAT", idat) + chunk(b"IEND", b"")


# ── QCP framing ──────────────────────────────────────────────────────────────
MIME_PNG = 1

# Транспортные потоки: stdio по умолчанию; --tcp режим подменяет на сокет
# (см. serve_tcp). Кадры одинаковы — протокол транспорт-агностичен (QCP.md §2).
_OUT = sys.stdout.buffer
_IN = sys.stdin.buffer


def write_frame(kind, payload):
    # Сериализация записи: request-handler (main thread), WebUI-поток и спонтанный
    # эмиттер не должны перемешать заголовок/тело кадров одного потока.
    with _write_lock:
        _OUT.write(struct.pack("<I", len(payload)) + bytes([kind]) + payload)
        _OUT.flush()
    log_wire("out", kind, payload)


def write_json(obj):
    write_frame(0x01, json.dumps(obj).encode("utf-8"))


def write_bin(fid, mime, data):
    idb = fid.encode("utf-8")
    payload = bytes([mime]) + struct.pack("<H", len(idb)) + idb + data
    write_frame(0x02, payload)


def read_exact(n):
    data = b""
    while len(data) < n:
        chunk = _IN.read(n - len(data))
        if not chunk:
            return None
        data += chunk
    return data


def read_frame():
    header = read_exact(5)
    if header is None:
        return None
    length = struct.unpack("<I", header[:4])[0]
    kind = header[4]
    payload = read_exact(length) if length else b""
    if payload is None:
        return None
    log_wire("in", kind, payload)
    return kind, payload


def parse_bin(payload):
    mime = payload[0]
    id_len = struct.unpack("<H", payload[1:3])[0]
    fid = payload[3 : 3 + id_len].decode("utf-8")
    data = payload[3 + id_len :]
    return fid, mime, data


# ── Wire log + locks (для WebUI и конкурентной записи) ───────────────────────
# Кольцевой буфер кадров в обе стороны — WebUI его опрашивает и рисует «живой»
# протокол. _write_lock сериализует запись в транспорт (request-handler + WebUI +
# спонтанный эмиттер). _state_line — последняя state-строка (для /api/status).
_wire_lock = threading.Lock()
_wire_log = deque(maxlen=500)
_write_lock = threading.Lock()
_wire_seq = 0
_start_time = time.time()
_state_line = ""
_transport = "stdio"


def _summarize_json(payload):
    """Короткая сводка JSON-кадра для wire-лога (дешёвый парсинг)."""
    try:
        env = json.loads(payload.decode("utf-8"))
    except Exception:
        return f"json ({len(payload)}b, unparsable)"
    t = env.get("type", "?")
    name = env.get("name") or ""
    refs = env.get("binary_refs") or []
    s = t
    if name:
        s += f" {name}"
    if refs:
        s += f" +{len(refs)}bin"
    return s


def log_wire(direction, kind, payload, raw_summary=None):
    """Записать кадр в wire-лог. raw_summary — для спец-случаев (garbage)."""
    global _wire_seq
    if raw_summary is not None:
        summary = raw_summary
        kind_label = "raw"
    elif kind == 0x02:
        try:
            id_len = struct.unpack("<H", payload[1:3])[0]
            fid = payload[3 : 3 + id_len].decode("utf-8", "replace")
            summary = f"bin {fid} ({len(payload) - 3 - id_len}b)"
        except Exception:
            summary = "bin ?"
        kind_label = "bin"
    else:
        summary = _summarize_json(payload)
        kind_label = "json"
    entry = {
        "t": round(time.time() - _start_time, 3),
        "dir": direction,
        "kind": kind_label,
        "summary": summary,
        "size": len(payload) + 5,
    }
    with _wire_lock:
        _wire_seq += 1
        entry["seq"] = _wire_seq
        _wire_log.append(entry)


# ── Module state ─────────────────────────────────────────────────────────────
_counter = 0


def send_capabilities():
    write_json(
        {
            "id": "cap-1",
            "type": "capabilities",
            "payload": {
                "name": "qcp-test",
                "version": "0.1.0",
                "tools": [
                    {
                        "name": "echo",
                        "description": "Echo back the input text.",
                        "input": {
                            "type": "object",
                            "properties": {"text": {"type": "string"}},
                        },
                    },
                    {
                        "name": "counter",
                        "description": "Increment and return the counter.",
                        "input": {"type": "object", "properties": {}},
                    },
                    {
                        "name": "png",
                        "description": "Return a small generated PNG (one binary frame).",
                        "input": {"type": "object", "properties": {}},
                    },
                    {
                        "name": "multi_png",
                        "description": "Return two PNGs (0..N binary frames).",
                        "input": {"type": "object", "properties": {}},
                    },
                    {
                        "name": "emit_event",
                        "description": "Emit an event with a PNG, then respond.",
                        "input": {"type": "object", "properties": {}},
                    },
                    {
                        "name": "set_state",
                        "description": "Send a state message, then respond.",
                        "input": {
                            "type": "object",
                            "properties": {"line": {"type": "string"}},
                        },
                    },
                    {
                        "name": "bad_state",
                        "description": "Send a MALFORMED state (payload.line is not a string), then respond. Tests read-loop resilience.",
                        "input": {"type": "object", "properties": {}},
                    },
                    {
                        "name": "early_bin",
                        "description": "Send the BIN frame BEFORE its envelope (tests early-binary buffering).",
                        "input": {"type": "object", "properties": {}},
                    },
                    {
                        "name": "crash",
                        "description": "Kill the module process immediately (tests auto-restart/liveness).",
                        "input": {"type": "object", "properties": {}},
                    },
                    {
                        "name": "query_chat",
                        "description": "Reverse query: ask the harness for chat state (chat.status / chat.focused / chat.list).",
                        "input": {
                            "type": "object",
                            "properties": {"name": {"type": "string"}},
                        },
                    },
                ],
                "events": [
                    {
                        "name": "test.event",
                        "wake": True,
                        "description": "Test event with a PNG.",
                    },
                    {
                        "name": "spontaneous.event",
                        "wake": True,
                        "description": "Module-initiated event after 5s (wakes the agent without a request).",
                    },
                    {"name": "error", "wake": True, "description": "Module error."},
                ],
                "state": {"branchable": True, "snapshots": True, "max_objects": 100},
                "shelf": {
                    "short": "QCP test module: echo, counter, PNG, events",
                    "long": "Test module for the QCP protocol (docs/QCP.md).",
                },
            },
        }
    )


def handle_request(req):
    global _counter
    req_id = req.get("id")
    name = req.get("name", "")
    payload = req.get("payload", {})
    chat = req.get("chat")

    if name == "echo":
        text = payload.get("text", "")
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": f"You said: {text} (chat={chat})"},
            }
        )

    elif name == "counter":
        _counter += 1
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": f"count={_counter}"},
            }
        )

    elif name == "png":
        png = make_png(8, 8, (255, 0, 0))  # 8x8 red
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": "one red 8x8 png"},
                "binary_refs": ["bin-1"],
            }
        )
        write_bin("bin-1", MIME_PNG, png)

    elif name == "multi_png":
        red = make_png(8, 8, (255, 0, 0))
        blue = make_png(8, 8, (0, 0, 255))
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": "two pngs: red + blue"},
                "binary_refs": ["bin-1", "bin-2"],
            }
        )
        write_bin("bin-1", MIME_PNG, red)
        write_bin("bin-2", MIME_PNG, blue)

    elif name == "emit_event":
        png = make_png(8, 8, (0, 255, 0))  # green
        # Event first (module-initiated), then the response to the request.
        write_json(
            {
                "id": "ev-1",
                "type": "event",
                "name": "test.event",
                "payload": {"note": "hello from the module", "chat": chat},
                "binary_refs": ["bin-ev"],
            }
        )
        write_bin("bin-ev", MIME_PNG, png)
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": "event emitted"},
            }
        )

    elif name == "set_state":
        line = payload.get("line", "state=unknown")
        write_json({"id": "st-1", "type": "state", "payload": {"line": line}})
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": "state set"},
            }
        )

    elif name == "bad_state":
        # Недоверенный payload: line — число, а не строка. Read-loop не должен умереть.
        write_json({"id": "st-bad", "type": "state", "payload": {"line": 12345}})
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": "bad state sent"},
            }
        )

    elif name == "early_bin":
        # BIN приходит РАНЬШЕ envelope — клиент буферизует и привязывает по id.
        png = make_png(8, 8, (0, 128, 255))
        write_bin("bin-early", MIME_PNG, png)
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": "bin sent before envelope"},
                "binary_refs": ["bin-early"],
            }
        )

    elif name == "crash":
        print("crash requested — exiting process", file=sys.stderr, flush=True)
        os._exit(1)

    elif name == "query_chat":
        # Reverse query (docs/QCP.md §12): модуль спрашивает состояние harness'а.
        # Шлёт query-кадр, читает response-кадр, возвращает payload.
        qname = payload.get("name", "chat.status")
        qid = "q-" + req_id
        write_json({"id": qid, "type": "query", "name": qname, "payload": {}})
        print(
            f"sent query '{qname}' (id={qid}), waiting for response",
            file=sys.stderr,
            flush=True,
        )
        # Читает следующий кадр (должен быть response на наш query).
        frame = read_frame()
        if frame is None or frame[0] != 0x01:
            write_json(
                {
                    "id": "resp-" + req_id,
                    "type": "response",
                    "ref": req_id,
                    "name": name,
                    "payload": {"text": f"query '{qname}': no response (EOF)"},
                }
            )
            return
        _, resp_payload = frame
        try:
            resp = json.loads(resp_payload.decode("utf-8"))
            result = resp.get("payload", {})
        except json.JSONDecodeError:
            result = {"error": "bad response"}
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": f"query '{qname}' → {json.dumps(result)}"},
            }
        )

    else:
        write_json(
            {
                "id": "resp-" + req_id,
                "type": "response",
                "ref": req_id,
                "name": name,
                "payload": {"text": f"Error: unknown tool {name}"},
            }
        )


def spontaneous_event_emitter(delay=5.0):
    """Спонтанное событие (module-initiated) через N секунд после коннекта.
    Тестирует wake: модуль будит агента БЕЗ запроса (агент должен быть idle).
    ВКЛЮЧАЕТСЯ ТОЛЬКО если env QCP_SPONTANEOUS=1 (иначе юнит-тесты не мешаем)."""
    import os

    if os.environ.get("QCP_SPONTANEOUS") != "1":
        return None

    def _emit():
        try:
            time.sleep(delay)
            print(
                f"emitting spontaneous event (after {delay}s)",
                file=sys.stderr,
                flush=True,
            )
            png = make_png(8, 8, (255, 165, 0))  # orange
            write_json(
                {
                    "id": "ev-spont",
                    "type": "event",
                    "name": "spontaneous.event",
                    "payload": {
                        "note": "I woke you up spontaneously! (no request from you)",
                        "delay": delay,
                    },
                    "binary_refs": ["bin-spont"],
                }
            )
            write_bin("bin-spont", MIME_PNG, png)
            # Обновим ambient state, чтобы оно было видно в state-блоке.
            write_json(
                {
                    "id": "st-spont",
                    "type": "state",
                    "payload": {"line": "spontaneous event emitted, waiting for agent"},
                }
            )
        except Exception as e:
            print(f"spontaneous event failed: {e}", file=sys.stderr, flush=True)

    t = threading.Thread(target=_emit, daemon=True)
    t.start()
    return t


# ── Module-originated emissions (WebUI триггерит их БЕЗ запроса от харнесса) ──
# Это демонстрация фич QCP «вживую»: модуль сам шлёт event/state/bin в транспорт.
# Кадры те же, что у request-хендлеров, но без response-части.

def emit_test_event():
    """test.event + PNG — модуль-инициируемое событие (будит агента, если он idle)."""
    png = make_png(8, 8, (0, 255, 0))  # green
    write_json(
        {
            "id": "ev-webui",
            "type": "event",
            "name": "test.event",
            "payload": {"note": "emitted from WebUI", "source": "webui"},
            "binary_refs": ["bin-webui"],
        }
    )
    write_bin("bin-webui", MIME_PNG, png)


def emit_state(line):
    global _state_line
    _state_line = line
    write_json({"id": "st-webui", "type": "state", "payload": {"line": line}})


def emit_spontaneous():
    """Спонтанное событие по требованию (как spontaneous_event_emitter, но по кнопке)."""
    png = make_png(8, 8, (255, 165, 0))  # orange
    write_json(
        {
            "id": "ev-spont-webui",
            "type": "event",
            "name": "spontaneous.event",
            "payload": {"note": "spontaneous event from WebUI"},
            "binary_refs": ["bin-spont-webui"],
        }
    )
    write_bin("bin-spont-webui", MIME_PNG, png)


def emit_bad_state():
    """Недоверенный state (line — число) — read-loop харнесса не должен умереть."""
    write_json({"id": "st-bad-webui", "type": "state", "payload": {"line": 12345}})


def emit_early_bin():
    """BIN РАНЬШЕ своего envelope — харнесс буферизует и привязывает по id."""
    png = make_png(8, 8, (0, 128, 255))
    write_bin("bin-early-webui", MIME_PNG, png)
    write_json(
        {
            "id": "resp-early-webui",
            "type": "response",
            "ref": "no-such-request",
            "name": "early_bin",
            "payload": {"text": "bin sent before envelope"},
            "binary_refs": ["bin-early-webui"],
        }
    )


def emit_garbage():
    """Не-кадровые байты в транспорт — проверка protocol-error handling харнесса."""
    garbage = b"THIS IS NOT A VALID QCP FRAME\n"
    with _write_lock:
        _OUT.write(garbage)
        _OUT.flush()
    log_wire("out", 0x00, garbage, raw_summary="garbage (not a frame)")


# ── WebUI (HTTP-сервер в фоновом потоке, без внешних зависимостей) ───────────
# Опрашивается браузером: /api/wire (живой лог кадров), /api/status, и кнопки
# /api/<feature>. Работает ОРТОГОНАЛЬНО транспорту QCP (stdio или tcp) — это
# отдельный HTTP-порт. Бинд только на 127.0.0.1 (не светим в сеть).

_WEBUI_HTML = None


def _load_webui_html():
    global _WEBUI_HTML
    if _WEBUI_HTML is None:
        path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "webui.html")
        try:
            with open(path, "rb") as f:
                _WEBUI_HTML = f.read()
        except OSError:
            _WEBUI_HTML = b"<h1>webui.html not found next to qcp_test_server.py</h1>"
    return _WEBUI_HTML


class WebUIHandler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass  # тишина в stderr от HTTP-доступов

    def _send(self, code, body, ctype="application/json"):
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.end_headers()
        self.wfile.write(body)

    def _send_json(self, obj, code=200):
        self._send(code, json.dumps(obj).encode("utf-8"))

    def do_GET(self):
        path = self.path.split("?")[0]
        if path == "/":
            self._send(200, _load_webui_html(), "text/html; charset=utf-8")
        elif path == "/api/wire":
            with _wire_lock:
                entries = list(_wire_log)
            self._send_json({"entries": entries})
        elif path == "/api/status":
            self._send_json(
                {
                    "name": "qcp-test",
                    "version": "0.1.0",
                    "transport": _transport,
                    "counter": _counter,
                    "state_line": _state_line,
                    "uptime": round(time.time() - _start_time, 1),
                    "wire_entries": len(_wire_log),
                }
            )
        else:
            self._send_json({"error": "not found"}, 404)

    def do_POST(self):
        path = self.path.split("?")[0]
        length = int(self.headers.get("Content-Length", 0) or 0)
        body = self.rfile.read(length) if length else b""
        try:
            data = json.loads(body) if body else {}
        except json.JSONDecodeError:
            data = {}

        if path == "/api/emit_event":
            emit_test_event()
            self._send_json({"ok": True})
        elif path == "/api/set_state":
            emit_state(str(data.get("line", "state=webui")))
            self._send_json({"ok": True})
        elif path == "/api/spontaneous":
            emit_spontaneous()
            self._send_json({"ok": True})
        elif path == "/api/bad_state":
            emit_bad_state()
            self._send_json({"ok": True})
        elif path == "/api/early_bin":
            emit_early_bin()
            self._send_json({"ok": True})
        elif path == "/api/garbage":
            emit_garbage()
            self._send_json({"ok": True})
        elif path == "/api/crash":
            # Сначала отвечаем браузеру, потом падаем через 200 мс.
            self._send_json({"ok": True, "note": "crashing in 200ms"})
            threading.Timer(0.2, lambda: os._exit(1)).start()
        else:
            self._send_json({"error": "not found"}, 404)


def start_webui(port):
    """Запустить WebUI HTTP-сервер в daemon-потоке. Вернуть (server, фактический порт)."""
    server = ThreadingHTTPServer(("127.0.0.1", port), WebUIHandler)
    actual = server.server_address[1]
    print(f"WEBUI-LISTENING {actual}", file=sys.stderr, flush=True)
    t = threading.Thread(target=server.serve_forever, daemon=True)
    t.start()
    return server, actual


def run_session():
    """Одна сессия: capabilities (handshake) + цикл кадров до EOF/разрыва."""
    send_capabilities()
    while True:
        frame = read_frame()
        if frame is None:
            break  # EOF
        kind, payload = frame
        if kind == 0x01:
            try:
                req = json.loads(payload.decode("utf-8"))
                handle_request(req)
            except json.JSONDecodeError as e:
                print(f"JSON error: {e}", file=sys.stderr, flush=True)
        elif kind == 0x02:
            fid, mime, data = parse_bin(payload)
            print(
                f"received bin {fid} (mime={mime}, {len(data)} bytes)",
                file=sys.stderr,
                flush=True,
            )
        else:
            print(f"unknown kind {kind}", file=sys.stderr, flush=True)


def serve_tcp(port):
    """TCP-режим: слушаем порт, обслуживаем подключения по очереди (QCP.md §2.1).

    Порт 0 → ОС сама назначает свободный; фактический номер печатается в stderr
    строкой 'TCP-LISTENING <port>' (тесты его парсят).
    """
    import socket

    global _OUT, _IN, _transport

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", port))
    srv.listen(4)
    actual = srv.getsockname()[1]
    _transport = f"tcp://127.0.0.1:{actual}"
    print(f"TCP-LISTENING {actual}", file=sys.stderr, flush=True)
    print(f"qcp-test module started ({_transport})", file=sys.stderr, flush=True)
    try:
        while True:
            conn, addr = srv.accept()
            print(f"qcp-test: connection from {addr}", file=sys.stderr, flush=True)
            _OUT = conn.makefile("wb")
            _IN = conn.makefile("rb")
            try:
                run_session()
            except Exception as e:
                print(f"session error: {e}", file=sys.stderr, flush=True)
            finally:
                for s in (_OUT, _IN):
                    try:
                        s.close()
                    except Exception:
                        pass
                conn.close()
                print("qcp-test: connection closed", file=sys.stderr, flush=True)
    finally:
        srv.close()


def main():
    args = sys.argv[1:]
    tcp_port = None
    webui_port = None
    if "--tcp" in args:
        i = args.index("--tcp")
        tcp_port = int(args[i + 1]) if i + 1 < len(args) and args[i + 1].isdigit() else 0
    if "--webui" in args:
        i = args.index("--webui")
        webui_port = int(args[i + 1]) if i + 1 < len(args) and args[i + 1].isdigit() else 8765

    # WebUI ортогонален транспорту QCP: отдельный HTTP-порт, работает с stdio и tcp.
    # Отказоустойчивость: если порт занят — логируем и продолжаем БЕЗ WebUI (модуль
    # всё равно работает как QCP-модуль; WebUI — надстройка, не ядро).
    if webui_port is not None:
        try:
            start_webui(webui_port)
        except OSError as e:
            print(
                f"WEBUI failed to start on port {webui_port}: {e} — continuing without WebUI",
                file=sys.stderr,
                flush=True,
            )

    if tcp_port is not None:
        serve_tcp(tcp_port)
        return

    print("qcp-test module started (stdio)", file=sys.stderr, flush=True)
    spontaneous_event_emitter(delay=5.0)
    run_session()


if __name__ == "__main__":
    main()
