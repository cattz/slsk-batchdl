using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Models;
using Enums;

namespace Extractors
{
    public class TidalExtractor : IExtractor
    {
        private Tidal? tidalClient;

        public static bool InputMatches(string input)
        {
            input = input.ToLower();
            return input == "tidal-likes" || input == "tidal-favorites" || input == "tidal-albums"
                || (input.IsInternetUrl() && input.Contains("tidal.com"));
        }

        public async Task<TrackLists> GetTracks(string input, int maxTracks, int offset, bool reverse, Config config)
        {
            var trackLists = new TrackLists();
            int max = reverse ? int.MaxValue : maxTracks;
            int off = reverse ? 0 : offset;

            tidalClient = new Tidal(config.tidalToken, config.tidalRefresh, config.tidalTokenPath,
                                    config.tidalClientId, config.tidalClientSecret);
            await tidalClient.Authorize();

            TrackListEntry? tle = null;

            if (input == "tidal-likes" || input == "tidal-favorites")
            {
                Logger.Info("Loading Tidal favorites..");
                var tracks = await tidalClient.GetFavoriteTracks(max, off);
                tle = new TrackListEntry(TrackType.Normal);
                tle.itemName = "Tidal Favorites";
                tle.enablesIndexByDefault = true;
                tle.list.Add(tracks);
            }
            else if (input == "tidal-albums")
            {
                Logger.Info("Loading Tidal favorite albums..");
                trackLists = await tidalClient.GetFavoriteAlbums(max, off);
            }
            else if (input.Contains("/album/"))
            {
                Logger.Info("Loading Tidal album..");
                var albumId = Tidal.ExtractId(input);
                (var source, var tracks) = await tidalClient.GetAlbum(albumId);
                tle = new TrackListEntry(TrackType.Album);
                tle.source = source;

                if (config.setAlbumMinTrackCount)
                    source.MinAlbumTrackCount = tracks.Count;

                if (config.setAlbumMaxTrackCount)
                    source.MaxAlbumTrackCount = tracks.Count;

                tle.list.Add(tracks);
            }
            else if (input.Contains("/playlist/"))
            {
                Logger.Info("Loading Tidal playlist..");
                var playlistId = Tidal.ExtractId(input);
                (var playlistName, var tracks) = await tidalClient.GetPlaylist(playlistId, max, off);
                tle = new TrackListEntry(TrackType.Normal);
                tle.itemName = playlistName;
                tle.enablesIndexByDefault = true;
                tle.list.Add(tracks);
            }
            else if (input.Contains("/track/"))
            {
                Logger.Info("Loading Tidal track..");
                var trackId = Tidal.ExtractId(input);
                var track = await tidalClient.GetTrack(trackId);
                tle = new TrackListEntry(TrackType.Normal);
                tle.list.Add(new List<Track> { track });
            }
            else if (input.Contains("/mix/"))
            {
                Logger.Info("Loading Tidal mix..");
                var mixId = Tidal.ExtractId(input);
                (var mixName, var tracks) = await tidalClient.GetMix(mixId, max, off);
                tle = new TrackListEntry(TrackType.Normal);
                tle.itemName = mixName;
                tle.enablesIndexByDefault = true;
                tle.list.Add(tracks);
            }
            else if (input.Contains("/artist/"))
            {
                Logger.Fatal("Error: Tidal artist download currently not supported.");
                Environment.Exit(1);
            }
            else
            {
                Logger.Fatal($"Error: Unrecognized Tidal URL format: {input}");
                Environment.Exit(1);
            }

            if (tle != null)
            {
                trackLists.AddEntry(tle);
            }

            if (reverse)
            {
                trackLists.Reverse();
                trackLists = TrackLists.FromFlattened(trackLists.Flattened(true, false).Skip(offset).Take(maxTracks));
            }

            return trackLists;
        }

        public async Task RemoveTrackFromSource(Track track)
        {
            try
            {
                if (tidalClient != null && track.URI.Length > 0)
                    await tidalClient.RemoveFromFavorites(track.URI);
            }
            catch (Exception e)
            {
                Logger.Error($"Error removing from source: {e}");
            }
        }
    }

    public class Tidal
    {
        private static readonly HttpClient _httpClient = new HttpClient();
        private const string API_BASE = "https://api.tidal.com/v1";
        private const string AUTH_BASE = "https://auth.tidal.com/v1/oauth2";
        // Default client credentials from tidalapi (https://github.com/tamland/python-tidal)
        private const string DEFAULT_CLIENT_ID = "fX2JxdmntZWK0ixT";
        private const string DEFAULT_CLIENT_SECRET = "1Nn9AfDAjxrgJFJbKNWLeAyKGVGmINuXPPLHVXAvxAg=";

