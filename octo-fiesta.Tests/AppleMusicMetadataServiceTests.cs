using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.AppleMusic;

namespace octo_fiesta.Tests;

public class AppleMusicMetadataServiceTests
{
    [Fact]
    public void BuildTrackUrl_UsesAlbumTrackLinkForAMDL()
    {
        var url=AppleMusicDownloadService.BuildTrackUrl("us","1547349852","ext-applemusic-album-1463409338","The Album");
        Assert.Equal("https://music.apple.com/us/album/The%20Album/1463409338?i=1547349852",url);
    }

    [Fact]
    public void BuildTrackUrl_FallsBackToStandaloneSongWithoutAlbumId()
    {
        var url=AppleMusicDownloadService.BuildTrackUrl("us","1547349852",null,null);
        Assert.Equal("https://music.apple.com/us/song/1547349852",url);
    }

    [Fact]
    public void FindCompletedTrackPath_FindsRequestedDoneMainFile()
    {
        using var json=JsonDocument.Parse("""[{"song_id":"123","files":[{"slot":"main","audio_state":"done","path":"/app/data/downloads/track.m4a"}]}]""");
        Assert.Equal("/app/data/downloads/track.m4a",AppleMusicDownloadService.FindCompletedTrackPath(json.RootElement,"123"));
    }

    [Fact]
    public void FindCompletedTrackPath_IgnoresPendingFilesAndOtherTracks()
    {
        using var json=JsonDocument.Parse("""
        [
          {"song_id":"123","files":[{"slot":"main","audio_state":"running","path":"/pending.m4a"}]},
          {"song_id":"456","files":[{"slot":"main","audio_state":"done","path":"/other.m4a"}]}
        ]
        """);
        Assert.Null(AppleMusicDownloadService.FindCompletedTrackPath(json.RootElement,"123"));
    }

    [Fact]
    public void FirstSubmitResult_ReadsDuplicateActiveResultFromAmDlErrorDetails()
    {
        using var json=JsonDocument.Parse("""{"error":{"code":"no_urls_accepted","message":"no URL was accepted","details":{"accepted":0,"rejected":1,"results":[{"status":"duplicate_active","existing_job_id":"job_123"}]}}}""");
        var result=AppleMusicDownloadService.FirstSubmitResult(json.RootElement);
        Assert.Equal("duplicate_active",result.GetProperty("status").GetString());
        Assert.Equal("job_123",result.GetProperty("existing_job_id").GetString());
    }

    [Fact]
    public async Task SearchSongs_MapsAmDLSearchResults()
    {
        var handler=new StubHandler(_=>Json("""{"term":"a song","storefront":"us","songs":{"items":[{"id":"123","type":"song","name":"Song","url":"https://music.apple.com/us/song/123","artist_name":"Artist","album_name":"Album","duration_ms":185000,"release_date":"2024-01-03","content_rating":"clean","artwork_url":"https://img/{w}x{h}bb.jpg"}]}}"""));
        var service=Create(handler);
        var songs=await service.SearchSongsAsync("a song");
        Assert.Single(songs);
        Assert.Equal("Song",songs[0].Title);
        Assert.Equal("applemusic",songs[0].ExternalProvider);
        Assert.Equal("123",songs[0].ExternalId);
        Assert.Equal(185,songs[0].Duration);
        Assert.Equal("https://img/600x600bb.jpg",songs[0].CoverArtUrl);
        Assert.Null(handler.Authorization);
        Assert.StartsWith("http://amdl.test/api/v1/search?",handler.RequestUri);
        Assert.Contains("term=a%20song",handler.RequestUri);
    }

    [Fact]
    public async Task SearchSongs_CleanOnlyFiltersExplicitTracks()
    {
        var handler=new StubHandler(_=>Json("""{"term":"x","storefront":"us","songs":{"items":[{"id":"1","type":"song","name":"Explicit","artist_name":"A","album_name":"B","content_rating":"explicit"},{"id":"2","type":"song","name":"Clean","artist_name":"A","album_name":"B","content_rating":"clean"}]}}"""));
        var service=Create(handler,ExplicitFilter.CleanOnly);
        var songs=await service.SearchSongsAsync("x");
        Assert.Single(songs);
        Assert.Equal("2",songs[0].ExternalId);
    }

    [Fact]
    public async Task SearchSongs_CachesRepeatedAmDlFailuresBriefly()
    {
        var handler=new StubHandler(_=>new HttpResponseMessage(HttpStatusCode.BadGateway));
        var service=Create(handler);

        Assert.Empty(await service.SearchSongsAsync("same query"));
        Assert.Empty(await service.SearchSongsAsync("same query"));

        Assert.Equal(2,handler.RequestCount);
    }

    [Fact]
    public async Task SearchSongs_PausesDifferentCatalogRequestsAfterUpstreamFailure()
    {
        var handler=new StubHandler(_=>new HttpResponseMessage(HttpStatusCode.BadGateway));
        var service=Create(handler);

        Assert.Empty(await service.SearchSongsAsync("first query"));
        Assert.Empty(await service.SearchSongsAsync("different query"));

        Assert.Equal(3,handler.RequestCount);
        Assert.Single(handler.RequestUris,uri=>uri?.StartsWith("http://amdl.test/",StringComparison.Ordinal)==true);
    }

