# SoundCloud Example — станция-аддон для BetterRadio

[English](README.md) | **Русский**

Пример полноценного стороннего мода для MSCLoader, добавляющего станцию **SoundCloud** в автомобильное радио (90–92 МГц), домашнюю стереосистему и портативное радио через публичный API `BetterRadio.dll`.

Возможности:
- **OAuth 2.1 Authorization Code + PKCE** вход в SoundCloud, автоматическое обновление single-use refresh-токенов, хранение токенов на диске.
- **На базе `TrackListStation`**: станция только возвращает батчи до 5 треков; BetterRadio сам занимается URL-очередью, прогревом, пропуском, дозапросом треков, случайным включением/продолжением и единым списком очереди/истории в окне F8.
  - Если задан `PlaylistUrl` — весь плейлист/трек возвращается как ограниченный плейлист (`IsPlaylist` / `PlaylistComplete`): BetterRadio кэширует в ОЗУ до 64 треков (до 16 МиБ на трек), перемешивает и зацикливает их без повторной загрузки.
  - Если `PlaylistUrl` пуст — берётся персональная лента `/stream` авторизованного аккаунта (fallback — публичные чарты SoundCloud), а при запросе ядра добавляются похожие треки через `/tracks/{id}/related` (BFS, перемешивание, `HashSet` против дублей).
- **Весь HTTP — через `BetterRadio.Api.Http`**:
  - запросы, OAuth-обмен, refresh, SoundCloud API v2 и локальный OAuth callback-listener (`Http.WaitCallback`) идут через BetterRadio;
  - поддержка TLS зависит от ОС (до TLS 1.3).
- **JSON** — из `BetterRadio.Api.Json`, свой парсер не нужен.
- **Без .ini-файла**: `client_id`, `client_secret`, `redirect_uri`, лимиты и опциональный `PlaylistUrl` — константы в `SoundCloudAuth.cs` (класс `SoundCloudConfig`).

## Требования

- Установленный **BetterRadio** 2.1.0+ (`BetterRadio.dll` в папке `Mods`) с `TrackListStation`, `BetterRadio.Api.Json`, `BetterRadio.Api.Http` и тиком всех зарегистрированных станций.
- MSCLoader 1.4.2, My Summer Car / My Winter Car.
- Для сборки: Visual Studio / MSBuild и .NET Framework 3.5; пути к игре задаются в `Directory.Build.props` (скопируй `Directory.Build.props.example`).

## Настройка OAuth

1. Создай/выбери приложение SoundCloud и возьми `client_id` и `client_secret`; зарегистрируй Redirect URI `http://127.0.0.1:8765/callback`.
2. В `SoundCloudAuth.cs` замени пустышки в `SoundCloudConfig`:
   ```csharp
   public const string DefaultClientId = "YOUR_SOUNDCLOUD_CLIENT_ID";
   public const string DefaultClientSecret = "YOUR_SOUNDCLOUD_CLIENT_SECRET";
   public const string DefaultRedirectUri = "http://127.0.0.1:8765/callback";
   public const string DefaultPlaylistUrl = ""; // пусто = личная лента + похожие
   ```
   `redirect_uri` должен точно совпадать с Redirect URI в настройках приложения SoundCloud.
3. Запусти игру и открой настройки BetterRadio → раздел **SoundCloud**:
   - **Sign in to SoundCloud** / **Войти в SoundCloud** — откроется браузер SoundCloud; после входа редирект на `127.0.0.1:8765/callback` поймает listener BetterRadio, а PKCE-код обменяется на токены;
   - **Sign out of SoundCloud** очищает токены (кнопки входа/выхода показываются по состоянию сессии).

Токены хранятся в `%USERPROFILE%\AppData\LocalLow\Amistech\<Игра>\BetterRadio\SoundCloudExample_tokens.json`. Пока константы — пустышки или нет токенов, `GetAvailability() == Unavailable`, и станция пропускается в циклах, не мешая штатному радио.

## Как это устроено

- `SoundCloudExample.cs` — регистрация модуля: `BetterRadioApi.RegisterModule(new SoundCloudStationModule())`.
- `SoundCloudAuth.cs`:
  - `SoundCloudConfig` — встроенные константы вместо ini, проверка на пустышки `YOUR_...`;
  - `SoundCloudTokens` — чтение/запись токенов через `BetterRadio.Api.Json`;
  - `SoundCloudAuthManager` — PKCE (`S256`), `Application.OpenURL`, `Http.WaitCallback` для callback, обмен кода и refresh через `Http.PostForm`, статус для UI;
  - `SoundCloudApi` — обёртка над `BetterRadio.Api.Http`.
- `SoundCloudStation.cs`:
  - `TrackListStation`: id `soundcloud`, 90–92 МГц, `SNDCLD`, порядок 30;
  - `FetchTracks(maxTracks)` может выполниться до `OnStart` при прогреве после загрузки мира, а затем в фоновом потоке BetterRadio: станция лениво создаёт/использует сессию, получает токен, resolve плейлиста или персональной ленты/чартов, резолвит progressive-транскодинги и stream URL, возвращает до 5 треков за батч;
  - режим ограниченного плейлиста (`PlaylistUrl` задан) выставляет `IsPlaylist = true` и `PlaylistComplete = true` в последнем батче, чтобы BetterRadio закэшировал, перемешал и зациклил плейлист;
  - режим ленты добирает рекомендации через BFS по `/tracks/{id}/related`, когда ядро запрашивает новые треки;
  - `Tick()` вызывается BetterRadio для всех станций на главном потоке — обновляет статус в настройках.

## Сборка

1. Скопируй `Directory.Build.props.example` в `Directory.Build.props` и укажи пути:
   ```xml
   <GameManagedDir>C:\PATH\TO\My Winter Car\mywintercar_Data\Managed</GameManagedDir>
   <GameModsDir>C:\PATH\TO\My Winter Car\Mods</GameModsDir>
   <BetterRadioDll>$(GameModsDir)\BetterRadio.dll</BetterRadioDll>
   ```
   Пути также можно передать через `/p:GameManagedDir=...`, `/p:GameModsDir=...`, `/p:BetterRadioDll=...`.
2. Установи `BetterRadio.dll` (версии 2.1.0+) в `Mods` игры.
3. Собери:
   ```powershell
   msbuild SoundCloudExample.csproj /p:Configuration=Release
   ```

Готовая DLL: `bin\Release\SoundCloudExample.dll`; при заданном `MWCMODSFOLDER` она копируется в `Mods`. Распространять нужно только `SoundCloudExample.dll`; `BetterRadio.dll` пользователь ставит отдельно. `Directory.Build.props` с локальными путями и папки сборки уже добавлены в `.gitignore`.

## Примечания

- SoundCloud API v2 (`api-v2.soundcloud.com`) — неофициальный внутренний API веб-плеера; `/resolve`, `/stream`, `/tracks/{id}/related`, `/charts` могут меняться. OAuth-эндпоинты — официальные (`secure.soundcloud.com/authorize`, `/oauth/token`, Authorization Code + PKCE).
- В примере используются только `progressive`-транскодинги (MP3/M4A/OGG/FLAC); HLS и треки, требующие подписки/иных прав, пропускаются.
- HTTP выполняется через `BetterRadio.Api.Http` (TLS 1.2/1.3 в зависимости от ОС).
