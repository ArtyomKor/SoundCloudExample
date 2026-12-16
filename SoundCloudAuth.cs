using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BetterRadio.Api;
using UnityEngine;

namespace SoundCloudExample
{
    /// <summary>
    /// SoundCloud OAuth 2.1 (Authorization Code + PKCE) and token storage.
    /// All network requests go through BetterRadio's native HTTP API (Rust
    /// reqwest/native-tls); the local OAuth callback listener is also native
    /// (BetterRadio.Api.Http.WaitCallback). No C# System.Net HTTP is used.
    /// </summary>
    internal sealed class SoundCloudAuthManager
    {
        private sealed class PendingAuth
        {
            public string Verifier;
            public string State;
            public string AuthUrl;
            public int Generation;
        }

        private readonly object _sync = new object();
        private readonly SoundCloudConfig _config = new SoundCloudConfig();
        private SoundCloudTokens _tokens = new SoundCloudTokens();
        private bool _tokensLoaded;
        private PendingAuth _pendingAuth;
        private string _message = "";
        private int _authGeneration;

        public void ReloadTokens()
        {
            SoundCloudTokens tokens = SoundCloudTokens.Load(SoundCloudTokens.FilePath);
            lock (_sync)
            {
                _tokens = tokens;
                _tokensLoaded = true;
            }
        }

        public SoundCloudConfig CurrentConfig
        {
            get { return _config; }
        }

        public bool HasStoredSession
        {
            get
            {
                lock (_sync)
                {
                    EnsureTokensLoadedLocked();
                    return _tokens != null && _tokens.HasAny;
                }
            }
        }

        public string StartSignIn()
        {
            SoundCloudConfig config = _config;
            if (!config.IsConfigured)
            {
                SetMessage(ExampleText.Get(
                    "Set ClientId and ClientSecret constants in SoundCloudConfig (" + "SoundCloudAuth.cs" + ").",
                    "Укажите константы ClientId и ClientSecret в SoundCloudConfig (SoundCloudAuth.cs)."));
                return GetStatusText();
            }

            lock (_sync)
            {
                if (_pendingAuth != null)
                {
                    PendingAuth existing = _pendingAuth;
                    try { Application.OpenURL(existing.AuthUrl); } catch { }
                    return GetStatusText();
                }
            }

            string verifier = RandomUrlSafe(32);
            string challenge = CreateCodeChallenge(verifier);
            string state = RandomUrlSafe(16);
            string authUrl =
                "https://secure.soundcloud.com/authorize?client_id=" + Uri.EscapeDataString(config.ClientId) +
                "&redirect_uri=" + Uri.EscapeDataString(config.RedirectUri) +
                "&response_type=code&code_challenge=" + Uri.EscapeDataString(challenge) +
                "&code_challenge_method=S256&state=" + Uri.EscapeDataString(state);

            PendingAuth pending;
            lock (_sync)
            {
                _authGeneration++;
                pending = new PendingAuth
                {
                    Verifier = verifier,
                    State = state,
                    AuthUrl = authUrl,
                    Generation = _authGeneration
                };
                _pendingAuth = pending;
                _message = "";
            }

            try
            {
                Application.OpenURL(authUrl);
            }
            catch (Exception ex)
            {
                SetMessage(ExampleText.Get("Could not open browser: " + ex.Message, "Не удалось открыть браузер: " + ex.Message));
                ClearPending(pending);
                return GetStatusText();
            }

            Uri redirect;
            bool loopback = false;
            int port = 0;
            if (Uri.TryCreate(config.RedirectUri, UriKind.Absolute, out redirect))
            {
                string host = redirect.Host.ToLowerInvariant();
                loopback = host == "localhost" || host == "127.0.0.1" || host == "::1";
                port = redirect.Port;
            }
            if (!loopback || port <= 0)
            {
                SetMessage(ExampleText.Get(
                    "redirect_uri must be a local loopback URL (for example http://127.0.0.1:8765/callback).",
                    "redirect_uri должен быть локальным loopback-адресом (например http://127.0.0.1:8765/callback)."));
                ClearPending(pending);
                return GetStatusText();
            }

            SetMessage(ExampleText.Get(
                "Browser opened. Waiting for SoundCloud sign-in callback...",
                "Браузер открыт. Ожидание ответа SoundCloud..."));
            var listenerThread = new Thread(() => ListenForCallback(pending, port));
            listenerThread.IsBackground = true;
            listenerThread.Name = "SoundCloudAuthCallback";
            listenerThread.Start();
            return GetStatusText();
        }

