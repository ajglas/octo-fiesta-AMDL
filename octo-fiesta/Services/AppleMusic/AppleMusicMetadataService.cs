using System.Globalization;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Download;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.AppleMusic;

/// <summary>Apple Music catalog metadata read through the adjacent AMDL backend.</summary>
public sealed class AppleMusicMetadataService : IMusicMetadataService
{
    private const string Provider = "applemusic";
    private readonly HttpClient _client;
    private readonly AppleMusicSettings _settings;
    private readonly SubsonicSettings _subsonic;
    private readonly ILogger<AppleMusicMetadataService> _logger;
    private readonly ConcurrentDictionary<string, string> _albumIdsByNameAndArtist = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CatalogCacheEntry> _catalogCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<JsonElement?>>> _inFlightCatalogRequests = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _catalogRequestGate = new(1, 1);
    private readonly object _catalogCircuitLock = new();
    private DateTimeOffset _catalogPausedUntil = DateTimeOffset.MinValue;
    private int _catalogFailureStreak;
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CatalogFailureCacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CatalogInitialBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CatalogMaximumBackoff = TimeSpan.FromMinutes(5);
    private const int MaxCatalogCacheEntries = 512;

    private sealed record CatalogCacheEntry(JsonElement? Value, DateTimeOffset ExpiresAt);

    public AppleMusicMetadataService(
        IHttpClientFactory factory,
        IOptions<AppleMusicSettings> settings,
        IOptions<SubsonicSettings> subsonic,
        ILogger<AppleMusicMetadataService> logger)
    {
        _settings = settings.Value;
        _subsonic = subsonic.Value;
        _logger = logger;
        _client = factory.CreateClient();
        var baseUrl = _settings.DownloaderUrl.TrimEnd('/') + "/";
        _client.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
        _client.Timeout = TimeSpan.FromSeconds(20);
    }

    private string Storefront => string.IsNullOrWhiteSpace(_settings.Storefront)
        ? "us"
        : _settings.Storefront.Trim().ToLowerInvariant();

    private async Task<JsonElement?> GetAsync(string path)
    {
        if (_catalogCache.TryGetValue(path, out var cached))
        {
            if (cached.ExpiresAt > DateTimeOffset.UtcNow) return cached.Value;
            _catalogCache.TryRemove(new KeyValuePair<string, CatalogCacheEntry>(path, cached));
        }

        var request = _inFlightCatalogRequests.GetOrAdd(path,
            key => new Lazy<Task<JsonElement?>>(() => FetchCatalogAsync(key)));
        try
        {
            return await request.Value;
        }
        finally
        {
            _inFlightCatalogRequests.TryRemove(new KeyValuePair<string, Lazy<Task<JsonElement?>>>(path, request));
        }
    }

