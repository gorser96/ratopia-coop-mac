# 👑 Ratopia Co-op Mod — Ратопия Кооп (Мультиплеер на 2 игроков)

[![Target Game](https://img.shields.io/badge/Game-Ratopia-orange.svg)](https://store.steampowered.com/app/2244130/Ratopia/)
[![Engine](https://img.shields.io/badge/Unity-2021.3.21f1-blue.svg)](https://unity.com/)
[![Mod Framework](https://img.shields.io/badge/BepInEx-5.4.x-yellow.svg)](https://github.com/BepInEx/BepInEx)
[![Patching](https://img.shields.io/badge/HarmonyX-2.10-red.svg)](https://github.com/BepInEx/HarmonyX)
[![Networking](https://img.shields.io/badge/Transport-LiteNetLib_2.1.4-brightgreen.svg)](https://github.com/RevenantX/LiteNetLib)
[![License](https://img.shields.io/badge/License-MIT-lightgrey.svg)](LICENSE)

**Ратопия Кооп (Ratopia Co-op Mod)** — кооперативный мультиплеерный мод на **2 игроков** для градостроительной стратегии на выживание **Ратопия (Ratopia)** от Cassel Games.

Мод позволяет играть в **Ратопию по сети (вдвоём)** в реальном времени — по локальной сети (LAN), через **Radmin VPN / Hamachi / ZeroTier / Tailscale** или по прямому IP (UDP порт `7777`): с двумя независимыми Королевами, синхронизацией колонии, жителей, стройки, раскопок, предметов, хранилищ, животных, экономики и дерева исследований. Поддерживаются **Windows и macOS** (включая Apple Silicon), хост и клиент могут быть на разных ОС.

🌐 **Страница проекта и быстрая загрузка:** https://kortonit-coop-dev.github.io/ratopia-coop/

---

## 🔧 Особенности данного форка

### 🍎 macOS Build Support
Добавлена полная поддержка сборки мода под **macOS** (Intel и Apple Silicon):
- Скрипт `macos/install-macos.sh` — автоматическая установка BepInEx 5.4.23.6 universal рядом с `Ratopia.app`
- Скрипт `macos/build-macos.sh` — сборка обоих плагинов (`RatopiaUnitBrain` + `RatopiaCoop`) прямо в `BepInEx/plugins`
- Настроен `Directory.Build.props` для автоматического определения путей к managed-сборкам игры как на Windows, так и на macOS
- Кроссплатформенные плагины: `Plugins-Only` zip работает одинаково на обеих ОС

### 🎮 Исправление управления геймпадом
Исправлена проблема **двойного срабатывания** при выборе клетки правым стиком геймпада:
- **Симптом:** при нажатии вверх рамка выделения прыгала через клетку (например, 3-я строка → 1-я вместо 2-й)
- **Причина:** в `QueenPatches.cs` (постфикс `T_Queen.Update`) дублировался вызов `CenterUpdate` для `UpDir2`/`BottomDir2`/`LeftDir2`/`RightDir2`, хотя ванильная игра уже обрабатывает эти нажатия в `T_Queen.Update` ровно один раз
- **Решение:** убран лишний блок обработки в моде; теперь выбор клетки работает идентично ванили для клавиатуры и геймпада

---

## 🌟 Основные возможности

- **Две независимые Королевы:**
  - Хост управляет Королевой 1 (ID `777`), клиент управляет Королевой 2 (ID `778`).
  - У каждого игрока собственный интерфейс, прокачка навыков, инвентарь, оружие, боёвка и анимации Spine 2D.
  - Реализована механика возрождения: если один из игроков пал, второй может подойти и поднять союзника.
- **Модульная архитектура с библиотекой `RatopiaUnitBrain`:**
  - Полное отключение локального просчёта ИИ у клиента (`RemotePuppet` режим). Вся симуляция мира выполняется на хосте, устраняя десинхронизацию.
  - Плавная покадровая интерполяция (60–144 FPS) без рывков и телепортаций: клиент ведёт марионеток по точкам маршрута хоста с предсказанием скорости.
  - Синхронизация жителей, стражей, боевых дронов, роботов-помощников, врагов и диких животных.
- **Синхронизация мира, предметов и строительства:**
  - Раскопки и добыча ресурсов в реальном времени.
  - Синхронизация рамок выделения игрока (`MiningBox`: копка, сбор, снос).
  - Совместная разметка чертежей зданий, перенос ресурсов в чертежи и завершение строительства.
  - Синхронизация предметов на полу и в хранилищах (подбор, выброс, забор и складывание ресурсов).
- **Экономика, исследования, время и чат:**
  - Синхронизация казны, костяных медалей, очков исследований и уровня процветания.
  - Разблокировка технологий в древе исследований, игровое время и пауза синхронизируются с хостом.
- **Сетевой стек и удобное лобби:**
  - Высокопроизводительный UDP-транспорт на базе **LiteNetLib** (порт `7777`).
  - Автоматический поиск хоста в локальной сети (LAN Broadcast Discovery).
  - Внутриигровое меню (клавиша **F9**), чат (клавиша **Enter**), плашка статуса подключения.
  - Передача живого сейва хоста клиенту при подключении (стриминг архива чанками по 16 КБ с мгновенной распаковкой и бесшовным входом).

---

## 🏗 Архитектура проекта

Проект разделён на два взаимосвязанных решения:

```
ratopia-coop/
├── unitbrain/                # Библиотека прямого управления ИИ (RatopiaUnitBrain.dll)
│   ├── Data/                 # Сетевые ID юнитов, снимки состояний, дескрипторы задач
│   ├── Registry/             # Реестр O(1) всех GameUnit и AnimalBody в мире
│   ├── Sensor/               # Сенсоры хоста (перехват маршрутов A*, задач, урона, рюкзака)
│   └── Puppeteer/            # Движок марионеток клиента (подавление локального ИИ, сглаживание)
│
└── coop/                     # Основной мод кооператива (RatopiaCoop.dll)
    ├── Network/              # LiteNetLib менеджер, сокеты, бинарные пакеты (PacketType)
    ├── Sync/                 # Подсистемы синхронизации (Королевы, Мир, Жители, Предметы, Сейвы, Экономика, Чат)
    ├── Patches/              # Harmony-патчи (T_Queen, TileMgr, MiningBox, Research, Steam)
    └── UI/                   # Внутриигровой IMGUI-интерфейс (F9 лобби, чат, баннер)
```

---

## 🎮 Управление в кооперативе

| Клавиша | Действие |
|---|---|
| **F9** | Открыть / закрыть меню мультиплеера (хост, подключение, поиск LAN) |
| **Fn+F9** или **Ctrl/Cmd+Shift+M** | То же самое на macOS (там F-клавиши по умолчанию заняты системой) |
| **Enter** | Открыть чат / отправить сообщение (блокирует ввод игры во время набора) |
| **E / Взаимодействие** | Возродить павшего напарника при приближении |

---

## 📥 Установка и запуск (как играть в Ратопию по сети)

### Варианты архивов в [Releases](https://github.com/kortonit-coop-dev/ratopia-coop/releases)
1. **`RatopiaCoop-Installer-v1.1.2.exe`** — **автоматический установщик для Windows** (сам находит папку `Ratopia/` и распаковывает полную сборку).
2. **`RatopiaCoop-Full-BepInEx-v1.1.2.zip`** — **полная готовая сборка с BepInEx 5.4.23.2 (x64)** для чистой игры (распаковать в корень папки `Ratopia/`).
3. **`RatopiaCoop-Plugins-Only-v1.1.2.zip`** — **только оба плагина** (`RatopiaUnitBrain` + `RatopiaCoop` + `LiteNetLib`), если BepInEx 5.4.x уже установлен. Плагины одинаковы для Windows и macOS.
4. **`RatopiaUnitBrain-Only-v1.1.2.zip`** — **только `RatopiaUnitBrain`** (standalone API/зависимость для разработчиков).

### Windows
1. Скачайте подходящий архив со страницы [Releases](https://github.com/kortonit-coop-dev/ratopia-coop/releases/latest) (новичкам подойдёт **Full-BepInEx**).
2. Распакуйте архив в корневую папку игры `Ratopia/` (где находится `Ratopia.exe`):
   ```
   Ratopia/
   ├── winhttp.dll
   ├── doorstop_config.ini
   └── BepInEx/
       └── plugins/
           ├── RatopiaUnitBrain/
           │   └── RatopiaUnitBrain.dll
           └── RatopiaCoop/
               ├── RatopiaCoop.dll
               └── LiteNetLib.dll
   ```
3. Запустите игру (должна быть установлена **Ratopia** для ПК и **BepInEx 5.4.23.2 x64**). В игре по нажатию **F9** откроется меню мультиплеера.
4. **Хост:** Создайте или загрузите мир → нажмите **F9** → **«Start Server (Host)»**.
5. **Клиент:** В главном меню нажмите **F9** → найдите сервер через **«Find LAN Servers»** или введите IP хоста (например, из Radmin VPN / Hamachi) и нажмите **«Connect»**. Мир автоматически загрузится с хоста!

### macOS (Intel и Apple Silicon)
1. Установите **нативную macOS-версию Ratopia** из Steam.
2. Установите **BepInEx 5.4.23.6 macOS universal** рядом с `Ratopia.app` (версия 5.4.23.2 — только Intel, для Apple Silicon нужна 5.4.23.6+). Проще всего автоустановщиком из репозитория:
   ```bash
   chmod +x macos/install-macos.sh
   ./macos/install-macos.sh
   ```
   Скрипт сам найдёт игру, скачает BepInEx, установит плагины и настроит `run_bepinex.sh`.
   Если нужна именно сборка этого форка (с исправлением геймпада), сначала выполните `./macos/build-macos.sh` — установщик предпочтёт локальную сборку скачанному архиву.
3. В **Steam → Ratopia → Свойства → Параметры запуска** укажите:
   ```text
   "/Users/ВАШ_ПОЛЬЗОВАТЕЛЬ/Library/Application Support/Steam/steamapps/common/Ratopia/run_bepinex.sh" %command%
   ```
   Путь обязательно в кавычках.
4. При первом запуске разрешите **Local Network** (System Settings → Privacy & Security → Local Network → Ratopia) и входящие соединения — это нужно для LAN-поиска и UDP-порта `7777`.
5. Горячие клавиши: **Fn+F9** или **Ctrl/Cmd+Shift+M**; плашка `[RATOPIA CO-OP]` сверху также кликабельна.
6. Хост и клиент подключаются так же, как в Windows.

Подробная macOS-инструкция (ручная установка, сборка, Gatekeeper/Rosetta, диагностика): [`macos/README.md`](macos/README.md).

---

## 🛠 Сборка из исходного кода

Для компиляции требуется [.NET SDK 6.0+](https://dotnet.microsoft.com/download):

```powershell
# 1. Клонировать репозиторий
git clone https://github.com/kortonit-coop-dev/ratopia-coop.git
cd ratopia-coop

# 2. Собрать библиотеку UnitBrain
dotnet build unitbrain/RatopiaUnitBrain.csproj

# 3. Собрать мод RatopiaCoop
dotnet build coop/RatopiaCoop.csproj
```

*Зависимости игры автоматически подтягиваются из локальной папки `../Ratopia/Ratopia_Data/Managed/` (Windows) или `Ratopia.app/Contents/Resources/Data/Managed/` (macOS).*

На macOS сначала установите BepInEx (он нужен для компиляции), затем соберите плагины прямо в папку игры:

```bash
./macos/install-macos.sh          # ставит BepInEx 5.4.23.6 universal
./macos/build-macos.sh            # сборка плагинов в BepInEx/plugins

# либо вручную:
export RATOPIA_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Ratopia"
dotnet build unitbrain/RatopiaUnitBrain.csproj -c Release
dotnet build coop/RatopiaCoop.csproj -c Release
```

---

## 🌍 English Overview (Ratopia Multiplayer / LAN Co-op Mod)

**Ratopia Co-op Mod** adds real-time **2-player co-op multiplayer** to **Ratopia** over LAN or VPN tools (Radmin VPN, Hamachi, Tailscale) using UDP port `7777` via **LiteNetLib** and **BepInEx 5**. Works on **Windows and macOS** (Intel + Apple Silicon), and Windows/macOS players can play together.

- **Two Independent Queens:** Host (`777`) & Client (`778`) with separate inventories, combat, Spine animations, and ally revive.
- **Host-Authoritative Simulation (`RatopiaUnitBrain`):** Citizens, guards, drones, enemies, and wildlife run AI on the host and interpolate smoothly on the client (`RemotePuppet` mode).
- **Shared Colony:** Synchronized tile mining, `MiningBox` selection orders, blueprints, buildings, ground items, storages, treasury, tech research tree, game clock/pause, live save transfer, and in-game chat (`F9` lobby, `Enter` chat).
- **Download (Windows):** Grab `RatopiaCoop-Full-BepInEx-v1.1.2.zip` (clean game install) or `RatopiaCoop-Plugins-Only-v1.1.2.zip` (existing BepInEx 5.4.x) from [Releases](https://github.com/kortonit-coop-dev/ratopia-coop/releases/latest) and extract into your `Ratopia/` folder.
- **Download (macOS):** Install **BepInEx 5.4.23.6 macOS universal** next to `Ratopia.app`, then run `macos/install-macos.sh` (or copy the plugins-only files manually). Set the Steam launch option to `"/path/to/Ratopia/run_bepinex.sh" %command%`. Hotkeys: **Fn+F9** or **Ctrl/Cmd+Shift+M**. See [`macos/README.md`](macos/README.md).

---

## 📄 Лицензия
Проект распространяется под лицензией MIT. Подробнее см. в файле [LICENSE](LICENSE).  
*Ratopia является собственностью Cassel Games. Мод и релизные сборки не содержат оригинальных бинарных файлов или ассетов игры.*
