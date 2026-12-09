# qcp/ — папка внешних модулей

Здесь живут **всё про QCP (Qwen Context Protocol)** и сами внешние модули —
«внешние игрушки» харнесса QwenPlayground. Если ты это читаешь и не знаешь,
что делать — начни отсюда.

## Что такое QCP

Внутренний протокол связи харнесса с **нашими** модулями (не замена MCP — MCP
остаётся для сторонних серверов). Ключевые фичи поверх «обычного tool-вызова»:

- **бинарные фреймы** — рендеры/картинки идут first-class, а не base64-in-JSON;
- **events + wake** — модуль может сам разбудить агента (`Heartbeat.Wake`);
- **ambient state** — строка состояния модуля видна агенту в `<state>` без tool call;
- **shelf-интеграция** — модуль = внешняя группа инструментов;
- **chat GUID** — модуль видит, из какого чата пришёл запрос;
- **reverse query** — модуль может спросить read-only состояние харнесса.

Полная спека: [docs/QCP.md](docs/QCP.md) («почему») и
[docs/QCP-MODULE.md](docs/QCP-MODULE.md) («как реализовать модуль», на английском).

## Структура

```
qcp/
├── README.md            ← этот файл
├── docs/
│   ├── QCP.md           ← спека протокола (дизайн, решения, план)
│   ├── QCP-MODULE.md    ← developer guide: byte-layout, envelope, пример
│   └── DEVLOG.md        ← хронологический лог разработки (что, зачем, что сломали)
└── modules/
    ├── demo/            ← эталонный пример модуля (Python): qcp_test_server.py
    ├── sandbox3d/       ← Sandbox3D V2 — LLM-native 3D-редактор (C#), первый потребитель
    └── remote/          ← удалённый контроль машины (C#, TCP-транспорт): shell → файлы → десктоп → консоль
```

## Как подключить модуль

1. Напиши модуль (говорящий по QCP через stdio) — см. [docs/QCP-MODULE.md](docs/QCP-MODULE.md)
   и пример в [modules/demo/](modules/demo/).
2. Добавь запись в настройки `QcpModules` (через `set_setting`, PascalCase-ключи,
   либо UI «Настройки»): `Name` (без `_`!), `Command`, `Args`, `Enabled`, `Description`.
3. В чате: активируй shelf `qcp` → `qcp_reload` → модуль появится в таблице
   «QCP Modules» и в тулах `{module}_{tool}`.

## Как запустить демо

```
python qcp\modules\demo\qcp_test_server.py
```

Сам по себе он молчит (ждёт кадры на stdin) — его запускает харнесс. Для ручного
тестирования протокола можно гонять его вместе с `qcp_hello_module.py` (минимальный
«ping»-модуль, 45 строк — лучший способ увидеть wire format вживую).

## Где код харнесс-части

Реализация QCP-клиента в харнессе: `src/QwenPlayground.Core/Qcp/`
(QcpClient, QcpServerManager, QcpService, QcpStateAnnouncer, QcpToolRegistrar, QcpTools).
Обзор — в [ARCHITECTURE.md](../ARCHITECTURE.md) (секция QCP).
