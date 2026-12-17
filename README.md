# Local Together (MultiplayerLocalHost)

**Русский** | [English](#english)

**Local Together** — мод для Beat Saber 1.40.8 (PC), который позволяет играть с друзьями через **Radmin VPN**. Публичные серверы BeatTogether и внешний сервер матчмейкинга не используются: игровые лобби создаются локально на компьютерах игроков, а сетевое взаимодействие осуществляется через Radmin VPN. Любой игрок нажимает ванильную кнопку Create Server и становится хостом; остальные подключаются по коду комнаты или через Quick Play, а недостающие кастомные песни передаются напрямую между игроками.

Это не дополнение к BeatTogether: мод BeatTogether не обязателен (но если он установлен — совместимость поддерживается).

**О проекте:** Мод создавался для себя и друзей (vibe-coded / hobby project), потому что в РФ обычный BeatTogether без VPN не запускается, а при игре через VPN мы устали ловить постоянные рассинхроны и обрывы при скачивании кастомных песен с серверов (из-за чего часть треков просто не получалось сыграть). Выкладываю «как есть» — пользуйтесь, если сталкиваетесь с тем же. Поддержка ограничена, но пулл-реквесты и баг-репорты с логами приветствуются.

---

## Скачать

### Актуальный релиз: v3.6.7 — Beat Saber 1.40.8 (PC) — 39,0 МБ

**[Скачать LocalTogether_v3.6.7.zip](https://github.com/Slowpoke12121/Local-Together/releases/download/v3.6.7/LocalTogether_v3.6.7.zip)**

Установка: распаковать архив в **корень игры** — в архиве уже есть папка `Plugins` с файлами мода (подробнее — в разделе «Установка»).

[Все релизы и история изменений](https://github.com/Slowpoke12121/Local-Together/releases)

**Важно:** папка **build** в исходниках репозитория (с архивом server.zip) — это внутренний компонент мода для сборки, а **не** установочный архив. Для игры скачивайте только релизный zip.

---

## Возможности

- **Свой хост у любого игрока** — нажатие Create Server на сервере Local Together поднимает встроенный сервер; при выходе из лобби он останавливается.
- **Подключение как в обычном мультиплеере** — вход по коду комнаты или Quick Play (кнопка Quick Play сама находит лобби хоста в Radmin-сети).
- **Список серверов «Play on»** — Local Together, Official Servers и BeatTogether (если мод BeatTogether установлен).
- **Хосты по никам** — каждый хост показывается в списке как Local Together (ваш ник Steam/игры), а не как набор цифр IP.
- **Прямая передача пользовательских песен (P2P)** — если песни нет, её отдаёт любой участник лобби, у которого она есть; BeatSaver используется только как крайний резерв.
- **Сеть только Radmin VPN** — обнаружение хостов, соединение и песни идут через Radmin-интерфейс; при его отсутствии мод сообщает об ошибке и не ищет обходных путей.
- **Windows — основная платформа. Linux/Wine/Proton — экспериментальная поддержка при наличии доступного Radmin VPN-интерфейса** (подробнее — в разделе «Требования»).

---

## Требования

**Игра и мод**
- Beat Saber **1.40.8** (PC, Steam/ПК-версия).
- **Мод нужен каждому участнику** — и хосту, и всем гостям.
- Зависимости (обычно уже установлены, если вы пользуетесь мод-менеджером вроде BSManager или Mod Assistant): BSIPA, SiraUtil, BSML (BeatSaberMarkupLanguage), MultiplayerCore, SongCore, BeatSaverSharp.
- **BeatTogether не требуется.** Если он установлен, Local Together добавляет свою запись в его список серверов и не конфликтует с ним.
- Для передачи песни через P2P не требуется скачивание с BeatSaver, если карта имеется у другого участника. При этом для работы Radmin VPN требуется подключение к Интернету. Интернет также используется для резервной загрузки с BeatSaver.

**Сеть**
- **Radmin VPN** у всех участников (официально — Windows 7 и новее).
- Все игроки — в **одной сети Radmin**.
- Одинаковая версия игры (1.40.8) у всех.

**Linux и Wine/Proton**
Windows — основная платформа. Официально Radmin VPN выпускается только для Windows, поэтому обычная установка Radmin VPN по стандартной инструкции на Linux невозможна. Для Linux/Wine/Proton поддерживается только экспериментальный сценарий: в системе (под Wine/Proton) должен быть доступен Radmin VPN-интерфейс с Radmin IP (в наших тестах — интерфейс radminvpn0). Если такого интерфейса нет, мод напишет в лог «Radmin VPN interface not found» и не сможет найти хоста. Настройка Radmin-сети на Linux остаётся на ответственности пользователя и не гарантируется.

---

## Установка

Способ один — через релизный zip (собирать мод не нужно):

1. Скачайте **LocalTogether_v3.6.7.zip** по ссылке в разделе «Скачать».
2. Распакуйте архив в **корень игры** (обычно `Steam\steamapps\common\Beat Saber`): внутри архива уже есть папка `Plugins` с файлами мода. При использовании **BSManager** распаковывайте в корень именно той версии игры, которую вы запускаете (например, инстанс 1.40.8).
3. Проверьте структуру: в `Plugins` должен появиться файл **MultiplayerLocalHost.dll** и папка **MultiplayerLocalHost** с файлом **manifest.json** внутри.
4. Запустите игру. Если в списке серверов появился пункт **Local Together** — установка прошла успешно.

Никакие отдельные DLL из папок bin/obj репозитория копировать не нужно; релизный zip уже содержит готовые файлы. Для обновления просто повторите установку новой версии вручную. Автообновление было удалено из соображений безопасности пользователей.

---

## Настройка Radmin VPN

1. Установите Radmin VPN у всех игроков и запустите его.
2. Один игрок создаёт сеть (Create network), задаёт название и пароль.
3. Остальные подключаются к этой сети (Join network) по названию и паролю.
4. Убедитесь, что в Radmin все видят друг друга и находятся в статусе подключённых; у каждого есть свой Radmin IP (обычно вида 26.x.x.x).
5. Брандмауэр Windows: правила нужны **каждому участнику**. При запуске мод автоматически добавляет общие правила, ограниченные Radmin-интерфейсом (localip — ваш Radmin IP, remoteip — подсеть Radmin): UDP 8990 (обнаружение игроков) и TCP 8991 (передача песен). Хост при Create Server дополнительно добавляет TCP 8989 (сервер) и UDP 30000–30500 (игровой трафик). Если Windows не даёт права, мод пишет предупреждение — тогда разрешите игре доступ в брандмауэре для сети/интерфейса Radmin (или один раз запустите игру от администратора). Не открывайте игре входящие подключения для общедоступных сетей без необходимости. На Linux автоматическое добавление правил не выполняется: откройте порты для Radmin-интерфейса вручную — UDP 8990 и TCP 8991 всем, хосту дополнительно TCP 8989 и UDP 30000–30500.
6. Все игроки должны использовать одну версию Beat Saber (1.40.8) и один и тот же мод.

---

## Как играть

**Хост**
1. Запустите Radmin VPN и войдите в сеть с друзьями.
2. Запустите Beat Saber, откройте раздел Онлайн.
3. В списке серверов выберите **Local Together** и нажмите **Create Server**.
4. Мод поднимет встроенный сервер и создаст лобби; в лобби будет виден код комнаты.
5. Передайте код друзьям (или они нажмут Quick Play).

**Друг (гость)**
1. Убедитесь, что вы в той же сети Radmin и с тем же модом.
2. Запустите игру, откройте Онлайн, введите код комнаты в Join by Code — или нажмите Quick Play, если лобби в сети одно.
3. Если в Radmin-сети несколько хостов, выберите нужный сервер в списке «Play on» или входите по коду конкретного хоста.

Выход хоста из лобби закрывает сервер и лобби; смены хоста внутри лобби нет (новый хост создаёт своё лобби).

---

## Передача пользовательских песен

- Песня определяется по хэшу карты; у всех участников используется одна и та же версия.
- Когда игрок выбирает песню, которой у него нет, мод сначала ищет её у участников лобби: у кого она есть — тот и отдаёт файлы (хост не обязателен как источник).
- Для каждого источника предусмотрено до двух попыток при временных сетевых ошибках. Если источник недоступен или не может предоставить карту, мод переходит к следующему участнику.
- Если песню не удалось получить ни у кого из лобби, мод пробует загрузить её с BeatSaver (резерв).
- Если не вышло и это — показывается ванильное окно ошибки (красный круг) всем в лобби.
- Название и обложка песни в шапке лобби появляются сразу при выборе, ещё до окончания скачивания.
- Скачивание не блокирует игру; при медленной сети игра ждёт окончания загрузки (таймаут увеличен до 30 минут).

---

## Решение проблем

- **Хост не виден, Quick Play создаёт пустое лобби** — проверьте, что Radmin запущен, все в одной сети и видят друг друга; совпадают версии игры и мода; брандмауэр не блокирует игру (см. шаг про права администратора).
- **В логе «Radmin VPN interface not found»** — Radmin не запущен или его сетевой интерфейс не поднят.
- **Предупреждение про firewall «may need admin rights»** — запустите игру от администратора один раз или разрешите игру в брандмауэре вручную; без этого другие могут не подключиться.
- **Список серверов пуст или нет пункта Local Together** — проверьте установку: должны быть файл MultiplayerLocalHost.dll и папка MultiplayerLocalHost с manifest.json в Plugins; посмотрите лог игры.
- **Песня не скачалась (красное окно ошибки)** — у участников лобби нет этой карты или не совпадает её хэш, либо не удалось скачать и с BeatSaver. Попробуйте другую карту или убедитесь, что у кого-то из лобби она есть.
- **Подключение по коду не работает** — код должен быть от текущего лобби (после пересоздания лобби код меняется).
- **Долго скачивается песня** — подождите: лимит увеличен, игра дождётся конца загрузки; скорость зависит от Radmin-сети и компьютера владельца песни.
- **Linux** — убедитесь, что в системе (под Wine/Proton) есть Radmin-интерфейс с Radmin IP; без него мод не сможет найти хоста.

Вопросы и сообщения об ошибках — в разделе Issues этого репозитория.

---

## Известные ограничения

- Поддерживается Beat Saber 1.40.8; другие версии не проверялись.
- Хост вышел из лобби — лобби закрывается; передачи роли хоста нет.
- Linux/Wine/Proton — экспериментальная поддержка (нужен Radmin-интерфейс в системе).
- BeatTogether не обязателен; при его наличии список серверов BeatTogether дополняется записью Local Together.

---


## Благодарности и сторонние компоненты

**BeatTogether** — проект, на основе серверной реализации которого работает Local Together. В состав мода входит локальный серверный компонент BeatTogether UnifiedServer, который используется для создания игровых лобби.

Благодаря этой серверной реализации Local Together использует существующую мультиплеерную основу, дополняя её собственной системой хостинга, обнаружения игроков через Radmin VPN, подключения по коду и прямой P2P-передачи пользовательских песен.

Local Together — самостоятельная разработка, а не официальный мод BeatTogether. Проект не использует публичные серверы BeatTogether для создания и проведения игровых сессий.

Исходный проект: https://github.com/BeatTogether/BeatTogether
Серверная реализация: https://github.com/BeatTogether/BeatTogether.DedicatedServer

Серверный компонент распространяется по лицензии MIT. Оригинальное уведомление об авторских правах и текст лицензии сохранены в THIRD-PARTY-LICENSES/BeatTogether-MIT.txt (в репозитории и в релизном архиве).

---

## Техническая информация

- Встроенный сервер: BeatTogether UnifiedServer (архив server.zip внутри DLL, распаковывается один раз при первом Create Server в Plugins/MultiplayerLocalHost/server).
- Порты: TCP 8989 (API сервера), UDP 30000–30500 (ENet), UDP 8990 (обнаружение и присутствие в Radmin), TCP 8991 (передача песен).
- Обнаружение — только по Radmin-интерфейсу; при отсутствии Radmin сеть не поднимается. HTTP API встроенного сервера привязывается к Radmin IP (не 0.0.0.0); правила брандмауэра ограничены localip = Radmin IP и remoteip = подсеть Radmin.
- Зависимости: BSIPA, SiraUtil, BSML, Harmony, MultiplayerCore, SongCore, BeatSaverSharp. BeatTogether — опционально.
- API для интеграций/автоматизации не предусмотрен; мод работает через ванильный мультиплеер Beat Saber.
- Автор: **Swompy** (GitHub: Slowpoke12121).
- Лицензия: MIT (файл LICENSE). Сторонние компоненты: THIRD-PARTY-LICENSES/BeatTogether-MIT.txt.

---

<a id="english"></a>
# English

[Русский](#local-together-multiplayerlocalhost) | **English**

**Local Together** is a multiplayer mod for Beat Saber 1.40.8 (PC) that lets friends play together over **Radmin VPN**. It does not use public BeatTogether servers or an external matchmaking server: game lobbies are hosted locally on the players' PCs, and networking runs over Radmin VPN. Any player presses the vanilla Create Server button to become the host; others join by lobby code or Quick Play, and missing custom songs are transferred directly between players.

BeatTogether is optional: this mod does not require it, but stays compatible if it is installed.

**About the project:** This mod was made for personal use with friends (vibe-coded / hobby project) because standard BeatTogether doesn't connect without a VPN in Russia, and playing over regular VPNs caused constant desyncs and failed custom song downloads. If standard BeatTogether works fine for you without VPN issues, you probably don't need this mod and can just play there as usual. Shared "as is" — feel free to use it if you run into the same problems. Support is limited, though PRs and bug reports with logs are welcome.

## Download

### Latest release: v3.6.7 — Beat Saber 1.40.8 (PC) — 39.0 MB

**[Download LocalTogether_v3.6.7.zip](https://github.com/Slowpoke12121/Local-Together/releases/download/v3.6.7/LocalTogether_v3.6.7.zip)**

Installation: extract the archive into the **game root folder** — it already contains a `Plugins` folder with the mod files (see Installation below).

[All releases and changelog](https://github.com/Slowpoke12121/Local-Together/releases)

**Note:** the **build** folder in the repository (server.zip) is an internal build component, **not** the mod installer. For playing, download the release zip only.

## Features

- **Anyone can host** — pressing Create Server on the Local Together entry starts the embedded server; leaving the lobby stops it.
- **Joining as in vanilla multiplayer** — enter the lobby code or press Quick Play (it finds the host lobby in the Radmin network).
- **"Play on" server list** — Local Together, Official Servers and BeatTogether (if the BeatTogether mod is installed).
- **Hosts by nickname** — each host appears as Local Together (your Steam/in-game nick), not as a numeric IP.
- **Direct P2P custom song transfer** — any lobby member who has the map serves it; BeatSaver is used only as a last-resort fallback.
- **Radmin VPN only** — discovery, connection and song transfer go through the Radmin interface; if it is missing the mod reports an error and does not look for workarounds.
- **Windows is the primary platform. Linux/Wine/Proton is experimental support and requires an available Radmin VPN interface** (see Requirements).

## Requirements

- Beat Saber **1.40.8** (PC).
- **The mod is needed on every player's PC** (host and all guests).
- Dependencies (usually already present if you use a mod manager such as BSManager or Mod Assistant): BSIPA, SiraUtil, BSML, MultiplayerCore, SongCore, BeatSaverSharp.
- **BeatTogether is not required.** If installed, Local Together adds its entry to BeatTogether's server list and stays compatible.
- No BeatSaver download is required for P2P song transfer if another lobby member already has the map. However, Radmin VPN requires an Internet connection to work. The Internet is also used for the BeatSaver fallback download.
- **Radmin VPN** on every participant (officially Windows 7+), all in the **same Radmin network**, same game version (1.40.8).
- **Linux/Wine/Proton:** Windows is the primary platform. Radmin VPN is officially Windows-only, so a regular Radmin VPN installation following its standard instructions is not possible on Linux. Only an experimental scenario is supported on Linux/Wine/Proton: a Radmin VPN interface with a Radmin IP must be available in the system (under Wine/Proton; radminvpn0 in our tests). If there is no such interface, the mod logs "Radmin VPN interface not found" and cannot discover hosts. Setting up the Radmin network on Linux is up to the user and is not guaranteed.

## Installation

1. Download **LocalTogether_v3.6.7.zip** from the Download section.
2. Extract the archive into the **game root folder** (usually `Steam\steamapps\common\Beat Saber`): it already contains a `Plugins` folder with the mod files. If you use **BSManager**, extract into the root of the exact game version you launch (for example, the 1.40.8 instance).
3. Check the structure: `Plugins` must contain **MultiplayerLocalHost.dll** and a **MultiplayerLocalHost** folder with **manifest.json** inside.
4. Start the game; if **Local Together** appears in the server list, installation succeeded.

Do not copy DLLs from the repository's bin/obj folders — the release zip already contains ready files. To update, install the new release manually the same way. Auto-update was removed due to user security concerns.

## Radmin VPN setup

1. Install and start Radmin VPN on every player's PC.
2. One player creates a network (Create network) with a name and password.
3. Others join that network (Join network) using the same name and password.
4. Make sure everyone sees each other as connected and has a Radmin IP (usually 26.x.x.x).
5. Windows Firewall: rules are required on **every participant's PC**. At startup the mod automatically adds common rules restricted to the Radmin interface (localip is your Radmin IP, remoteip is the Radmin subnet): UDP 8990 (player discovery) and TCP 8991 (song transfer). On Create Server the host additionally adds TCP 8989 (server) and UDP 30000–30500 (gameplay traffic). If Windows refuses, the mod logs a warning — allow the game in Windows Firewall for the Radmin network/interface (or run the game as administrator once). Do not open inbound connections for public networks without a good reason. On Linux the automatic rules are skipped: open the ports for the Radmin interface manually — UDP 8990 and TCP 8991 for everyone, plus TCP 8989 and UDP 30000–30500 on the host.
6. Everyone must use the same Beat Saber version (1.40.8) and the same mod version.

## How to play

**Host:** start Radmin VPN and join the network; start Beat Saber, open Online; select **Local Together** in the server list and press **Create Server**; the mod starts the embedded server and creates a lobby with a room code; share that code with friends.

**Guest:** make sure you are in the same Radmin network and have the same mod; open Online and enter the room code in Join by Code — or press Quick Play if there is a single lobby. If several hosts exist in the Radmin network, pick the desired server in the "Play on" list or join by that host's code.

When the host leaves the lobby, the server and lobby close; host migration is not supported.

## Custom song transfer

- A map is identified by its hash; everyone uses the same version.
- When a player picks a map they do not have, the mod first asks lobby members: anyone who has it can serve it (the host is not required to be the source).
- Up to two attempts are made per source on transient network errors. If the source is unavailable or cannot provide the map, the mod moves on to the next member.
- If nobody in the lobby can provide the map, BeatSaver is used as a fallback.
- If that fails too, the vanilla error dialog (red circle) is shown to the lobby.
- The lobby banner shows the map name and cover immediately, before the download finishes.
- Downloading does not block the game; on a slow network the game waits for completion (timeout extended to 30 minutes).

## Troubleshooting

- **Host is not visible, Quick Play creates an empty lobby** — check that Radmin is running, everyone is in the same network and sees each other, versions match, and the firewall does not block the game.
- **Log says "Radmin VPN interface not found"** — Radmin is not running or its network interface is down.
- **Firewall warning "may need admin rights"** — run the game as administrator once or allow the game in Windows Firewall manually; otherwise others may not connect.
- **No Local Together entry** — verify installation (MultiplayerLocalHost.dll and MultiplayerLocalHost/manifest.json in Plugins) and check the game log.
- **Song failed to download (red error dialog)** — nobody in the lobby has the map / hash differs, and BeatSaver download failed too. Try another map or make sure someone has it.
- **Code join does not work** — the code must belong to the current lobby (the code changes when the lobby is recreated).
- **Song download is slow** — wait: the timeout is extended, the game will wait for completion; speed depends on the Radmin network and the owner's PC.
- **Linux** — make sure a Radmin interface with a Radmin IP is present in the system (under Wine/Proton); otherwise the mod cannot discover hosts.

Questions and bug reports: please use the Issues section of this repository.

## Known limitations

- Supports Beat Saber 1.40.8; other versions are untested.
- Host leaving closes the lobby; no host migration.
- Linux/Wine/Proton is experimental (requires a Radmin interface in the system).
- BeatTogether is optional; if present, its server list is extended with a Local Together entry.


## Acknowledgements and third-party components

**BeatTogether** is the project whose server implementation powers Local Together. The mod bundles the local server component BeatTogether UnifiedServer, which is used to create game lobbies.

Thanks to this server implementation, Local Together builds on an existing multiplayer foundation and adds its own hosting system, Radmin VPN player discovery, code-based joining and direct P2P custom song transfer.

Local Together is an independent project, not an official BeatTogether mod. It does not use BeatTogether public servers to create or run game sessions.

Original project: https://github.com/BeatTogether/BeatTogether
Server implementation: https://github.com/BeatTogether/BeatTogether.DedicatedServer

The server component is distributed under the MIT License. The original copyright notice and license text are preserved in THIRD-PARTY-LICENSES/BeatTogether-MIT.txt (in the repository and in the release archive).

## Technical information

- Embedded server: BeatTogether UnifiedServer (server.zip inside the DLL, unpacked once on the first Create Server into Plugins/MultiplayerLocalHost/server).
- Ports: TCP 8989 (server API), UDP 30000–30500 (ENet), UDP 8990 (Radmin discovery/presence), TCP 8991 (song transfer).
- Discovery uses the Radmin interface only; without Radmin the network is not started. The embedded server HTTP API binds to the Radmin IP (not 0.0.0.0); firewall rules are restricted with localip = Radmin IP and remoteip = Radmin subnet.
- Dependencies: BSIPA, SiraUtil, BSML, Harmony, MultiplayerCore, SongCore, BeatSaverSharp. BeatTogether is optional.
- Author: **Swompy** (GitHub: Slowpoke12121).
- License: MIT (see LICENSE). Third-party components: THIRD-PARTY-LICENSES/BeatTogether-MIT.txt.


## License

MIT (see LICENSE).




