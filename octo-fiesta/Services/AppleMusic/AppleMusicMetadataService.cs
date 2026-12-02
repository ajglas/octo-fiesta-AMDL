using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Download;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.AppleMusic;

/// <summary>Metadata from Apple's public iTunes Search and Lookup endpoints.</summary>
public sealed class AppleMusicMetadataService : IMusicMetadataService
{
    private readonly HttpClient _client;
    private readonly AppleMusicSettings _settings;
    private readonly SubsonicSettings _subsonic;
    private readonly ILogger<AppleMusicMetadataService> _logger;
    private const string Provider = "applemusic";
    private const string SearchEndpoint = "search";
    private const string LookupEndpoint = "lookup";

    public AppleMusicMetadataService(IHttpClientFactory factory, IOptions<AppleMusicSettings> settings,
        IOptions<SubsonicSettings> subsonic, ILogger<AppleMusicMetadataService> logger)
    {
        _client=factory.CreateClient(); _settings=settings.Value; _subsonic=subsonic.Value; _logger=logger;
        _client.BaseAddress=new Uri("https://itunes.apple.com/");
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("OctoFiesta-AppleMusic/1.0");
        _client.Timeout=TimeSpan.FromSeconds(15);
    }

    private string Country => Uri.EscapeDataString(string.IsNullOrWhiteSpace(_settings.Storefront)?"us":_settings.Storefront.ToLowerInvariant());
    private async Task<List<JsonElement>> RequestResultsAsync(string path)
    {
        using var response=await _client.GetAsync(path);
        if(!response.IsSuccessStatusCode)
        {
            if(response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
                _logger.LogWarning("Apple's public iTunes endpoint throttled or blocked a request ({StatusCode})",(int)response.StatusCode);
            return new();
        }
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("results",out var results)&&results.ValueKind==JsonValueKind.Array
            ? results.EnumerateArray().Select(x=>x.Clone()).ToList() : new();
    }
    private async Task<List<JsonElement>> SearchAsync(string term,string entity,int limit)
    {
        try { return await RequestResultsAsync($"{SearchEndpoint}?term={Uri.EscapeDataString(term)}&entity={entity}&limit={Math.Clamp(limit,1,200)}&country={Country}"); }
        catch(Exception ex){_logger.LogWarning(ex,"iTunes catalog search failed for {Entity}",entity);return new();}
    }
    private async Task<List<JsonElement>> LookupAsync(string id,string? entity=null)
    {
        try { var suffix=entity is null?"":$"&entity={entity}"; return await RequestResultsAsync($"{LookupEndpoint}?id={Uri.EscapeDataString(id)}{suffix}&country={Country}"); }
        catch(Exception ex){_logger.LogWarning(ex,"iTunes lookup failed for {Id}",id);return new();}
    }
    private static string? Str(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(name,out var p)&&p.ValueKind==JsonValueKind.String?p.GetString():null;
    private static int? Int(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(name,out var p)&&p.TryGetInt32(out var value)?value:null;
    private static string? Art(JsonElement e,string field,int size)
    {
        var url=Str(e,field); return url is null?null:Regex.Replace(url,@"/\d+x\d+bb\.",$"/{size}x{size}bb.",RegexOptions.IgnoreCase);
    }
    private static bool? Explicit(JsonElement e,string field)=>Str(e,field) is string rating?rating.Equals("explicit",StringComparison.OrdinalIgnoreCase):null;
    private bool Allowed(bool? explicitContent)=>_subsonic.ExplicitFilter switch
    {ExplicitFilter.ExplicitOnly=>explicitContent!=false,ExplicitFilter.CleanOnly=>explicitContent!=true,_=>true};
    private static int? Year(JsonElement e)=>DateTime.TryParse(Str(e,"releaseDate"),CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var date)?date.Year:null;

    private static Song ParseSong(JsonElement e)
    {
        var trackId=Int(e,"trackId")?.ToString(CultureInfo.InvariantCulture);
        var artistId=Int(e,"artistId")?.ToString(CultureInfo.InvariantCulture);
        var collectionId=Int(e,"collectionId")?.ToString(CultureInfo.InvariantCulture);
        return new Song { Title=Str(e,"trackName")??Str(e,"trackCensoredName")??"Unknown", Artist=Str(e,"artistName")??"Unknown Artist",
            ArtistId=artistId is null?null:$"ext-{Provider}-artist-{artistId}", Album=Str(e,"collectionName")??"Unknown Album",
            AlbumId=collectionId is null?null:$"ext-{Provider}-album-{collectionId}", Duration=Int(e,"trackTimeMillis") is int ms?ms/1000:null,
            Track=Int(e,"trackNumber"),DiscNumber=Int(e,"discNumber"),TotalTracks=Int(e,"trackCount"),Year=Year(e),ReleaseDate=Str(e,"releaseDate"),
            Genre=Str(e,"primaryGenreName"),Isrc=Str(e,"isrc"),IsExplicit=Explicit(e,"trackExplicitness"),
            CoverArtUrl=Art(e,"artworkUrl100",600),CoverArtUrlLarge=Art(e,"artworkUrl100",1200),
            ExternalProvider=Provider,ExternalId=trackId,IsLocal=false };
    }
    private static Album ParseAlbum(JsonElement e)
    {
        var id=Int(e,"collectionId")?.ToString(CultureInfo.InvariantCulture);
        return new Album { Id=id is null?string.Empty:$"ext-{Provider}-album-{id}",ExternalProvider=Provider,ExternalId=id,
            Title=Str(e,"collectionName")??Str(e,"collectionCensoredName")??"Unknown",Artist=Str(e,"artistName")??"Unknown Artist",
            ArtistId=Int(e,"artistId") is int artistId?$"ext-{Provider}-artist-{artistId}":null,
            SongCount=Int(e,"trackCount"),Year=Year(e),IsExplicit=Explicit(e,"collectionExplicitness"),
            CoverArtUrl=Art(e,"artworkUrl100",600),CoverArtUrlLarge=Art(e,"artworkUrl100",1200),Genre=Str(e,"primaryGenreName"),IsLocal=false };
    }
    private static Artist ParseArtist(JsonElement e)
    {
        var id=Int(e,"artistId")?.ToString(CultureInfo.InvariantCulture);
        return new Artist { Id=id is null?string.Empty:$"ext-{Provider}-artist-{id}",ExternalProvider=Provider,ExternalId=id,
            Name=Str(e,"artistName")??"Unknown Artist",IsLocal=false };
    }

    public async Task<List<Song>> SearchSongsAsync(string query,int limit=20)=>
        (await SearchAsync(query,"song",limit)).Where(x=>Str(x,"wrapperType")=="track").Select(ParseSong).Where(x=>Allowed(x.IsExplicit)).ToList();
    public async Task<List<Album>> SearchAlbumsAsync(string query,int limit=20)=>
        (await SearchAsync(query,"album",limit)).Where(x=>Str(x,"wrapperType")=="collection").Select(ParseAlbum).Where(x=>Allowed(x.IsExplicit)).ToList();
    public async Task<List<Artist>> SearchArtistsAsync(string query,int limit=20)=>
        (await SearchAsync(query,"musicArtist",limit)).Where(x=>Str(x,"wrapperType")=="artist").Select(ParseArtist).ToList();
    public async Task<SearchResult> SearchAllAsync(string query,int songLimit=20,int albumLimit=20,int artistLimit=20)
    { var songs=SearchSongsAsync(query,songLimit);var albums=SearchAlbumsAsync(query,albumLimit);var artists=SearchArtistsAsync(query,artistLimit);await Task.WhenAll(songs,albums,artists);return new(){Songs=await songs,Albums=await albums,Artists=await artists}; }

    public async Task<Song?> GetSongAsync(string externalProvider,string externalId)
    { if(!externalProvider.Equals(Provider,StringComparison.OrdinalIgnoreCase))return null;var results=await LookupAsync(externalId);var track=results.FirstOrDefault(x=>Str(x,"wrapperType")=="track");return track.ValueKind==JsonValueKind.Object?ParseSong(track):null; }
    public async Task<Album?> GetAlbumAsync(string externalProvider,string externalId)
    {
        if(!externalProvider.Equals(Provider,StringComparison.OrdinalIgnoreCase))return null;
        var results=await LookupAsync(externalId,"song");var record=results.FirstOrDefault(x=>Str(x,"wrapperType")=="collection");
        if(record.ValueKind!=JsonValueKind.Object)return null;
        var album=ParseAlbum(record);album.Songs=results.Where(x=>Str(x,"wrapperType")=="track").Select(ParseSong).Where(x=>Allowed(x.IsExplicit)).ToList();return album;
    }
    public async Task<Artist?> GetArtistAsync(string externalProvider,string externalId)
    { if(!externalProvider.Equals(Provider,StringComparison.OrdinalIgnoreCase))return null;var results=await LookupAsync(externalId);var item=results.FirstOrDefault(x=>Str(x,"wrapperType")=="artist");return item.ValueKind==JsonValueKind.Object?ParseArtist(item):null; }
    public async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider,string externalId)
    { if(!externalProvider.Equals(Provider,StringComparison.OrdinalIgnoreCase))return new();return (await LookupAsync(externalId,"album")).Where(x=>Str(x,"wrapperType")=="collection").Select(ParseAlbum).Where(x=>Allowed(x.IsExplicit)).ToList(); }
    public Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query,int limit=20)=>Task.FromResult(new List<ExternalPlaylist>());
    public Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider,string externalId)=>Task.FromResult<ExternalPlaylist?>(null);
    public Task<List<Song>> GetPlaylistTracksAsync(string externalProvider,string externalId)=>Task.FromResult(new List<Song>());
}
