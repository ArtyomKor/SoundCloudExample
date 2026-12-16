using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using BetterRadio.Api;

namespace SoundCloudExample
{
    /// <summary>
    /// SoundCloud station example:
    /// - OAuth 2.1 (Authorization Code + PKCE) sign-in via SoundCloudAuthManager;
    /// - seeds from a configured playlist URL (optional constant), or from the
    ///   signed-in user's personalized stream (with public charts fallback);
    /// - recommendation system that expands the queue with related tracks from
    ///   SoundCloud's related-tracks graph, avoiding duplicates;
    /// - all HTTP (API + OAuth token exchange + callback listener) goes through
    ///   BetterRadio's native Rust HTTP functions (BetterRadio.Api.Http);
    /// - all audio is played through BetterRadio's built-in URL queue.
    /// </summary>
    internal sealed class SoundCloudStation : TrackListStation
    {
        private sealed class Session
        {
            public int Generation;
            public bool PlaylistMode;
            public bool Initialized;
            public List<Dictionary<string, object>> PlaylistTracks;
            public int PlaylistCursor;
            public int ResolvedCount;
            public HashSet<string> Seen = new HashSet<string>();
            public Queue<Dictionary<string, object>> Candidates = new Queue<Dictionary<string, object>>();
            public Queue<string> Frontier = new Queue<string>();
            public HashSet<string> Expanded = new HashSet<string>();
            public Random Random = new Random();
        }

        private readonly StationDescriptor _descriptor;
        private readonly SoundCloudAuthManager _auth = new SoundCloudAuthManager();
        private readonly object _stateLock = new object();
        private bool _running;
        private int _generation;
        private Session _session;
        private string _lastStatusText;

        internal event Action<string> StatusChanged;

        public SoundCloudStation()
        {
            _descriptor = new StationDescriptor(
                "soundcloud",
                ExampleText.Get("SoundCloud (90–92 MHz)", "SoundCloud (90–92 МГц)"),
                "SNDCLD")
            {
                MinFrequencyMHz = 90.0f,
                MaxFrequencyMHz = 92.0f,
                OnHomeStereo = true,
                OnPortableRadio = true,
                ChannelOrder = 30
            };
        }

        public override StationDescriptor Descriptor { get { return _descriptor; } }

        internal string StatusText
        {
            get { return _auth.GetStatusText(); }
        }

        internal bool HasStoredSession
        {
            get { return _auth.HasStoredSession; }
        }

        internal void ReloadAll()
        {
            _auth.ReloadTokens();
        }

        internal string StartSignIn()
        {
            return _auth.StartSignIn();
        }

        internal string SignOut()
        {
            return _auth.SignOut();
        }

        public override StationAvailability GetAvailability()
        {
            SoundCloudConfig config = _auth.CurrentConfig;
            if (config == null || !config.IsConfigured) return StationAvailability.Unavailable;
            return _auth.HasStoredSession ? StationAvailability.Available : StationAvailability.Unavailable;
        }

        protected override bool OnStart(StationContext context)
        {
            SoundCloudConfig config = _auth.CurrentConfig;
            if (config == null || !config.IsConfigured)
            {
                string message = ExampleText.Get(
                    "SoundCloud is not configured: set ClientId and ClientSecret in SoundCloudConfig.",
                    "SoundCloud не настроен: укажите ClientId и ClientSecret в SoundCloudConfig.");
                context.ReportError(message);
                context.LogError(message);
                return false;
            }
            if (!_auth.HasStoredSession)
            {
                string message = ExampleText.Get(
                    "SoundCloud: not signed in. Open BetterRadio settings and sign in.",
                    "SoundCloud: вход не выполнен. Откройте настройки BetterRadio и войдите.");
                context.ReportError(message);
                context.LogError(message);
                return false;
            }

            lock (_stateLock)
            {
                _running = true;
                _generation++;
                _session = new Session
                {
                    Generation = _generation,
                    PlaylistMode = !string.IsNullOrEmpty(config.PlaylistUrl)
                };
            }

            context.SetStatus("buffering", "", "");
            return true;
        }

        protected override void OnStop()
        {
            lock (_stateLock)
            {
                _running = false;
                _generation++;
                _session = null;
            }
        }

        public override void Tick()
        {
            base.Tick();

            // Tick is called for all registered stations on the main thread.
            string status = _auth.GetStatusText();
            if (status != _lastStatusText)
            {
                _lastStatusText = status;
                Action<string> handler = StatusChanged;
                if (handler != null)
                {
                    try { handler(status); } catch { }
                }
            }
        }