        public string SignOut()
        {
            PendingAuth pending;
            lock (_sync)
            {
                _authGeneration++;
                pending = _pendingAuth;
                _pendingAuth = null;
                _tokens = new SoundCloudTokens();
                _tokensLoaded = true;
                SoundCloudTokens.Save(SoundCloudTokens.FilePath, _tokens);
                _message = ExampleText.Get("Signed out.", "Вход выполнен выход.");
            }
            return GetStatusText();
        }

        public string EnsureValidAccessToken(out string error)
        {
            error = null;
            lock (_sync)
            {
                EnsureTokensLoadedLocked();
                if (_tokens == null || !_tokens.HasAny)
                {
                    error = ExampleText.Get(
                        "SoundCloud: not signed in. Open settings and press Sign in.",
                        "SoundCloud: вход не выполнен. Откройте настройки и нажмите «Войти».");
                    return null;
                }

                long now = NowSeconds();
                if (!string.IsNullOrEmpty(_tokens.AccessToken) && _tokens.ExpiresAt > now + 60)
                    return _tokens.AccessToken;

                if (string.IsNullOrEmpty(_tokens.RefreshToken))
                {
                    error = ExampleText.Get(
                        "SoundCloud session expired; sign in again.",
                        "Сессия SoundCloud истекла; войдите снова.");
                    return null;
                }

                SoundCloudConfig config = _config;
                if (!config.IsConfigured)
                {
                    error = ExampleText.Get(
                        "SoundCloud: set ClientId and ClientSecret in SoundCloudConfig.",
                        "SoundCloud: укажите ClientId и ClientSecret в SoundCloudConfig.");
                    return null;
                }

                string oldRefresh = _tokens.RefreshToken;
                string oldUsername = _tokens.Username;
                var fields = new Dictionary<string, string>
                {
                    { "grant_type", "refresh_token" },
                    { "client_id", config.ClientId },
                    { "client_secret", config.ClientSecret },
                    { "refresh_token", oldRefresh }
                };

                string json;
                try
                {
                    json = SoundCloudApi.PostForm("https://secure.soundcloud.com/oauth/token", fields);
                }
                catch (Exception ex)
                {
                    error = ExampleText.Get(
                        "SoundCloud token refresh error: " + ex.Message,
                        "Ошибка обновления токена SoundCloud: " + ex.Message);
                    return null;
                }

                Dictionary<string, object> data = Json.ParseObject(json);
                string access = Json.GetString(data, "access_token");
                if (string.IsNullOrEmpty(access))
                {
                    string reason = Json.GetString(data, "error_description")
                        ?? Json.GetString(data, "error")
                        ?? Json.GetString(data, "message")
                        ?? "refresh failed";
                    if (reason.IndexOf("invalid_grant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        reason.IndexOf("invalid_token", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        reason.IndexOf("invalid_client", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _tokens = new SoundCloudTokens();
                        _tokensLoaded = true;
                        SoundCloudTokens.Save(SoundCloudTokens.FilePath, _tokens);
                    }
                    error = ExampleText.Get(
                        "SoundCloud token refresh error: " + reason,
                        "Ошибка обновления токена SoundCloud: " + reason);
                    return null;
                }

                long expiresIn = Json.GetLong(data, "expires_in");
                if (expiresIn <= 0) expiresIn = 3600;
                string refresh = Json.GetString(data, "refresh_token");
                if (string.IsNullOrEmpty(refresh)) refresh = oldRefresh;

                _tokens = new SoundCloudTokens
                {
                    AccessToken = access,
                    RefreshToken = refresh ?? "",
                    ExpiresAt = NowSeconds() + expiresIn,
                    Username = oldUsername ?? ""
                };
                _tokensLoaded = true;
                SoundCloudTokens.Save(SoundCloudTokens.FilePath, _tokens);
                return access;
            }
        }

        public string GetStatusText()
        {
            lock (_sync)
            {
                EnsureTokensLoadedLocked();
                var sb = new StringBuilder();
                SoundCloudConfig config = _config;
                if (!config.IsConfigured)
                {
                    sb.Append(ExampleText.Get(
                        "Not configured: set ClientId and ClientSecret in SoundCloudConfig (SoundCloudAuth.cs).",
                        "Не настроено: укажите ClientId и ClientSecret в SoundCloudConfig (SoundCloudAuth.cs)."));
                }
                else if (_tokens == null || !_tokens.HasAny)
                {
                    sb.Append(ExampleText.Get(
                        "Not signed in. Press 'Sign in to SoundCloud'.",
                        "Вход не выполнен. Нажмите «Войти в SoundCloud»."));
                }
                else
                {
                    long now = NowSeconds();
                    bool expired = _tokens.ExpiresAt > 0 && _tokens.ExpiresAt <= now + 60;
                    string session;
                    if (!string.IsNullOrEmpty(_tokens.RefreshToken))
                    {
                        session = expired
                            ? ExampleText.Get("Signed in (token will be refreshed)", "Вход выполнен (токен будет обновлён)")
                            : ExampleText.Get("Signed in", "Вход выполнен");
                    }
                    else
                    {
                        session = expired
                            ? ExampleText.Get("Session expired; sign in again", "Сессия истекла; войдите снова")
                            : ExampleText.Get("Signed in (no refresh token)", "Вход выполнен (без refresh-токена)");
                    }
                    sb.Append(session);
                    if (!string.IsNullOrEmpty(_tokens.Username))
                        sb.Append(" — ").Append(_tokens.Username);
                    if (!string.IsNullOrEmpty(config.PlaylistUrl))
                        sb.Append(ExampleText.Get(" | source: playlist + related tracks", " | источник: плейлист + похожие треки"));
                    else
                        sb.Append(ExampleText.Get(" | source: personal stream + related tracks", " | источник: личная лента + похожие треки"));
                }
                if (!string.IsNullOrEmpty(_message))
                {
                    if (sb.Length > 0) sb.Append(" | ");
                    sb.Append(_message);
                }
                return sb.ToString();
            }
        }

        private void EnsureTokensLoadedLocked()
        {
            if (_tokensLoaded) return;
            _tokens = SoundCloudTokens.Load(SoundCloudTokens.FilePath);
            _tokensLoaded = true;
        }

        private void SetMessage(string message)
        {
            lock (_sync)
            {
                _message = message ?? "";
            }
        }

        private void ClearPending(PendingAuth pending)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pendingAuth, pending)) _pendingAuth = null;
            }
        }

        private void ListenForCallback(PendingAuth pending, int port)
        {
            HttpCallbackResult callback = Http.WaitCallback(port, 300000);
            if (!callback.Ok)
            {
                if (IsPending(pending))
                {
                    SetMessage(ExampleText.Get(
                        "Callback listener error: " + callback.Error,
                        "Ошибка локального callback: " + callback.Error));
                }
                ClearPending(pending);
                return;
            }

            Dictionary<string, string> query = ParseQuery(callback.Query);
            string code, state, error, errorDescription;
            query.TryGetValue("code", out code);
            query.TryGetValue("state", out state);
            query.TryGetValue("error", out error);
            query.TryGetValue("error_description", out errorDescription);

            if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code) || state != pending.State)
            {
                string message = !string.IsNullOrEmpty(error)
                    ? (error + (string.IsNullOrEmpty(errorDescription) ? "" : ": " + errorDescription))
                    : "state mismatch or missing code";
                if (IsPending(pending))
                {
                    SetMessage(ExampleText.Get(
                        "Sign-in failed: " + message,
                        "Ошибка входа: " + message));
                }
                ClearPending(pending);
                return;
            }
            ExchangeCode(pending, code);
        }

        private bool IsPending(PendingAuth pending)
        {
            lock (_sync)
            {
                return pending.Generation == _authGeneration && ReferenceEquals(_pendingAuth, pending);
            }
        }

        private void ExchangeCode(PendingAuth pending, string code)
        {
            try
            {
                SoundCloudConfig config = _config;
                if (!config.IsConfigured)
                {
                    SetMessage(ExampleText.Get("SoundCloud is not configured.", "SoundCloud не настроен."));
                    return;
                }
                var fields = new Dictionary<string, string>
                {
                    { "grant_type", "authorization_code" },
                    { "client_id", config.ClientId },
                    { "client_secret", config.ClientSecret },
                    { "redirect_uri", config.RedirectUri },
                    { "code_verifier", pending.Verifier },
                    { "code", code }
                };
                string json = SoundCloudApi.PostForm("https://secure.soundcloud.com/oauth/token", fields);
                if (!IsPending(pending)) return;
                if (!ApplyTokenJson(json, null, pending.Generation)) return;
                FetchUsername(config, pending.Generation);
            }
            catch (Exception ex)
            {
                if (IsPending(pending))
                {
                    SetMessage(ExampleText.Get(
                        "SoundCloud sign-in failed: " + ex.Message,
                        "Ошибка входа SoundCloud: " + ex.Message));
                }
            }
            finally
            {
                ClearPending(pending);
            }
        }

        private bool ApplyTokenJson(string json, string fallbackRefresh, int generation)
        {
            Dictionary<string, object> data = Json.ParseObject(json);
            string access = Json.GetString(data, "access_token");
            if (string.IsNullOrEmpty(access))
            {
                string reason = Json.GetString(data, "error_description")
                    ?? Json.GetString(data, "error")
                    ?? Json.GetString(data, "message")
                    ?? "no access_token in response";
                SetMessage(ExampleText.Get(
                    "SoundCloud sign-in error: " + reason,
                    "Ошибка авторизации SoundCloud: " + reason));
                return false;
            }
            long expiresIn = Json.GetLong(data, "expires_in");
            if (expiresIn <= 0) expiresIn = 3600;
            string refresh = Json.GetString(data, "refresh_token");
            lock (_sync)
            {
                if (generation != _authGeneration) return false;
                if (string.IsNullOrEmpty(refresh) && !string.IsNullOrEmpty(fallbackRefresh))
                    refresh = fallbackRefresh;
                string username = _tokens != null ? _tokens.Username : "";
                _tokens = new SoundCloudTokens
                {
                    AccessToken = access,
                    RefreshToken = refresh ?? "",
                    ExpiresAt = NowSeconds() + expiresIn,
                    Username = username
                };
                _tokensLoaded = true;
                SoundCloudTokens.Save(SoundCloudTokens.FilePath, _tokens);
                _message = "";
            }
            return true;
        }

        private void FetchUsername(SoundCloudConfig config, int generation)
        {
            try
            {
                string token;
                lock (_sync) token = _tokens != null ? _tokens.AccessToken : null;
                if (string.IsNullOrEmpty(token)) return;
                string url = "https://api-v2.soundcloud.com/me?client_id=" + Uri.EscapeDataString(config.ClientId);
                string json = SoundCloudApi.Get(url, token);
                Dictionary<string, object> data = Json.ParseObject(json);
                string username = Json.GetString(data, "username");
                if (string.IsNullOrEmpty(username)) return;
                lock (_sync)
                {
                    if (generation == _authGeneration && _tokens != null && _tokens.AccessToken == token)
                    {
                        _tokens.Username = username;
                        SoundCloudTokens.Save(SoundCloudTokens.FilePath, _tokens);
                    }
                }
            }
            catch { }
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>();
            if (string.IsNullOrEmpty(query)) return result;
            int question = query.IndexOf('?');
            if (question >= 0) query = query.Substring(question + 1);
            int hash = query.IndexOf('#');
            if (hash >= 0) query = query.Substring(0, hash);
            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string pair = pairs[i];
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string key = eq >= 0 ? pair.Substring(0, eq) : pair;
                string value = eq >= 0 ? pair.Substring(eq + 1) : "";
                try
                {
                    key = Uri.UnescapeDataString(key.Replace('+', ' '));
                    value = Uri.UnescapeDataString(value.Replace('+', ' '));
                }
                catch { }
                result[key] = value;
            }
            return result;
        }

        private static string RandomUrlSafe(int byteCount)
        {
            byte[] bytes = new byte[byteCount];
            var rng = new RNGCryptoServiceProvider();
            rng.GetBytes(bytes);
            return Base64Url(bytes);
        }

        private static string CreateCodeChallenge(string verifier)
        {
            using (var sha = new SHA256Managed())
            {
                byte[] hash = sha.ComputeHash(Encoding.ASCII.GetBytes(verifier));
                return Base64Url(hash);
            }
        }

        private static string Base64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        private static long NowSeconds()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }
    }

    /// <summary>
    /// Embedded SoundCloud credentials/configuration. Replace the placeholder
    /// constants with your SoundCloud app values; no .ini file is required.
    /// </summary>
    internal sealed class SoundCloudConfig
    {
        // --- replace these placeholders with your SoundCloud app credentials ---
        public const string DefaultClientId = "YOUR_SOUNDCLOUD_CLIENT_ID";
        public const string DefaultClientSecret = "YOUR_SOUNDCLOUD_CLIENT_SECRET";
        public const string DefaultRedirectUri = "http://127.0.0.1:8765/callback";
        // Optional: public track/playlist URL. Non-empty = bounded looping playlist
        // cached in RAM by BetterRadio; empty = personal stream + related tracks.
        public const string DefaultPlaylistUrl = "";
        public const int DefaultSeedTracks = 10;
        // Legacy value kept for compatibility (TrackListStation refills on demand).
        public const int DefaultMaxTracks = 25;

        public string ClientId = DefaultClientId;
        public string ClientSecret = DefaultClientSecret;
        public string RedirectUri = DefaultRedirectUri;
        public string PlaylistUrl = DefaultPlaylistUrl;
        public int SeedTracks = DefaultSeedTracks;
        public int MaxTracks = DefaultMaxTracks;

        public bool IsConfigured
        {
            get
            {
                return IsRealValue(ClientId) && IsRealValue(ClientSecret) &&
                       !string.IsNullOrEmpty(RedirectUri);
            }
        }

        private static bool IsRealValue(string value)
        {
            return !string.IsNullOrEmpty(value) &&
                   !value.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class SoundCloudTokens
    {
        public string AccessToken = "";
        public string RefreshToken = "";
        public long ExpiresAt;
        public string Username = "";

        public bool HasAny
        {
            get { return !string.IsNullOrEmpty(AccessToken) || !string.IsNullOrEmpty(RefreshToken); }
        }

        public static string FilePath
        {
            get
            {
                return Path.Combine(
                    Path.Combine(Application.persistentDataPath, "BetterRadio"),
                    "SoundCloudExample_tokens.json");
            }
        }

        public static SoundCloudTokens Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return new SoundCloudTokens();
                Dictionary<string, object> data = Json.ParseObject(File.ReadAllText(path, Encoding.UTF8));
                return new SoundCloudTokens
                {
                    AccessToken = Json.GetString(data, "access_token") ?? "",
                    RefreshToken = Json.GetString(data, "refresh_token") ?? "",
                    ExpiresAt = Json.GetLong(data, "expires_at"),
                    Username = Json.GetString(data, "username") ?? ""
                };
            }
            catch
            {
                return new SoundCloudTokens();
            }
        }

        public static void Save(string path, SoundCloudTokens tokens)
        {
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);
                var data = new Dictionary<string, object>
                {
                    { "access_token", tokens.AccessToken ?? "" },
                    { "refresh_token", tokens.RefreshToken ?? "" },
                    { "expires_at", tokens.ExpiresAt },
                    { "username", tokens.Username ?? "" }
                };
                File.WriteAllText(path, Json.Serialize(data), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    /// <summary>Thin wrapper around BetterRadio.Api.Http for SoundCloud requests.</summary>
    internal static class SoundCloudApi
    {
        public static string Get(string url, string accessToken)
        {
            Dictionary<string, string> headers = AuthHeaders(accessToken);
            HttpResponse response = Http.Get(url, headers, 15000);
            if (!response.Ok)
                throw new Exception(response.Error ?? "HTTP request failed");
            if (!response.IsSuccess)
            {
                string body = response.Body ?? "";
                if (body.Length > 400) body = body.Substring(0, 400);
                throw new Exception("HTTP " + response.StatusCode + (body.Length > 0 ? " | " + body : ""));
            }
            return response.Body;
        }

        public static string PostForm(string url, Dictionary<string, string> fields)
        {
            HttpResponse response = Http.PostForm(url, fields, null, 15000);
            if (!response.Ok)
                throw new Exception(response.Error ?? "HTTP request failed");
            // OAuth errors are returned as JSON with 4xx status: let the caller parse the body.
            return response.Body;
        }

        public static Dictionary<string, string> AuthHeaders(string accessToken)
        {
            var headers = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(accessToken))
                headers["Authorization"] = "OAuth " + accessToken;
            return headers;
        }
    }
}
