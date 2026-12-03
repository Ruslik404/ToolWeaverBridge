# ToolWeaverBridge (v2.0) — Паспорт проекта и шпаргалка

## 1. Что это за проект
Локальный MCP-подобный мост на **C# (.NET 10)** и браузерное расширение для **Chromium (Manifest V3)**, связывающие бесплатные веб-чаты (**DeepSeek**, **Qwen**) с инструментами ОС на **Arch Linux (Hyprland / Wayland)** без использования платных API-ключей.

- **Репозиторий:** `~/ToolWeaverBridge` (`server/` — C#-бэкенд, `extension/` — расширение для браузера).
- **Веб-панель управления:** `http://localhost:5155` (переключение режимов `zenity`, рабочей директории, прав доступа, активных инструментов и живая лента логов).

## 2. Реализованные фичи и архитектура
- **Автозагрузка инструментов (`ITool`):** рефлексия при старте подхватывает классы из `server/Tools/` (`RUN_FISH`, `READ_FILE`, `WRITE_FILE`, `EDIT_FILE`, `ASK_USER`, `DESKTOP_NOTIFY`, `CREATE_NEW_TOOL`).
- **Надёжный парсер:** сбалансированный поиск JSON `{}` + блок `[[CODE]]...[[/CODE]]` после JSON + поддержка `\u0022` и `ContentBase64`.
- **Безопасность:** `BridgeConfig.ResolveSafePath` (изоляция внутри выбранной рабочей папки + переключатель полного доступа) и жёсткий стоп-лист опасных команд в `RUN_FISH`.
- **Автономность и память:**
  - Интерактивные опросы от ИИ через `ASK_USER` (каскад `zenity` → `kdialog` → `wofi` → `rofi`).
  - Автокликер кнопки `Continue`, защита от дублей после паузы (`processedSignatures`) и отправка больших выводов (> 2500 симв.) вложением в чат через `<input type="file">`.
  - Долговременная память агента через `lessons.md` и `diary/YYYY-MM-DD.md` (автоподгрузка в `GET /prompt`).
  - Автопроверка компиляции (`dotnet build`) в `CREATE_NEW_TOOL`.
- **Постоянные логи:** сохраняются в `server/bin/Debug/net10.0/logs/bridge.log` (переживают перезапуск).

## 3. Важно: фоновый автозапуск (`systemd --user`)
Сервер настроен как пользовательский демон `systemd` и **автоматически запускается при старте системы** в фоне на порту `5155`.

- **Файл юнита:** `~/.config/systemd/user/toolweaver.service`
- **Посмотреть статус / логи:**
  ```fish
  systemctl --user status toolweaver.service
  journalctl --user -u toolweaver.service -f
  ```
- **Перезапустить после правок кода:**
  ```fish
  systemctl --user restart toolweaver.service
  ```
- **Остановить временно (до следующей перезагрузки):**
  ```fish
  systemctl --user stop toolweaver.service
  ```
- **Полностью отключить автозапуск (чтобы не висел в фоне и не тратил RAM):**
  ```fish
  systemctl --user disable --now toolweaver.service
  ```
