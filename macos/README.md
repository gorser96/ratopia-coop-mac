# Ratopia Co-op Mod на macOS

Мод полностью совместим с **нативной macOS-версией Ratopia** (Steam). Сетевой код и синхронизация написаны на переносимом C#; Windows-специфичными были только консоль отладки и опрос клавиш через Win32 — теперь они автоматически отключаются на macOS, а ввод работает через Unity Input System.

> **Важно:** для macOS нужен **BepInEx 5.4.23.6+ (macOS universal)**. В версии 5.4.23.2 был только Intel-бинарник; 5.4.23.6 содержит universal `libdoorstop.dylib` (Intel + Apple Silicon) и исправления загрузки плагинов на arm64.

---

## Быстрая установка (рекомендуется)

1. Установите **Ratopia** из Steam (macOS-версия).
2. Скачайте/склонируйте этот репозиторий.
3. В терминале:

```bash
cd ratopia-coop
chmod +x macos/install-macos.sh macos/build-macos.sh macos/uninstall-macos.sh macos/install-macos.command
./macos/install-macos.sh
```

Скрипт сам:
- находит папку игры (`~/Library/Application Support/Steam/steamapps/common/Ratopia`, `/Applications/Ratopia` или библиотеки из `libraryfolders.vdf`);
- скачивает **BepInEx 5.4.23.6 macOS universal** и распаковывает его рядом с `Ratopia.app`;
- прописывает `executable_name="Ratopia.app"` в `run_bepinex.sh` и делает скрипт исполняемым;
- скачивает platform-independent `RatopiaCoop-Plugins-Only` из последнего релиза (или использует локальную сборку, если она уже есть);
- снимает карантин Gatekeeper с установленных файлов.

> Чтобы поставить именно сборку этого форка (с исправлением геймпада), сначала выполните `./macos/build-macos.sh` или передайте папку/zip с плагинами вторым аргументом. Иначе скрипт скачает официальные плагины из upstream-релиза.

Если игра установлена в нестандартное место:

```bash
./macos/install-macos.sh "/путь/к/папке/с/Ratopia.app"
```

Либо двойной клик по `macos/install-macos.command` (если macOS не даёт запустить — правый клик → **Open**).

### Запуск через Steam

Откройте **Steam → Ratopia → Свойства → Параметры запуска** и укажите:

```text
"/Users/ВАШ_ПОЛЬЗОВАТЕЛЬ/Library/Application Support/Steam/steamapps/common/Ratopia/run_bepinex.sh" %command%
```

Путь обязательно в кавычках (в нём есть пробелы). После этого запускайте игру как обычно из Steam.

При первом запуске:
- разрешите **Local Network** (System Settings → Privacy & Security → Local Network → Ratopia), иначе не будет работать LAN-поиск и UDP-порт `7777`;
- если macOS спросит про входящие соединения для Ratopia — нажмите **Allow**.

---

## Ручная установка

1. Скачайте [BepInEx 5.4.23.6 macOS universal](https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_macos_universal_5.4.23.6.zip).
2. Распакуйте архив **в папку, где лежит `Ratopia.app`** (не внутрь `.app`):
   ```text
   .../steamapps/common/Ratopia/
   ├── Ratopia.app/
   ├── BepInEx/
   │   ├── core/
   │   └── plugins/
   ├── libdoorstop.dylib
   ├── run_bepinex.sh
   └── .doorstop_version
   ```
3. В `run_bepinex.sh` установите:
   ```sh
   executable_name="Ratopia.app"
   ```
4. Сделайте скрипт исполняемым:
   ```bash
   chmod +x run_bepinex.sh
   ```
5. Скопируйте плагины:
   ```text
   BepInEx/plugins/
   ├── RatopiaCoop/
   │   ├── RatopiaCoop.dll
   │   └── LiteNetLib.dll
   └── RatopiaUnitBrain/
       └── RatopiaUnitBrain.dll
   ```
   Готовые DLL можно взять из `RatopiaCoop-Plugins-Only-*.zip` (они одинаковы для Windows и macOS) или собрать самостоятельно (см. ниже).
6. Пропишите launch option в Steam (см. выше) и запустите игру.

---

## Горячие клавиши на macOS

| Клавиши | Действие |
|---|---|
| **Fn+F9** | Открыть/закрыть меню кооператива |
| **Ctrl+Shift+M** или **⌘+Shift+M** | Универсальная альтернатива (работает без Fn) |
| **Enter** | Чат |
| **Клик по плашке** `[RATOPIA CO-OP]` сверху | Открыть/закрыть меню |