        private readonly string _clientId;
        private readonly string _clientSecret;
        private string _accessToken;
        private string _refreshToken;
        private string _tokenPath;
        private string? _userId;
        private string _countryCode = "US";

        public Tidal(string accessToken = "", string refreshToken = "", string tokenPath = "",
                     string clientId = "", string clientSecret = "")
        {
            _accessToken = accessToken;
            _refreshToken = refreshToken;
            _tokenPath = tokenPath;
            _clientId = string.IsNullOrEmpty(clientId) ? DEFAULT_CLIENT_ID : clientId;
            _clientSecret = string.IsNullOrEmpty(clientSecret) ? DEFAULT_CLIENT_SECRET : clientSecret;

            if (string.IsNullOrEmpty(_tokenPath))
            {
                var configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "sldl");
                _tokenPath = Path.Combine(configDir, "tidal_token.json");
            }
        }

        public async Task Authorize()
        {
            Logger.Debug("Tidal: Authorizing...");

            // Try to load existing token
            if (await TryLoadToken())
            {
                if (await TryExistingToken())
                    return;
            }

            // Try refresh token
            if (!string.IsNullOrEmpty(_refreshToken))
            {
                if (await TryRefreshToken())
                    return;
            }

            // Device code flow
            await DeviceCodeLogin();
        }

