using System.Net;
using System.Text;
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
    public async Task SearchSongs_MapsPublicITunesResultsWithoutAuthorization()
    {
        var handler=new StubHandler(_=>Json("""{"resultCount":1,"results":[{"wrapperType":"track","trackId":123,"trackName":"Song","artistName":"Artist","artistId":456,"collectionId":789,"collectionName":"Album","trackTimeMillis":185000,"trackNumber":2,"releaseDate":"2024-01-03T08:00:00Z","trackExplicitness":"notExplicit","artworkUrl100":"https://img/100x100bb.jpg"}]}"""));
        var service=Create(handler);
        var songs=await service.SearchSongsAsync("a song");
        Assert.Single(songs);
        Assert.Equal("Song",songs[0].Title);
        Assert.Equal("applemusic",songs[0].ExternalProvider);
        Assert.Equal("123",songs[0].ExternalId);
        Assert.Equal(185,songs[0].Duration);
        Assert.Equal("https://img/600x600bb.jpg",songs[0].CoverArtUrl);
        Assert.Null(handler.Authorization);
        Assert.StartsWith("https://itunes.apple.com/search?",handler.RequestUri);
        Assert.Contains("term=a%20song",handler.RequestUri);
    }

    [Fact]
    public async Task SearchSongs_CleanOnlyFiltersExplicitTracks()
    {
        var handler=new StubHandler(_=>Json("""{"resultCount":2,"results":[{"wrapperType":"track","trackId":1,"trackName":"Explicit","artistName":"A","collectionName":"B","trackExplicitness":"explicit"},{"wrapperType":"track","trackId":2,"trackName":"Clean","artistName":"A","collectionName":"B","trackExplicitness":"notExplicit"}]}"""));
        var service=Create(handler,ExplicitFilter.CleanOnly);
        var songs=await service.SearchSongsAsync("x");
        Assert.Single(songs);
        Assert.Equal("2",songs[0].ExternalId);
    }

    private static AppleMusicMetadataService Create(StubHandler handler,ExplicitFilter filter=ExplicitFilter.All)
    {
        var factory=new StubFactory(handler);
        return new AppleMusicMetadataService(factory,Options.Create(new AppleMusicSettings { Storefront="us" }),
            Options.Create(new SubsonicSettings { ExplicitFilter=filter }),NullLogger<AppleMusicMetadataService>.Instance);
    }
    private static HttpResponseMessage Json(string body)=>new(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")};
    private sealed class StubFactory(HttpMessageHandler handler):IHttpClientFactory
    { public HttpClient CreateClient(string name)=>new(handler); }
    private sealed class StubHandler(Func<HttpRequestMessage,HttpResponseMessage> respond):HttpMessageHandler
    {
        public string? Authorization {get;private set;} public string? RequestUri {get;private set;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        { Authorization=request.Headers.Authorization?.ToString();RequestUri=request.RequestUri?.AbsoluteUri;return Task.FromResult(respond(request)); }
    }
}
