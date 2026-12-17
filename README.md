# SoundCloud Example — station add-on for BetterRadio

**English** | [Русский](README.ru.md)

A complete third-party MSCLoader mod example that adds the **SoundCloud** station to the car radio (90–92 MHz), home stereo and portable radio via the public `BetterRadio.dll` API.

Features:
- **OAuth 2.1 Authorization Code + PKCE** sign-in to SoundCloud, automatic rotation of single-use refresh tokens, and on-disk token storage.
- **Built on `TrackListStation`**: the station only returns batches of up to 5 tracks; BetterRadio handles the URL queue, prefetching, skipping, refilling, random tune-in/resume and the unified queue/history window (F8).
  - When `PlaylistUrl` is set — the whole playlist/track is returned as a bounded playlist (`IsPlaylist` / `PlaylistComplete`): BetterRadio caches up to 64 tracks in RAM (16 MiB per track), shuffles and loops them without re-downloading.
  - When `PlaylistUrl` is empty — uses the signed-in account's personal `/stream` feed (falling back to public SoundCloud charts), then expands with related tracks via `/tracks/{id}/related` (BFS, shuffling, `HashSet` deduplication) when the engine asks for more tracks.
- **All HTTP goes through `BetterRadio.Api.Http`**:
  - API requests, OAuth exchange, refresh, SoundCloud API v2 and the local OAuth callback listener (`Http.WaitCallback`) are all handled by BetterRadio;
  - TLS support depends on the OS (up to TLS 1.3).
- **JSON** comes from `BetterRadio.Api.Json`; no custom parser is needed.
- **No .ini file**: `client_id`, `client_secret`, `redirect_uri`, limits and optional `PlaylistUrl` are constants in `SoundCloudAuth.cs` (class `SoundCloudConfig`).

## Requirements

- Installed **BetterRadio** 2.1.0+ (`BetterRadio.dll` in the `Mods` folder) with `TrackListStation`, `BetterRadio.Api.Json`, `BetterRadio.Api.Http` and per-frame ticking for all registered stations.
- MSCLoader 1.4.2, My Summer Car / My Winter Car.
- For building: Visual Studio / MSBuild and .NET Framework 3.5; game paths are configured in `Directory.Build.props` (copy `Directory.Build.props.example`).

## OAuth setup

1. Create/select a SoundCloud app and get its `client_id` and `client_secret`; register Redirect URI `http://127.0.0.1:8765/callback`.
2. Replace the placeholders in `SoundCloudAuth.cs` inside `SoundCloudConfig`:
   ```csharp
   public const string DefaultClientId = "YOUR_SOUNDCLOUD_CLIENT_ID";
   public const string DefaultClientSecret = "YOUR_SOUNDCLOUD_CLIENT_SECRET";
   public const string DefaultRedirectUri = "http://127.0.0.1:8765/callback";
   public const string DefaultPlaylistUrl = ""; // empty = personal stream + related tracks
   ```
   `redirect_uri` must exactly match the Redirect URI configured in the SoundCloud app.
3. Launch the game and open BetterRadio settings → **SoundCloud** section:
   - **Sign in to SoundCloud** — opens the SoundCloud browser page; after sign-in, the redirect to `127.0.0.1:8765/callback` is caught by BetterRadio's listener and the PKCE code is exchanged for tokens;
   - **Sign out of SoundCloud** clears the tokens (the sign-in/sign-out buttons are shown based on session state).

Tokens are stored in `%USERPROFILE%\AppData\LocalLow\Amistech\<Game>\BetterRadio\SoundCloudExample_tokens.json`. While the constants are placeholders or no tokens are stored, `GetAvailability() == Unavailable` and the station is skipped in channel cycles without interfering with vanilla radio.

## How it works

- `SoundCloudExample.cs` — module registration: `BetterRadioApi.RegisterModule(new SoundCloudStationModule())`.
- `SoundCloudAuth.cs`:
  - `SoundCloudConfig` — built-in constants instead of an ini file, placeholder validation via `YOUR_...`;
  - `SoundCloudTokens` — token read/write through `BetterRadio.Api.Json`;
  - `SoundCloudAuthManager` — PKCE (`S256`), `Application.OpenURL`, `Http.WaitCallback` for the callback, code exchange and refresh through `Http.PostForm`, status text for the UI;
  - `SoundCloudApi` — wrapper over `BetterRadio.Api.Http`.
- `SoundCloudStation.cs`:
  - `TrackListStation`: id `soundcloud`, 90–92 MHz, `SNDCLD`, order 30;
  - `FetchTracks(maxTracks)` may run before `OnStart` during world-load preload and then on a BetterRadio background thread: the station creates/uses its session lazily, obtains a token, resolves the playlist or personal feed/charts, resolves progressive transcodings and stream URLs, and returns up to 5 tracks per batch;
  - bounded playlist mode (`PlaylistUrl` set) returns `IsPlaylist = true` and `PlaylistComplete = true` on the last batch, so BetterRadio caches, shuffles and loops it;
  - stream mode expands recommendations with BFS over `/tracks/{id}/related` whenever the engine requests more tracks;
  - `Tick()` is called by BetterRadio for all stations on the main thread — updates the settings status.

## Build

1. Copy `Directory.Build.props.example` to `Directory.Build.props` and set the paths:
   ```xml
   <GameManagedDir>C:\PATH\TO\My Winter Car\mywintercar_Data\Managed</GameManagedDir>
   <GameModsDir>C:\PATH\TO\My Winter Car\Mods</GameModsDir>
   <BetterRadioDll>$(GameModsDir)\BetterRadio.dll</BetterRadioDll>
   ```
   The paths can also be passed via `/p:GameManagedDir=...`, `/p:GameModsDir=...`, `/p:BetterRadioDll=...`.
2. Install `BetterRadio.dll` (version 2.1.0+) into the game's `Mods` folder.
3. Build:
   ```powershell
   msbuild SoundCloudExample.csproj /p:Configuration=Release
   ```

Output DLL: `bin\Release\SoundCloudExample.dll`; when `MWCMODSFOLDER` is set it is copied to `Mods`. Distribute only `SoundCloudExample.dll`; users install `BetterRadio.dll` separately. `Directory.Build.props` with local paths and build folders are already listed in `.gitignore`.

## Notes

- SoundCloud API v2 (`api-v2.soundcloud.com`) is an unofficial internal web-player API; `/resolve`, `/stream`, `/tracks/{id}/related`, `/charts` may change. OAuth endpoints are official (`secure.soundcloud.com/authorize`, `/oauth/token`, Authorization Code + PKCE).
- The example uses only `progressive` transcodings (MP3/M4A/OGG/FLAC); HLS and tracks requiring a subscription/other rights are skipped.
- HTTP is performed through `BetterRadio.Api.Http` (TLS 1.2/1.3 depending on the OS).