        private async Task<bool> TryLoadToken()
        {
            try
            {
                if (File.Exists(_tokenPath))
                {
                    var json = await File.ReadAllTextAsync(_tokenPath);
                    var tokenData = JsonSerializer.Deserialize<TidalTokenData>(json);
                    if (tokenData != null)
                    {
                        _accessToken = tokenData.AccessToken ?? "";
                        _refreshToken = tokenData.RefreshToken ?? "";
                        _userId = tokenData.UserId;
                        _countryCode = tokenData.CountryCode ?? "US";
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"Tidal: Could not load token file: {ex.Message}");
            }
            return false;
        }

        private async Task SaveToken()
        {
            try
            {
                var dir = Path.GetDirectoryName(_tokenPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var tokenData = new TidalTokenData
                {
                    AccessToken = _accessToken,
                    RefreshToken = _refreshToken,
                    UserId = _userId,
                    CountryCode = _countryCode
                };
                var json = JsonSerializer.Serialize(tokenData, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(_tokenPath, json);
                Logger.Debug($"Tidal: Token saved to {_tokenPath}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Tidal: Could not save token: {ex.Message}");
            }
        }

        private async Task<bool> TryExistingToken()
        {
            if (string.IsNullOrEmpty(_accessToken))
                return false;

            try
            {
                Logger.Debug("Tidal: Testing existing token...");
                var session = await GetSession();
                _userId = session.UserId?.ToString();
                _countryCode = session.CountryCode ?? "US";
                Logger.Debug("Tidal: Existing token is valid");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Debug($"Tidal: Existing token invalid: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> TryRefreshToken()
        {
            if (string.IsNullOrEmpty(_refreshToken))
                return false;

            try
            {
                Logger.Info("Tidal: Refreshing access token...");

                var content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("grant_type", "refresh_token"),
                    new KeyValuePair<string, string>("refresh_token", _refreshToken),
                    new KeyValuePair<string, string>("client_id", _clientId),
                    new KeyValuePair<string, string>("client_secret", _clientSecret),
                });

                var response = await _httpClient.PostAsync($"{AUTH_BASE}/token", content);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync();
                var tokenResponse = JsonSerializer.Deserialize<TidalTokenResponse>(json);

                if (tokenResponse?.AccessToken != null)
                {
                    _accessToken = tokenResponse.AccessToken;
                    if (!string.IsNullOrEmpty(tokenResponse.RefreshToken))
                        _refreshToken = tokenResponse.RefreshToken;

                    var session = await GetSession();
                    _userId = session.UserId?.ToString();
                    _countryCode = session.CountryCode ?? "US";

                    await SaveToken();
                    Logger.Info("Tidal: Token refreshed successfully");
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"Tidal: Could not refresh token: {ex.Message}");
            }
            return false;
        }

        private async Task DeviceCodeLogin()
        {
            Logger.Info("Tidal: Starting device code login...");

            // Request device code
            var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("client_id", _clientId),
                new KeyValuePair<string, string>("scope", "r_usr w_usr w_sub"),
            });

            var response = await _httpClient.PostAsync($"{AUTH_BASE}/device_authorization", content);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                Logger.Debug($"Tidal: Device auth failed: {response.StatusCode} - {errorBody}");
                throw new Exception($"Failed to start Tidal device authorization: {response.StatusCode}");
            }

            var json = await response.Content.ReadAsStringAsync();
            var deviceCode = JsonSerializer.Deserialize<TidalDeviceCode>(json);

            if (deviceCode == null)
                throw new Exception("Failed to get device code");

            Console.WriteLine();
            Console.WriteLine($"Open this URL in your browser: {deviceCode.VerificationUriComplete}");
            Console.WriteLine($"Or go to {deviceCode.VerificationUri} and enter code: {deviceCode.UserCode}");
            Console.WriteLine();
            Console.WriteLine("Waiting for authentication...");

            // Poll for token
            var interval = deviceCode.Interval > 0 ? deviceCode.Interval : 5;
            var expiresAt = DateTime.UtcNow.AddSeconds(deviceCode.ExpiresIn > 0 ? deviceCode.ExpiresIn : 300);

            while (DateTime.UtcNow < expiresAt)
            {
                await Task.Delay(interval * 1000);

                try
                {
                    var tokenContent = new FormUrlEncodedContent(new[]
                    {
                        new KeyValuePair<string, string>("client_id", _clientId),
                        new KeyValuePair<string, string>("client_secret", _clientSecret),
                        new KeyValuePair<string, string>("device_code", deviceCode.DeviceCode ?? ""),
                        new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                        new KeyValuePair<string, string>("scope", "r_usr w_usr w_sub"),
                    });

                    var tokenResponse = await _httpClient.PostAsync($"{AUTH_BASE}/token", tokenContent);

                    if (tokenResponse.IsSuccessStatusCode)
                    {
                        var tokenJson = await tokenResponse.Content.ReadAsStringAsync();
                        var token = JsonSerializer.Deserialize<TidalTokenResponse>(tokenJson);

                        if (token?.AccessToken != null)
                        {
                            _accessToken = token.AccessToken;
                            _refreshToken = token.RefreshToken ?? "";

                            var session = await GetSession();
                            _userId = session.UserId?.ToString();
                            _countryCode = session.CountryCode ?? "US";

                            await SaveToken();

                            Console.WriteLine();
                            Console.WriteLine("Tidal authentication successful!");
                            Console.WriteLine($"tidal-token={_accessToken}");
                            Console.WriteLine();
                            Console.WriteLine($"tidal-refresh={_refreshToken}");
                            Console.WriteLine();
                            return;
                        }
                    }
                    else
                    {
                        var errorJson = await tokenResponse.Content.ReadAsStringAsync();
                        if (errorJson.Contains("authorization_pending"))
                            continue;
                        if (errorJson.Contains("expired_token"))
                            throw new Exception("Device code expired");
                    }
                }
                catch (HttpRequestException)
                {
                    // Continue polling
                }
            }

            throw new Exception("Tidal authentication timed out");
        }

        private async Task<TidalSession> GetSession()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{API_BASE}/sessions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

            var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<TidalSession>(json) ?? throw new Exception("Invalid session response");
        }

        private async Task<T> ApiGet<T>(string endpoint)
        {
            var url = $"{API_BASE}{endpoint}";
            if (!url.Contains("?"))
                url += $"?countryCode={_countryCode}";
            else
                url += $"&countryCode={_countryCode}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

            var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<T>(json) ?? throw new Exception($"Failed to deserialize response from {endpoint}");
        }

        public async Task<List<Track>> GetFavoriteTracks(int max = int.MaxValue, int offset = 0)
        {
            if (string.IsNullOrEmpty(_userId))
                throw new Exception("Not logged in");

            var tracks = new List<Track>();
            int limit = Math.Min(max, 100);
            int num = offset + 1;
            int totalItems = 0;

            while (tracks.Count < max)
            {
                var response = await ApiGet<TidalPagedResponse<TidalFavoriteTrack>>(
                    $"/users/{_userId}/favorites/tracks?limit={limit}&offset={offset}&order=DATE&orderDirection=DESC");

                if (totalItems == 0 && response.TotalNumberOfItems > 0)
                {
                    totalItems = response.TotalNumberOfItems;
                    Logger.Debug($"Tidal: Total favorite tracks reported by API: {totalItems}");
                }

                if (response.Items == null || response.Items.Count == 0)
                    break;

                Logger.Debug($"Tidal: Fetched {response.Items.Count} tracks (offset={offset}, total so far={tracks.Count + response.Items.Count})");

                foreach (var item in response.Items)
                {
                    if (item.Item != null)
                    {
                        var t = ParseTrack(item.Item);
                        t.ItemNumber = num++;
                        tracks.Add(t);
                    }

                    if (tracks.Count >= max)
                        break;
                }

                offset += response.Items.Count;

                // Stop if we've fetched all items or no more items returned
                if (offset >= totalItems || response.Items.Count == 0)
                    break;
            }

            Logger.Info($"Found {tracks.Count} favorite tracks on Tidal" + (totalItems > 0 ? $" (API reported {totalItems})" : ""));
            return tracks;
        }

