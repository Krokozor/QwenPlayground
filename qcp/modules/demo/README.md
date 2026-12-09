# demo — эталонный QCP-модуль

Миниимальные примеры модулей, говорящих по QCP. Это **референс**: с него стоит
сверяться, когда пишешь свой модуль.

## Файлы

- **`qcp_test_server.py`** — полный тестовый модуль: echo, counter, генерация PNG
  (бинарные фреймы!), эмит events (включая спонтанные при `QCP_SPONTANEOUS=1`),
  ambient state. Используется юнит-тестами харнесса
  (`tests/QwenPlayground.Core.Tests/QcpClientTests.cs`, `QcpServerManagerTests.cs`)
  и живьём как модуль `qcpdemo` в настройках.
- **`qcp_hello_module.py`** — самый минимальный модуль (45 строк): capabilities +
  `ping`. Лучшее начало, чтобы прочитать wire format и понять, что происходит.

## Запуск

Модули говорят по stdio (length-prefixed кадры), поэтому запускает их харнесс.
Вручную для отладки:

```
python qcp_test_server.py
```

и скармливай кадры stdin (см. формат в [../../docs/QCP.md](../../docs/QCP.md) §2–3).

**TCP-режим** (харнесс подключается как клиент — задел для remote-модулей):

```
python qcp_test_server.py --tcp 0      # 0 → ОС назначит порт; печатает TCP-LISTENING <port>
```

В настройках такой модуль описывается полем `Url`: `tcp://127.0.0.1:<port>` (Command не нужен).

**WebUI** (отдельный HTTP-порт, ортогонален транспорту QCP — работает со stdio и tcp):

```
python qcp_test_server.py --webui 8765          # WebUI на http://localhost:8765
python qcp_test_server.py --tcp 0 --webui 8765  # TCP-модуль + WebUI
```

В браузере: **wire-view** живых кадров (в обе стороны), кнопки фич (Emit event, Spontaneous,
Set state, Early BIN) и **chaos-режим** (Bad state, Garbage, Crash — тест устойчивости
харнесса). Порт занят → модуль работает без WebUI (с логом). Страница — `webui.html`
рядом со скриптом (без внешних зависимостей). Модуль `qcpdemo` в настройках харнесса
уже с `--webui 8765`.

## Регистрация в харнессе

Модуль `qcpdemo` уже прописан в настройках (`QcpModules`). После правки путей —
`set_setting` (PascalCase JSON) → `qcp_reload` в чате.