        private bool IsCancelled(int generation)
        {
            lock (_stateLock)
            {
                return !_running || generation != _generation;
            }
        }

        private static TrackBatch ErrorBatch(string message)
        {
            var batch = new TrackBatch();
            batch.Error = message ?? "";
            return batch;
        }

        public override TrackBatch FetchTracks(int maxTracks)
        {
            SoundCloudConfig config = _auth.CurrentConfig;
            if (config == null || !config.IsConfigured)
            {
                return ErrorBatch(ExampleText.Get(
                    "SoundCloud is not configured: set ClientId and ClientSecret in SoundCloudConfig.",
                    "SoundCloud не настроен: укажите ClientId и ClientSecret в SoundCloudConfig."));
            }

            Session session;
            lock (_stateLock)
            {
                session = _session;
            }
            if (session == null)
            {
                return ErrorBatch(ExampleText.Get(
                    "SoundCloud: not signed in.",
                    "SoundCloud: вход не выполнен."));
            }
            int generation = session.Generation;

            try
            {
                string tokenError;
                string token = _auth.EnsureValidAccessToken(out tokenError);
                if (IsCancelled(generation)) return new TrackBatch();
                if (string.IsNullOrEmpty(token))
                {
                    return ErrorBatch(tokenError ?? ExampleText.Get(
                        "SoundCloud: not signed in.",
                        "SoundCloud: вход не выполнен."));
                }

                return session.PlaylistMode
                    ? FetchPlaylistBatch(session, config, token, maxTracks)
                    : FetchInfiniteBatch(session, config, token, maxTracks);
            }
            catch (Exception ex)
            {
                return ErrorBatch(ExampleText.Get(
                    "SoundCloud error: " + ex.Message,
                    "Ошибка SoundCloud: " + ex.Message));
            }
        }

        private TrackBatch FetchPlaylistBatch(
            Session session,
            SoundCloudConfig config,
            string token,
            int maxTracks)
        {
            int generation = session.Generation;
            if (!session.Initialized)
            {
                List<Dictionary<string, object>> playlist = ResolvePlaylist(config, token, generation);
                if (IsCancelled(generation)) return new TrackBatch();
                if (playlist == null || playlist.Count == 0)
                {
                    return ErrorBatch(ExampleText.Get(
                        "SoundCloud: no seed tracks found. Check the configured playlist.",
                        "SoundCloud: не найдено стартовых треков. Проверьте плейлист."));
                }
                session.PlaylistTracks = playlist;
                session.PlaylistCursor = 0;
                session.Initialized = true;
            }

            int limit = Math.Max(1, Math.Min(maxTracks, TrackListStation.BatchSize));
            var batch = new TrackBatch();
            batch.IsPlaylist = true;
            batch.Shuffle = true;

            while (batch.Tracks.Count < limit && session.PlaylistCursor < session.PlaylistTracks.Count)
            {
                if (IsCancelled(generation)) return new TrackBatch();
                Dictionary<string, object> raw = session.PlaylistTracks[session.PlaylistCursor++];
                StationTrack track = TryResolveTrack(raw, config, token, generation, session.Seen);
                if (track != null)
                {
                    batch.Add(track);
                    session.ResolvedCount++;
                }
            }
            batch.PlaylistComplete = session.PlaylistCursor >= session.PlaylistTracks.Count;

            if (batch.Tracks.Count == 0 && session.ResolvedCount == 0)
            {
                session.Initialized = false;
                return ErrorBatch(ExampleText.Get(
                    "SoundCloud: no playable progressive streams found in the playlist.",
                    "SoundCloud: в плейлисте не найдено воспроизводимых progressive-потоков."));
            }
            return batch;
        }