        public async Task<TrackLists> GetFavoriteAlbums(int max = int.MaxValue, int offset = 0)
        {
            if (string.IsNullOrEmpty(_userId))
                throw new Exception("Not logged in");

            var trackLists = new TrackLists();
            int limit = Math.Min(max, 50);
            int num = offset + 1;

            while (trackLists.Count < max)
            {
                var response = await ApiGet<TidalPagedResponse<TidalFavoriteAlbum>>(
                    $"/users/{_userId}/favorites/albums?limit={limit}&offset={offset}");

                if (response.Items == null || response.Items.Count == 0)
                    break;

                foreach (var item in response.Items)
                {
                    if (item.Item != null)
                    {
                        var album = item.Item;
                        var artistName = album.Artists?.FirstOrDefault()?.Name ?? album.Artist?.Name ?? "";

                        var tle = new TrackListEntry(new Track
                        {
                            Album = album.Title ?? "",
                            Artist = artistName,
                            MinAlbumTrackCount = album.NumberOfTracks,
                            ItemNumber = num++,
                            Type = TrackType.Album,
                        });
                        tle.itemName = "Tidal Albums";
                        tle.enablesIndexByDefault = true;

                        trackLists.AddEntry(tle);
                    }

                    if (trackLists.Count >= max)
                        break;
                }

                if (response.Items.Count < limit)
                    break;

                offset += limit;
            }

            Logger.Info($"Found {trackLists.Count} favorite albums on Tidal");
            return trackLists;
        }

        public async Task<(string, List<Track>)> GetPlaylist(string playlistId, int max = int.MaxValue, int offset = 0)
        {
            var playlist = await ApiGet<TidalPlaylist>($"/playlists/{playlistId}");
            var tracks = new List<Track>();
            int limit = Math.Min(max, 100);
            int num = offset + 1;

            while (tracks.Count < max)
            {
                var response = await ApiGet<TidalPagedResponse<TidalPlaylistTrack>>(
                    $"/playlists/{playlistId}/tracks?limit={limit}&offset={offset}");

                if (response.Items == null || response.Items.Count == 0)
                    break;

                foreach (var item in response.Items)
                {
                    var t = ParseTrack(item);
                    t.ItemNumber = num++;
                    tracks.Add(t);

                    if (tracks.Count >= max)
                        break;
                }

                if (response.Items.Count < limit)
                    break;

                offset += limit;
            }

            return (playlist.Title ?? "Tidal Playlist", tracks);
        }

        public async Task<(Track, List<Track>)> GetAlbum(string albumId)
        {
            var album = await ApiGet<TidalAlbum>($"/albums/{albumId}");
            var artistName = album.Artists?.FirstOrDefault()?.Name ?? album.Artist?.Name ?? "";

            var source = new Track
            {
                Album = album.Title ?? "",
                Artist = artistName,
                Type = TrackType.Album,
            };

            var tracks = new List<Track>();
            var response = await ApiGet<TidalPagedResponse<TidalTrack>>($"/albums/{albumId}/tracks?limit=100");

            if (response.Items != null)
            {
                int num = 1;
                foreach (var item in response.Items)
                {
                    var t = ParseTrack(item);
                    t.Album = album.Title ?? "";
                    t.ItemNumber = num++;
                    tracks.Add(t);
                }
            }

            return (source, tracks);
        }

        public async Task<Track> GetTrack(string trackId)
        {
            var tidalTrack = await ApiGet<TidalTrack>($"/tracks/{trackId}");
            return ParseTrack(tidalTrack);
        }