    [Fact]
    public async Task SearchSongs_FallsBackToItunesAndMapsTrackAndAlbumIds()
    {
        var handler=new StubHandler(request => request.RequestUri?.Host == "itunes.apple.com"
            ? Json("""{"resultCount":1,"results":[{"wrapperType":"track","kind":"song","artistId":34,"collectionId":77,"trackId":99,"artistName":"Fallback Artist","collectionName":"Fallback Album","trackName":"Fallback Song","trackTimeMillis":185000,"releaseDate":"2024-01-03T00:00:00Z","trackExplicitness":"notExplicit","artworkUrl100":"https://img/100x100bb.jpg"}]}""")
            : new HttpResponseMessage(HttpStatusCode.BadGateway));
        var service=Create(handler);

        var songs=await service.SearchSongsAsync("fallback song");

        Assert.Single(songs);
        Assert.Equal("Fallback Song",songs[0].Title);
        Assert.Equal("99",songs[0].ExternalId);
        Assert.Equal("ext-applemusic-album-77",songs[0].AlbumId);
        Assert.Equal("ext-applemusic-artist-34",songs[0].ArtistId);
        Assert.Contains(handler.RequestUris,uri=>uri?.StartsWith("https://itunes.apple.com/search?",StringComparison.Ordinal)==true);
    }

    [Fact]
    public async Task GetAlbum_FallsBackToItunesLookupAndMapsTracks()
    {
        var handler=new StubHandler(request => request.RequestUri?.Host == "itunes.apple.com"
            ? Json("""{"resultCount":2,"results":[{"wrapperType":"collection","collectionId":77,"collectionName":"Fallback Album","artistId":34,"artistName":"Fallback Artist","trackCount":1,"releaseDate":"2024-01-03T00:00:00Z","collectionExplicitness":"notExplicit","artworkUrl100":"https://img/100x100bb.jpg"},{"wrapperType":"track","kind":"song","artistId":34,"collectionId":77,"trackId":99,"artistName":"Fallback Artist","collectionName":"Fallback Album","trackName":"Fallback Song","trackTimeMillis":185000,"trackNumber":1,"discNumber":1,"trackExplicitness":"notExplicit","artworkUrl100":"https://img/100x100bb.jpg"}]}""")
            : new HttpResponseMessage(HttpStatusCode.BadGateway));
        var service=Create(handler);

        var album=await service.GetAlbumAsync("applemusic","77");

        Assert.NotNull(album);
        Assert.Equal("Fallback Album",album.Title);
        Assert.Single(album.Songs);
        Assert.Equal("99",album.Songs[0].ExternalId);
        Assert.Equal("ext-applemusic-album-77",album.Songs[0].AlbumId);
    }

    [Fact]
    public async Task GetArtistAndAlbums_FallBackToOneCachedItunesLookup()
    {
        var handler=new StubHandler(request => request.RequestUri?.Host == "itunes.apple.com"
            ? Json("""{"resultCount":2,"results":[{"wrapperType":"artist","artistId":34,"artistName":"Fallback Artist"},{"wrapperType":"collection","collectionId":77,"collectionName":"Fallback Album","artistId":34,"artistName":"Fallback Artist","trackCount":1,"collectionExplicitness":"notExplicit","artworkUrl100":"https://img/100x100bb.jpg"}]}""")
            : new HttpResponseMessage(HttpStatusCode.BadGateway));
        var service=Create(handler);

        var albums=await service.GetArtistAlbumsAsync("applemusic","34");
        var artist=await service.GetArtistAsync("applemusic","34");

        Assert.Equal("Fallback Artist",artist?.Name);
        Assert.Single(albums);
        Assert.Equal("Fallback Album",albums[0].Title);
        Assert.Equal(2,handler.RequestCount);
    }

    private static AppleMusicMetadataService Create(StubHandler handler,ExplicitFilter filter=ExplicitFilter.All)
    {
        var factory=new StubFactory(handler);
        return new AppleMusicMetadataService(factory,Options.Create(new AppleMusicSettings { Storefront="us", DownloaderUrl="http://amdl.test/api/v1/" }),
            Options.Create(new SubsonicSettings { ExplicitFilter=filter }),NullLogger<AppleMusicMetadataService>.Instance);
    }
    private static HttpResponseMessage Json(string body)=>new(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")};
    private sealed class StubFactory(HttpMessageHandler handler):IHttpClientFactory
    { public HttpClient CreateClient(string name)=>new(handler); }
    private sealed class StubHandler(Func<HttpRequestMessage,HttpResponseMessage> respond):HttpMessageHandler
    {
        private int _requestCount;
        public int RequestCount=>Volatile.Read(ref _requestCount);
        public List<string?> RequestUris {get;}=[];
        public string? Authorization {get;private set;} public string? RequestUri {get;private set;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        { Interlocked.Increment(ref _requestCount);Authorization=request.Headers.Authorization?.ToString();RequestUri=request.RequestUri?.AbsoluteUri;RequestUris.Add(RequestUri);return Task.FromResult(respond(request)); }
    }
}