На клавиатурах Mac клавиши F9–F11 по умолчанию заняты системными функциями, поэтому основной безопасный вариант — **Ctrl/Cmd+Shift+M** либо удержание **Fn**.

---

## Сборка из исходников на macOS

Требуется [.NET SDK 6.0+](https://dotnet.microsoft.com/download) (Xcode не нужен).

```bash
# 1. Установите BepInEx (скрипт также поставит готовые плагины)
./macos/install-macos.sh

# 2. Соберите плагины прямо в папку игры
./macos/build-macos.sh
```

Или вручную:

```bash
export RATOPIA_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Ratopia"
dotnet build unitbrain/RatopiaUnitBrain.csproj -c Release
dotnet build coop/RatopiaCoop.csproj -c Release
```

Проекты автоматически определяют раскладку игры:
- Windows: `<game>/Ratopia_Data/Managed`;
- macOS: `<game>/Ratopia.app/Contents/Resources/Data/Managed`;
- BepInEx: `<game>/BepInEx/core`.

Путь к игре можно переопределить через `RATOPIA_DIR` или `-p:RatopiaDir=...`.

---

## Совместимость Windows ↔ macOS

Хост и клиент могут быть на разных ОС. Требования:
- одинаковая версия мода у обоих игроков;
- UDP-порт `7777` доступен (для VPN/Radmin/ZeroTier/Tailscale — как обычно);
- при подключении по IP используйте адрес хоста в общей сети.

---

## Диагностика

**Лог мода:**
```text
<game>/BepInEx/LogOutput.log
```
Ищите строки `[RatopiaCoop]`, `[CoopGUI]`, `[SaveTransferManager]`.

**Игра не запускается / нет лога BepInEx**
- проверьте, что в launch options путь к `run_bepinex.sh` указан в кавычках и абсолютный;
- проверьте `chmod +x run_bepinex.sh`;
- запустите вручную из терминала:
  ```bash
  cd "$HOME/Library/Application Support/Steam/steamapps/common/Ratopia"
  ./run_bepinex.sh Ratopia.app
  ```

**`Bad CPU type in executable`**
- установите Rosetta 2 (нужна только для Intel-only игр/сборок):
  ```bash
  softwareupdate --install-rosetta --agree-to-license
  ```
- BepInEx 5.4.23.6 сам выбирает arm64 для universal-игры и x86_64 для Intel-игры.

**macOS блокирует `libdoorstop.dylib` / «повреждённый» файл**
```bash
xattr -dr com.apple.quarantine "<game>/BepInEx"
xattr -d com.apple.quarantine "<game>/libdoorstop.dylib"
xattr -d com.apple.quarantine "<game>/run_bepinex.sh"
```
Затем System Settings → Privacy & Security → **Open Anyway**, если появится.

**Не находится хост в LAN**
- разрешите Local Network для Ratopia;
- проверьте, что хост нажал «Create LAN Server» и порт `7777` не занят;
- попробуйте прямое подключение по IP (меню F9 → Direct Connect).

**После обновления игры мод пропал**
- Steam обновляет `Ratopia.app`, но BepInEx лежит рядом и обычно сохраняется;
- если что-то сломалось, повторно запустите `./macos/install-macos.sh` (конфиги и плагины в `BepInEx/` сохраняются).

---

## Удаление

```bash
./macos/uninstall-macos.sh
```

Скрипт удалит `BepInEx/`, `libdoorstop.dylib`, `run_bepinex.sh` и `.doorstop_version`. Сохранения и сама игра не затрагиваются. Не забудьте очистить Steam launch options.

---

## English summary

- Ratopia has a native macOS build. This mod is portable C#; the only Windows-specific code (Win32 debug console and `GetAsyncKeyState`) is now skipped on macOS.
- Install **BepInEx 5.4.23.6 macOS universal** (not 5.4.23.2, which is Intel-only) next to `Ratopia.app`.
- Run `macos/install-macos.sh` for an automatic install, then set the Steam launch option:
  `"/path/to/Ratopia/run_bepinex.sh" %command%`.
- Hotkeys: **Fn+F9** or **Ctrl/Cmd+Shift+M**; the on-screen banner is clickable.
- Allow **Local Network** access on first launch so LAN discovery and UDP `7777` work.
- Build with `macos/build-macos.sh` (requires .NET SDK 6+; BepInEx must be installed first).