        private TrackBatch FetchInfiniteBatch(
            Session session,
            SoundCloudConfig config,
            string token,
            int maxTracks)
        {
            int generation = session.Generation;
            if (!session.Initialized)
            {
                List<Dictionary<string, object>> seeds = FetchPersonalizedSeeds(config, token, generation);
                if (IsCancelled(generation)) return new TrackBatch();
                if (seeds == null || seeds.Count == 0)
                {
                    return ErrorBatch(ExampleText.Get(
                        "SoundCloud: no seed tracks found. Check your account/stream.",
                        "SoundCloud: не найдено стартовых треков. Проверьте аккаунт/ленту."));
                }
                int seedWanted = Math.Max(1, config.SeedTracks);
                for (int i = 0; i < seeds.Count && i < seedWanted; i++)
                    session.Candidates.Enqueue(seeds[i]);
                session.Initialized = true;
            }

            int limit = Math.Max(1, Math.Min(maxTracks, TrackListStation.BatchSize));
            var batch = new TrackBatch();
            int expansions = 0;
            while (batch.Tracks.Count < limit)
            {
                if (IsCancelled(generation)) return new TrackBatch();

                while (batch.Tracks.Count < limit && session.Candidates.Count > 0)
                {
                    Dictionary<string, object> raw = session.Candidates.Dequeue();
                    StationTrack track = TryResolveTrack(raw, config, token, generation, session.Seen);
                    if (track == null) continue;
                    batch.Add(track);
                    session.ResolvedCount++;
                    if (session.Frontier.Count < 200)
                        session.Frontier.Enqueue(track.Id);
                }
                if (batch.Tracks.Count >= limit) break;

                if (session.Frontier.Count == 0)
                {
                    // Re-expand previously seen tracks to discover more recommendations.
                    if (session.Seen.Count == 0) break;
                    session.Expanded.Clear();
                    foreach (string id in session.Seen)
                    {
                        if (session.Frontier.Count >= 200) break;
                        session.Frontier.Enqueue(id);
                    }
                    if (session.Frontier.Count == 0) break;
                }

                if (expansions >= 4) break;
                expansions++;
                string parentId = session.Frontier.Dequeue();
                if (!session.Expanded.Add(parentId)) continue;
                List<Dictionary<string, object>> related =
                    FetchRelated(parentId, config, token, generation);
                if (IsCancelled(generation)) return new TrackBatch();
                if (related == null || related.Count == 0) continue;
                Shuffle(related, session.Random);
                for (int i = 0; i < related.Count && session.Candidates.Count < 100; i++)
                    session.Candidates.Enqueue(related[i]);
            }

            if (batch.Tracks.Count == 0 && session.ResolvedCount == 0)
            {
                return ErrorBatch(ExampleText.Get(
                    "SoundCloud: no playable progressive streams found.",
                    "SoundCloud: не найдено воспроизводимых progressive-потоков."));
            }
            return batch;
        }