    private async Task<JsonElement?> FetchCatalogAsync(string path)
    {
        if (IsCatalogPaused()) return null;

        await _catalogRequestGate.WaitAsync();
        try
        {
            // A preceding request may have opened the circuit while this one waited.
            if (IsCatalogPaused()) return null;

            using var response = await _client.GetAsync(path);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("AMDL catalog request {Path} failed ({StatusCode})",
                    path.Split('?', 2)[0], (int)response.StatusCode);
                CacheCatalogResponse(path, null, CatalogFailureCacheDuration);
                if (IsCatalogThrottleOrUpstreamFailure(response.StatusCode)) OpenCatalogCircuit();
                return null;
            }

            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            var result = document.RootElement.Clone();
            CacheCatalogResponse(path, result, CatalogCacheDuration);
            CloseCatalogCircuit();
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "AMDL catalog request {Path} failed", path.Split('?', 2)[0]);
            CacheCatalogResponse(path, null, CatalogFailureCacheDuration);
            OpenCatalogCircuit();
            return null;
        }
        finally
        {
            _catalogRequestGate.Release();
        }
    }

    private bool IsCatalogPaused()
    {
        lock (_catalogCircuitLock)
            return _catalogPausedUntil > DateTimeOffset.UtcNow;
    }

    private void OpenCatalogCircuit()
    {
        lock (_catalogCircuitLock)
        {
            _catalogFailureStreak = Math.Min(_catalogFailureStreak + 1, 4);
            var seconds = Math.Min(CatalogInitialBackoff.TotalSeconds * Math.Pow(2, _catalogFailureStreak - 1), CatalogMaximumBackoff.TotalSeconds);
            _catalogPausedUntil = DateTimeOffset.UtcNow.AddSeconds(seconds);
            _logger.LogWarning("Pausing AMDL catalog requests for {DelaySeconds}s after an upstream catalog failure", (int)seconds);
        }
    }

    private void CloseCatalogCircuit()
    {
        lock (_catalogCircuitLock)
        {
            _catalogFailureStreak = 0;
            _catalogPausedUntil = DateTimeOffset.MinValue;
        }
    }

    private static bool IsCatalogThrottleOrUpstreamFailure(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private void CacheCatalogResponse(string path, JsonElement? value, TimeSpan duration)
    {
        _catalogCache[path] = new CatalogCacheEntry(value, DateTimeOffset.UtcNow.Add(duration));
        if (_catalogCache.Count <= MaxCatalogCacheEntries) return;

        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _catalogCache)
        {
            if (entry.Value.ExpiresAt <= now)
                _catalogCache.TryRemove(entry);
        }
        foreach (var entry in _catalogCache.Take(Math.Max(0, _catalogCache.Count - MaxCatalogCacheEntries)))
            _catalogCache.TryRemove(entry);
    }

    private async Task<JsonElement?> LookupAsync(string type, string id)
    {
        var url = $"https://music.apple.com/{Uri.EscapeDataString(Storefront)}/{type}/{Uri.EscapeDataString(id)}";
        try
        {
            using var response = await _client.PostAsJsonAsync("lookup", new { url });
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("AMDL catalog lookup failed ({StatusCode})", (int)response.StatusCode);
                return null;
            }

            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "AMDL catalog lookup failed for {Type}", type);
            return null;
        }
    }

    private async Task<JsonElement?> SearchAsync(string term, string types, int limit)
    {
        if (string.IsNullOrWhiteSpace(term)) return null;
        var path = $"search?term={Uri.EscapeDataString(term)}&types={Uri.EscapeDataString(types)}" +
                   $"&storefront={Uri.EscapeDataString(Storefront)}&limit={Math.Clamp(limit, 1, 50)}";
        return await GetAsync(path);
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value
            : default;

    private static string? String(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int? Integer(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : null;
    }

    private static bool? Explicit(JsonElement element)
    {
        var rating = String(element, "content_rating");
        return rating?.ToLowerInvariant() switch
        {
            "explicit" => true,
            "clean" => false,
            _ => null
        };
    }

    private bool Allowed(bool? explicitContent) => _subsonic.ExplicitFilter switch
    {
        ExplicitFilter.ExplicitOnly => explicitContent != false,
        ExplicitFilter.CleanOnly => explicitContent != true,
        _ => true
    };

    private static int? Year(string? releaseDate) =>
        DateTime.TryParse(releaseDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.Year
            : null;

    private static string? Artwork(JsonElement element, int size)
    {
        var url = String(element, "artwork_url");
        if (url is null) return null;
        url = url.Replace("{w}x{h}", $"{size}x{size}", StringComparison.OrdinalIgnoreCase)
            .Replace("{f}", "jpg", StringComparison.OrdinalIgnoreCase);
        return Regex.Replace(url, @"/\d+x\d+bb\.", $"/{size}x{size}bb.", RegexOptions.IgnoreCase);
    }

    private static string? ArtistIdFromUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var lastPart = uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault();
        return lastPart is not null && lastPart.All(char.IsDigit) ? $"ext-{Provider}-artist-{lastPart}" : null;
    }

    private static JsonElement Items(JsonElement response, string group)
    {
        var groupValue = Property(response, group);
        return Property(groupValue, "items");
    }

    private static string? AlbumIdFromResource(JsonElement element)
    {
        var resource = Property(element, "resource");
        return string.Equals(String(resource, "kind"), "album", StringComparison.OrdinalIgnoreCase)
            ? String(resource, "id")
            : null;
    }

    private static string AlbumLookupKey(string album, string artist) =>
        $"{album.Trim().ToUpperInvariant()}\n{artist.Trim().ToUpperInvariant()}";

    private async Task<string?> ResolveAlbumIdAsync(string? albumName, string? artistName)
    {
        if (string.IsNullOrWhiteSpace(albumName)) return null;
        var artist = artistName?.Trim() ?? string.Empty;
        var key = AlbumLookupKey(albumName, artist);
        if (_albumIdsByNameAndArtist.TryGetValue(key, out var cachedId)) return cachedId;

        var term = string.IsNullOrEmpty(artist) ? albumName : $"{albumName} {artist}";
        var response = await SearchAsync(term, "albums", 50);
        if (response is not { } root) return null;
        var items = Items(root, "albums");
        if (items.ValueKind != JsonValueKind.Array) return null;

        var candidates = items.EnumerateArray().Select(ParseSearchAlbum).ToList();
        var exactTitle = candidates.Where(album => string.Equals(album.Title.Trim(), albumName.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var match = !string.IsNullOrEmpty(artist)
            ? exactTitle.FirstOrDefault(album => string.Equals(album.Artist.Trim(), artist, StringComparison.OrdinalIgnoreCase))
            : null;
        match ??= exactTitle.Count == 1 ? exactTitle[0] : null;
        if (string.IsNullOrWhiteSpace(match?.ExternalId)) return null;

        _albumIdsByNameAndArtist[key] = match.ExternalId;
        return match.ExternalId;
    }

    private static void AttachAlbumIds(IEnumerable<Song> songs, IReadOnlyList<Album> albums)
    {
        foreach (var song in songs)
        {
            var exactTitle = albums.Where(album => string.Equals(album.Title.Trim(), song.Album.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            var match = exactTitle.FirstOrDefault(album => string.Equals(album.Artist.Trim(), song.Artist.Trim(), StringComparison.OrdinalIgnoreCase));
            match ??= exactTitle.Count == 1 ? exactTitle[0] : null;
            if (match is not null) song.AlbumId = match.Id;
        }
    }

    private static Song ParseSong(JsonElement element, string? albumId = null, string? albumName = null,
        string? albumArtist = null, int? track = null, int? disc = null, int? totalTracks = null,
        JsonElement? albumArtwork = null)
    {
        var id = String(element, "id") ?? string.Empty;
        var artist = String(element, "artist_name") ?? albumArtist ?? "Unknown Artist";
        var cover = Artwork(element, 600) ?? (albumArtwork is { } artwork ? Artwork(artwork, 600) : null);
        var coverLarge = Artwork(element, 1200) ?? (albumArtwork is { } largeArtwork ? Artwork(largeArtwork, 1200) : null);
        return new Song
        {
            Title = String(element, "name") ?? String(element, "title") ?? "Unknown",
            Artist = artist,
            ArtistId = ArtistIdFromUrl(String(element, "artist_url")),
            Album = String(element, "album_name") ?? albumName ?? "Unknown Album",
            AlbumId = albumId is null ? null : $"ext-{Provider}-album-{albumId}",
            Duration = Integer(element, "duration_ms") is int milliseconds ? milliseconds / 1000 : null,
            Track = track,
            DiscNumber = disc,
            TotalTracks = totalTracks,
            Year = Year(String(element, "release_date")),
            ReleaseDate = String(element, "release_date"),
            Genre = String(element, "genre"),
            IsExplicit = Explicit(element),
            CoverArtUrl = cover,
            CoverArtUrlLarge = coverLarge,
            ExternalProvider = Provider,
            ExternalId = id,
            IsLocal = false
        };
    }

    private static Album ParseSearchAlbum(JsonElement element)
    {
        var id = String(element, "id") ?? string.Empty;
        return new Album
        {
            Id = $"ext-{Provider}-album-{id}",
            ExternalProvider = Provider,
            ExternalId = id,
            Title = String(element, "name") ?? "Unknown Album",
            Artist = String(element, "artist_name") ?? "Unknown Artist",
            ArtistId = ArtistIdFromUrl(String(element, "artist_url")),
            SongCount = Integer(element, "track_count"),
            Year = Year(String(element, "release_date")),
            IsExplicit = Explicit(element),
            CoverArtUrl = Artwork(element, 600),
            CoverArtUrlLarge = Artwork(element, 1200),
            Genre = String(element, "genre"),
            IsLocal = false
        };
    }

    private static Artist ParseArtist(JsonElement element)
    {
        var id = String(element, "id") ?? string.Empty;
        return new Artist
        {
            Id = $"ext-{Provider}-artist-{id}",
            ExternalProvider = Provider,
            ExternalId = id,
            Name = String(element, "name") ?? String(element, "title") ?? "Unknown Artist",
            ImageUrl = Artwork(element, 600),
            IsLocal = false
        };
    }

    private static Album ParseAlbumDetails(JsonElement element)
    {
        var id = String(element, "id") ?? string.Empty;
        var artist = String(element, "artist_name") ?? "Unknown Artist";
        var tracks = Property(element, "tracks");
        var album = new Album
        {
            Id = $"ext-{Provider}-album-{id}",
            ExternalProvider = Provider,
            ExternalId = id,
            Title = String(element, "title") ?? "Unknown Album",
            Artist = artist,
            ArtistId = ArtistIdFromUrl(String(element, "artist_url")),
            SongCount = Integer(element, "track_count"),
            Year = Year(String(element, "release_date")),
            IsExplicit = Explicit(element),
            CoverArtUrl = Artwork(element, 600),
            CoverArtUrlLarge = Artwork(element, 1200),
            Genre = String(element, "genre"),
            IsLocal = false
        };

        if (tracks.ValueKind == JsonValueKind.Array)
        {
            album.Songs = tracks.EnumerateArray()
                .Select(track => ParseSong(track, id, album.Title, artist,
                    Integer(track, "track_number"), Integer(track, "disc_number"), album.SongCount, element))
                .ToList();
        }
        return album;
    }

    private static ExternalPlaylist ParsePlaylist(JsonElement element)
    {
        var id = String(element, "id") ?? string.Empty;
        return new ExternalPlaylist
        {
            Id = $"pl-{Provider}-{id}",
            Name = String(element, "title") ?? String(element, "name") ?? "Unknown Playlist",
            CuratorName = String(element, "artist_name"),
            Provider = Provider,
            ExternalId = id,
            TrackCount = Integer(element, "track_count") ?? 0,
            CoverUrl = Artwork(element, 600)
        };
    }

    public async Task<List<Song>> SearchSongsAsync(string query, int limit = 20)
    {
        // The AMDL song hit includes the album title, but not its catalog ID.
        // Include album hits in the same request so Album mode can identify the
        // release and queue the remaining tracks without another search.
        var response = await SearchAsync(query, "songs,albums", Math.Clamp(limit, 1, 50));
        var items = response is { } root ? Items(root, "songs") : default;
        var songs = items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(item => ParseSong(item)).Where(song => Allowed(song.IsExplicit)).ToList()
            : new List<Song>();
        if (response is { } searchRoot)
        {
            var albumItems = Items(searchRoot, "albums");
            if (albumItems.ValueKind == JsonValueKind.Array)
                AttachAlbumIds(songs, albumItems.EnumerateArray().Select(ParseSearchAlbum).ToList());
        }
        return songs;
    }

    public async Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20)
    {
        var response = await SearchAsync(query, "albums", limit);
        var items = response is { } root ? Items(root, "albums") : default;
        return items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(ParseSearchAlbum).Where(album => Allowed(album.IsExplicit)).ToList()
            : new List<Album>();
    }

    public async Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20)
    {
        var response = await SearchAsync(query, "artists", limit);
        var items = response is { } root ? Items(root, "artists") : default;
        return items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(ParseArtist).ToList()
            : new List<Artist>();
    }

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20)
    {
        var response = await SearchAsync(query, "songs,albums,artists", Math.Max(songLimit, Math.Max(albumLimit, artistLimit)));
        if (response is not { } root) return new SearchResult();

        var songs = Items(root, "songs");
        var albums = Items(root, "albums");
        var artists = Items(root, "artists");
        var mappedAlbums = albums.ValueKind == JsonValueKind.Array
            ? albums.EnumerateArray().Take(Math.Clamp(albumLimit, 1, 50)).Select(ParseSearchAlbum).Where(album => Allowed(album.IsExplicit)).ToList()
            : new List<Album>();
        var mappedSongs = songs.ValueKind == JsonValueKind.Array
            ? songs.EnumerateArray().Take(Math.Clamp(songLimit, 1, 50)).Select(item => ParseSong(item)).Where(song => Allowed(song.IsExplicit)).ToList()
            : new List<Song>();
        AttachAlbumIds(mappedSongs, mappedAlbums);
        return new SearchResult
        {
            Songs = mappedSongs,
            Albums = mappedAlbums,
            Artists = artists.ValueKind == JsonValueKind.Array
                ? artists.EnumerateArray().Take(Math.Clamp(artistLimit, 1, 50)).Select(ParseArtist).ToList()
                : new List<Artist>()
        };
    }

    public async Task<Song?> GetSongAsync(string externalProvider, string externalId)
    {
        if (!externalProvider.Equals(Provider, StringComparison.OrdinalIgnoreCase)) return null;
        var response = await LookupAsync("song", externalId);
        if (response is not { } root || !string.Equals(String(root, "type"), "song", StringComparison.OrdinalIgnoreCase)) return null;
        var albumId = AlbumIdFromResource(root) ?? await ResolveAlbumIdAsync(String(root, "album_name"), String(root, "artist_name"));
        var song = ParseSong(root, albumId);
        return Allowed(song.IsExplicit) ? song : null;
    }

    public async Task<Album?> GetAlbumAsync(string externalProvider, string externalId)
    {
        if (!externalProvider.Equals(Provider, StringComparison.OrdinalIgnoreCase)) return null;
        var response = await GetAsync($"albums/{Uri.EscapeDataString(externalId)}?storefront={Uri.EscapeDataString(Storefront)}");
        if (response is not { } root) return null;
        var album = ParseAlbumDetails(root);
        album.Songs = album.Songs.Where(song => Allowed(song.IsExplicit)).ToList();
        return album;
    }

    public async Task<Artist?> GetArtistAsync(string externalProvider, string externalId)
    {
        if (!externalProvider.Equals(Provider, StringComparison.OrdinalIgnoreCase)) return null;
        var response = await GetAsync($"artists/{Uri.EscapeDataString(externalId)}/albums?storefront={Uri.EscapeDataString(Storefront)}&limit=1");
        return response is { } root && Property(root, "artist").ValueKind == JsonValueKind.Object
            ? ParseArtist(Property(root, "artist"))
            : null;
    }

    public async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId)
    {
        if (!externalProvider.Equals(Provider, StringComparison.OrdinalIgnoreCase)) return new List<Album>();
        var albums = new List<Album>();
        var offset = 0;
        while (true)
        {
            var response = await GetAsync($"artists/{Uri.EscapeDataString(externalId)}/albums?storefront={Uri.EscapeDataString(Storefront)}&limit=100&offset={offset}");
            if (response is not { } root) break;
            var group = Property(root, "albums");
            var items = Property(group, "items");
            if (items.ValueKind == JsonValueKind.Array)
                albums.AddRange(items.EnumerateArray().Select(ParseSearchAlbum).Where(album => Allowed(album.IsExplicit)));
            var next = Integer(group, "next_offset");
            if (next is null || next <= offset) break;
            offset = next.Value;
        }
        return albums;
    }

    public async Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20)
    {
        var response = await SearchAsync(query, "playlists", limit);
        var items = response is { } root ? Items(root, "playlists") : default;
        return items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(ParsePlaylist).ToList()
            : new List<ExternalPlaylist>();
    }

    public async Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
    {
        if (!externalProvider.Equals(Provider, StringComparison.OrdinalIgnoreCase)) return null;
        var response = await GetAsync($"playlists/{Uri.EscapeDataString(externalId)}?storefront={Uri.EscapeDataString(Storefront)}");
        return response is { } root ? ParsePlaylist(root) : null;
    }

    public async Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
    {
        if (!externalProvider.Equals(Provider, StringComparison.OrdinalIgnoreCase)) return new List<Song>();
        var response = await GetAsync($"playlists/{Uri.EscapeDataString(externalId)}?storefront={Uri.EscapeDataString(Storefront)}");
        if (response is not { } root) return new List<Song>();
        var albumName = String(root, "title") ?? "Unknown Playlist";
        var curator = String(root, "artist_name");
        var tracks = Property(root, "tracks");
        return tracks.ValueKind == JsonValueKind.Array
            ? tracks.EnumerateArray()
                .Select(track => ParseSong(track, albumName: albumName, albumArtist: curator,
                    track: Integer(track, "track_number"), disc: Integer(track, "disc_number"),
                    totalTracks: Integer(root, "track_count"), albumArtwork: root))
                .Where(song => Allowed(song.IsExplicit)).ToList()
            : new List<Song>();
    }

    public Task<Album?> GetAlbumByBarcodeAsync(string barcode) => Task.FromResult<Album?>(null);
}