        public async Task<(string, List<Track>)> GetMix(string mixId, int max = int.MaxValue, int offset = 0)
        {
            var mix = await ApiGet<TidalMix>($"/mixes/{mixId}/items?limit=100");
            var tracks = new List<Track>();
            int num = 1;

            if (mix.Items != null)
            {
                foreach (var item in mix.Items.Skip(offset).Take(max))
                {
                    if (item.Item != null)
                    {
                        var t = ParseTrack(item.Item);
                        t.ItemNumber = num++;
                        tracks.Add(t);
                    }
                }
            }

            return (mix.Title ?? "Tidal Mix", tracks);
        }

        public async Task RemoveFromFavorites(string trackId)
        {
            if (string.IsNullOrEmpty(_userId))
                return;

            var request = new HttpRequestMessage(HttpMethod.Delete,
                $"{API_BASE}/users/{_userId}/favorites/tracks/{trackId}?countryCode={_countryCode}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

            await _httpClient.SendAsync(request);
        }

        private static Track ParseTrack(TidalTrack tidalTrack)
        {
            var artistName = tidalTrack.Artists?.FirstOrDefault()?.Name ?? tidalTrack.Artist?.Name ?? "";
            var albumName = tidalTrack.Album?.Title ?? "";

            return new Track
            {
                Title = tidalTrack.Title ?? "",
                Artist = artistName,
                Album = albumName,
                Length = tidalTrack.Duration,
                URI = tidalTrack.Id?.ToString() ?? "",
            };
        }

        public static string ExtractId(string url)
        {
            var uri = new Uri(url);
            var segments = uri.Segments;
            return segments[^1].TrimEnd('/');
        }
    }

    // JSON models for Tidal API
    internal class TidalTokenData
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("user_id")]
        public string? UserId { get; set; }

        [JsonPropertyName("country_code")]
        public string? CountryCode { get; set; }
    }

    internal class TidalDeviceCode
    {
        [JsonPropertyName("deviceCode")]
        public string? DeviceCode { get; set; }

        [JsonPropertyName("userCode")]
        public string? UserCode { get; set; }

        [JsonPropertyName("verificationUri")]
        public string? VerificationUri { get; set; }

        [JsonPropertyName("verificationUriComplete")]
        public string? VerificationUriComplete { get; set; }

        [JsonPropertyName("expiresIn")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("interval")]
        public int Interval { get; set; }
    }

    internal class TidalTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }

    internal class TidalSession
    {
        [JsonPropertyName("userId")]
        public long? UserId { get; set; }

        [JsonPropertyName("countryCode")]
        public string? CountryCode { get; set; }
    }

    internal class TidalPagedResponse<T>
    {
        [JsonPropertyName("items")]
        public List<T>? Items { get; set; }

        [JsonPropertyName("totalNumberOfItems")]
        public int TotalNumberOfItems { get; set; }

        [JsonPropertyName("limit")]
        public int Limit { get; set; }

        [JsonPropertyName("offset")]
        public int Offset { get; set; }
    }

    internal class TidalArtist
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    internal class TidalAlbum
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("artist")]
        public TidalArtist? Artist { get; set; }

        [JsonPropertyName("artists")]
        public List<TidalArtist>? Artists { get; set; }

        [JsonPropertyName("numberOfTracks")]
        public int NumberOfTracks { get; set; }

        [JsonPropertyName("duration")]
        public int Duration { get; set; }
    }

    internal class TidalTrack
    {
        [JsonPropertyName("id")]
        public long? Id { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("artist")]
        public TidalArtist? Artist { get; set; }

        [JsonPropertyName("artists")]
        public List<TidalArtist>? Artists { get; set; }

        [JsonPropertyName("album")]
        public TidalAlbum? Album { get; set; }

        [JsonPropertyName("duration")]
        public int Duration { get; set; }
    }

    internal class TidalFavoriteTrack
    {
        [JsonPropertyName("item")]
        public TidalTrack? Item { get; set; }

        [JsonPropertyName("created")]
        public string? Created { get; set; }
    }

    internal class TidalFavoriteAlbum
    {
        [JsonPropertyName("item")]
        public TidalAlbum? Item { get; set; }

        [JsonPropertyName("created")]
        public string? Created { get; set; }
    }

    internal class TidalPlaylist
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("numberOfTracks")]
        public int NumberOfTracks { get; set; }
    }

    internal class TidalPlaylistTrack : TidalTrack
    {
    }

    internal class TidalMix
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("items")]
        public List<TidalMixItem>? Items { get; set; }
    }

    internal class TidalMixItem
    {
        [JsonPropertyName("item")]
        public TidalTrack? Item { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }
    }
}