        private List<Dictionary<string, object>> ResolvePlaylist(
            SoundCloudConfig config,
            string token,
            int generation)
        {
            string url = "https://api-v2.soundcloud.com/resolve?url=" +
                Uri.EscapeDataString(config.PlaylistUrl) +
                "&client_id=" + Uri.EscapeDataString(config.ClientId) + "&format=json";
            string json = SoundCloudApi.Get(url, token);
            if (IsCancelled(generation)) return null;
            Dictionary<string, object> root = Json.ParseObject(json);
            string apiError = Json.GetString(root, "error");
            if (!string.IsNullOrEmpty(apiError) || Json.HasKey(root, "errors"))
                throw new Exception("SoundCloud resolve error: " + (apiError ?? json));

            string kind = Json.GetString(root, "kind");
            var tracks = new List<Dictionary<string, object>>();
            if (kind == "playlist" || kind == "system-playlist")
            {
                List<object> items = Json.GetArray(root, "tracks");
                if (items != null)
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        var track = items[i] as Dictionary<string, object>;
                        if (track != null) tracks.Add(track);
                    }
                }
            }
            else if (kind == "track")
            {
                tracks.Add(root);
            }
            else
            {
                throw new Exception("Unsupported SoundCloud URL kind '" + (kind ?? "?") + "'");
            }
            return tracks;
        }

        private List<Dictionary<string, object>> FetchPersonalizedSeeds(
            SoundCloudConfig config,
            string token,
            int generation)
        {
            int limit = Math.Max(10, Math.Min(50, Math.Max(config.SeedTracks * 2, config.SeedTracks)));
            try
            {
                string streamUrl = "https://api-v2.soundcloud.com/stream?client_id=" +
                    Uri.EscapeDataString(config.ClientId) + "&limit=" + limit;
                string streamJson = SoundCloudApi.Get(streamUrl, token);
                if (IsCancelled(generation)) return null;
                List<Dictionary<string, object>> streamTracks = ExtractTrackCollection(Json.ParseObject(streamJson));
                if (streamTracks.Count > 0) return streamTracks;
            }
            catch
            {
                if (IsCancelled(generation)) return null;
                // Stream may be unavailable for accounts without follows; fall back to charts.
            }

            if (IsCancelled(generation)) return null;
            string chartsUrl = "https://api-v2.soundcloud.com/charts?kind=top&genre=soundcloud:genres:all-music&client_id=" +
                Uri.EscapeDataString(config.ClientId) + "&limit=" + limit;
            string chartsJson = SoundCloudApi.Get(chartsUrl, token);
            if (IsCancelled(generation)) return null;
            return ExtractTrackCollection(Json.ParseObject(chartsJson));
        }

        private List<Dictionary<string, object>> FetchRelated(
            string trackId,
            SoundCloudConfig config,
            string token,
            int generation)
        {
            string url = "https://api-v2.soundcloud.com/tracks/" + Uri.EscapeDataString(trackId) +
                "/related?client_id=" + Uri.EscapeDataString(config.ClientId) + "&limit=20";
            string json = SoundCloudApi.Get(url, token);
            if (IsCancelled(generation)) return null;
            return ExtractTrackCollection(Json.ParseObject(json));
        }

        private static List<Dictionary<string, object>> ExtractTrackCollection(Dictionary<string, object> root)
        {
            var result = new List<Dictionary<string, object>>();
            if (root == null) return result;
            List<object> collection = Json.GetArray(root, "collection");
            if (collection == null) return result;
            for (int i = 0; i < collection.Count; i++)
            {
                var item = collection[i] as Dictionary<string, object>;
                if (item == null) continue;
                Dictionary<string, object> track = Json.GetObject(item, "track");
                if (track == null) track = Json.GetObject(item, "origin");
                if (track == null && item.ContainsKey("id") && item.ContainsKey("title"))
                    track = item;
                if (track != null && track.ContainsKey("id") && track.ContainsKey("title"))
                    result.Add(track);
            }
            return result;
        }

        private StationTrack TryResolveTrack(
            Dictionary<string, object> track,
            SoundCloudConfig config,
            string token,
            int generation,
            HashSet<string> seen)
        {
            if (track == null) return null;
            long idValue = Json.GetLong(track, "id");
            if (idValue <= 0) return null;
            string id = idValue.ToString(CultureInfo.InvariantCulture);
            if (seen.Contains(id)) return null;
            seen.Add(id);

            string streamUrl;
            string extension;
            ResolveStream(id, track, config, token, generation, out streamUrl, out extension);
            if (IsCancelled(generation)) return null;
            if (string.IsNullOrEmpty(streamUrl)) return null;

            string title = Json.GetString(track, "title") ?? "SoundCloud";
            Dictionary<string, object> user = Json.GetObject(track, "user");
            string artist = user != null ? (Json.GetString(user, "username") ?? "") : "";
            long durationMs = Json.GetLong(track, "duration");
            return new StationTrack(id, streamUrl, extension, title, artist, durationMs);
        }

        private void ResolveStream(
            string trackId,
            Dictionary<string, object> track,
            SoundCloudConfig config,
            string token,
            int generation,
            out string streamUrl,
            out string extension)
        {
            streamUrl = null;
            extension = "mp3";

            Dictionary<string, object> fullTrack = track;
            Dictionary<string, object> media = Json.GetObject(fullTrack, "media");
            if (media == null || Json.GetArray(media, "transcodings") == null)
            {
                string detailUrl = "https://api-v2.soundcloud.com/tracks/" + Uri.EscapeDataString(trackId) +
                    "?client_id=" + Uri.EscapeDataString(config.ClientId);
                string detailJson = SoundCloudApi.Get(detailUrl, token);
                if (IsCancelled(generation)) return;
                Dictionary<string, object> detail = Json.ParseObject(detailJson);
                if (detail.ContainsKey("id") && detail.ContainsKey("title")) fullTrack = detail;
                media = Json.GetObject(fullTrack, "media");
            }
            if (media == null) return;
            List<object> transcodings = Json.GetArray(media, "transcodings");
            if (transcodings == null) return;

            string chosenUrl = null;
            string chosenExt = "mp3";
            string fallbackUrl = null;
            string fallbackExt = "mp3";
            for (int i = 0; i < transcodings.Count; i++)
            {
                var transcoding = transcodings[i] as Dictionary<string, object>;
                if (transcoding == null) continue;
                Dictionary<string, object> format = Json.GetObject(transcoding, "format");
                if (format == null) continue;
                string protocol = Json.GetString(format, "protocol");
                if (protocol != "progressive") continue;
                string url = Json.GetString(transcoding, "url");
                if (string.IsNullOrEmpty(url)) continue;
                string mime = (Json.GetString(format, "mime_type") ?? "").ToLowerInvariant();
                string ext = "mp3";
                if (mime.IndexOf("mpeg", StringComparison.Ordinal) >= 0 || mime.IndexOf("mp3", StringComparison.Ordinal) >= 0) ext = "mp3";
                else if (mime.IndexOf("mp4", StringComparison.Ordinal) >= 0 || mime.IndexOf("aac", StringComparison.Ordinal) >= 0) ext = "m4a";
                else if (mime.IndexOf("ogg", StringComparison.Ordinal) >= 0) ext = "ogg";
                else if (mime.IndexOf("flac", StringComparison.Ordinal) >= 0) ext = "flac";
                if (ext == "mp3")
                {
                    chosenUrl = url;
                    chosenExt = ext;
                    break;
                }
                if (fallbackUrl == null)
                {
                    fallbackUrl = url;
                    fallbackExt = ext;
                }
            }
            string transcodingUrl = chosenUrl ?? fallbackUrl;
            string transcodingExt = chosenUrl != null ? chosenExt : fallbackExt;
            if (string.IsNullOrEmpty(transcodingUrl)) return;

            string requestUrl = AppendQuery(transcodingUrl, "client_id", config.ClientId);
            string authorization = Json.GetString(fullTrack, "track_authorization");
            if (!string.IsNullOrEmpty(authorization))
                requestUrl = AppendQuery(requestUrl, "track_authorization", authorization);
            string json = SoundCloudApi.Get(requestUrl, token);
            if (IsCancelled(generation)) return;
            Dictionary<string, object> data = Json.ParseObject(json);
            string finalUrl = data != null ? Json.GetString(data, "url") : null;
            if (string.IsNullOrEmpty(finalUrl))
            {
                string trimmed = (json ?? "").Trim();
                if (trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase)) finalUrl = trimmed;
            }
            streamUrl = finalUrl;
            extension = transcodingExt;
        }

        private static string AppendQuery(string url, string key, string value)
        {
            if (string.IsNullOrEmpty(value)) return url;
            return url + (url.IndexOf('?') >= 0 ? "&" : "?") +
                key + "=" + Uri.EscapeDataString(value);
        }

        private static void Shuffle<T>(List<T> list, Random random)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                T tmp = list[i];
                list[i] = list[j];
                list[j] = tmp;
            }
        }
    }

    internal sealed class SoundCloudStationModule : IRadioStationModule
    {
        private SoundCloudStation _station;

        public string Id { get { return "soundcloud"; } }
        public string Name { get { return "SoundCloud"; } }

        public void Initialize(IBetterRadioHost host)
        {
            _station = new SoundCloudStation();
            _station.ReloadAll();
            host.RegisterStation(_station);
            host.AddSettingsSection(BuildSettings);
        }

        private void BuildSettings(StationSettingsPanel panel)
        {
            _station.ReloadAll();
            panel.AddHeader(ExampleText.Get("SoundCloud (90–92 MHz)", "SoundCloud (90–92 МГц)"));
            StationSettingsLabel label = panel.AddText(_station.StatusText);

            StationSettingsButton signInButton = null;
            StationSettingsButton signOutButton = null;
            Action refreshButtons = () =>
            {
                bool signedIn = _station.HasStoredSession;
                if (signInButton != null) signInButton.SetVisible(!signedIn);
                if (signOutButton != null) signOutButton.SetVisible(signedIn);
            };

            signInButton = panel.AddButtonWithVisibility(
                ExampleText.Get("Sign in to SoundCloud", "Войти в SoundCloud"),
                () =>
                {
                    _station.StartSignIn();
                    label.SetValue(_station.StatusText);
                    refreshButtons();
                });
            signOutButton = panel.AddButtonWithVisibility(
                ExampleText.Get("Sign out of SoundCloud", "Выйти из SoundCloud"),
                () =>
                {
                    _station.SignOut();
                    label.SetValue(_station.StatusText);
                    refreshButtons();
                });
            _station.StatusChanged += text =>
            {
                label.SetValue(text);
                refreshButtons();
            };
            refreshButtons();
        }
    }
}
