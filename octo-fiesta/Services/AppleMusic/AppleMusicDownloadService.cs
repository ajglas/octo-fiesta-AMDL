using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Services.AppleMusic;

/// <summary>Queues downloads with AMDL and imports the completed audio through Octo-Fiesta's normal library pipeline.</summary>
public sealed class AppleMusicDownloadService : BaseDownloadService
{
    private readonly HttpClient _backend;
    private readonly AppleMusicSettings _settings;
    protected override string ProviderName => "applemusic";

    public AppleMusicDownloadService(IHttpClientFactory clients, IConfiguration configuration, ILocalLibraryService library,
        IMusicMetadataService metadata, IOptions<SubsonicSettings> subsonic, IOptions<AppleMusicSettings> settings,
        IServiceProvider services, ILogger<AppleMusicDownloadService> logger)
        : base(clients, configuration, library, metadata, subsonic.Value, services, logger)
    {
        _settings=settings.Value;
        _backend=clients.CreateClient();
        _backend.BaseAddress=new Uri(_settings.DownloaderUrl.EndsWith('/')?_settings.DownloaderUrl:_settings.DownloaderUrl+"/");
        _backend.Timeout=Timeout.InfiniteTimeSpan;
    }

    public override async Task<bool> IsAvailableAsync()
    { try { using var response=await _backend.GetAsync("health", new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token); return response.IsSuccessStatusCode; } catch { return false; } }
    protected override string? ExtractExternalIdFromAlbumId(string albumId) { const string p="ext-applemusic-album-"; return albumId.StartsWith(p)?albumId[p.Length..]:null; }
    // AMDL chooses codec/quality from its own runtime configuration; avoid claiming ALAC here.
    protected override string? GetTargetQuality()=>null;

    internal static string BuildTrackUrl(string storefront, string trackId, string? albumId, string? albumTitle)
    {
        var sf=Uri.EscapeDataString(string.IsNullOrWhiteSpace(storefront)?"us":storefront);
        var track=Uri.EscapeDataString(trackId);
        const string albumPrefix="ext-applemusic-album-";
        if(!string.IsNullOrWhiteSpace(albumId)&&albumId.StartsWith(albumPrefix,StringComparison.OrdinalIgnoreCase))
        {
            var rawId=albumId[albumPrefix.Length..];
            if(!string.IsNullOrWhiteSpace(rawId))
            {
                var slug=string.IsNullOrWhiteSpace(albumTitle)?"album":Uri.EscapeDataString(albumTitle);
                return $"https://music.apple.com/{sf}/album/{slug}/{Uri.EscapeDataString(rawId)}?i={track}";
            }
        }
        return $"https://music.apple.com/{sf}/song/{track}";
    }

    protected override async Task<DownloadResult> DownloadTrackAsync(string trackId, Song song, CancellationToken cancellationToken)
    {
        var link=BuildTrackUrl(_settings.Storefront,trackId,song.AlbumId,song.Album);
        using var submit=await _backend.PostAsJsonAsync("downloads",new { urls=new[]{link} },cancellationToken);
        submit.EnsureSuccessStatusCode();
        using var submitted=JsonDocument.Parse(await submit.Content.ReadAsStringAsync(cancellationToken));
        var jobId=submitted.RootElement.GetProperty("results").EnumerateArray().Select(x=>x.TryGetProperty("job",out var j)?j.GetProperty("id").GetString():null).FirstOrDefault(x=>!string.IsNullOrWhiteSpace(x));
        var deadline=DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(_settings.JobTimeoutMinutes,1,180));
        while(DateTimeOffset.UtcNow<deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // AMDL may first return a pending add for a standalone song while it resolves
            // the containing album. The eventual job is visible in the downloads snapshot.
            if(jobId is null)
            {
                using var list=await _backend.GetAsync("downloads?limit=100&sort=created_at&order=desc",cancellationToken);
                list.EnsureSuccessStatusCode();
                using var listDoc=JsonDocument.Parse(await list.Content.ReadAsStringAsync(cancellationToken));
                if(listDoc.RootElement.TryGetProperty("downloads",out var jobs))
                    jobId=jobs.EnumerateArray().Where(x=>x.TryGetProperty("input",out var input)&&input.GetString()?.Contains(trackId,StringComparison.Ordinal)==true)
                        .Select(x=>x.TryGetProperty("id",out var id)?id.GetString():null).FirstOrDefault(x=>!string.IsNullOrWhiteSpace(x));
                if(jobId is null) { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_settings.PollIntervalSeconds,1,30)),cancellationToken); continue; }
            }
            using var detail=await _backend.GetAsync($"downloads/{Uri.EscapeDataString(jobId)}",cancellationToken); detail.EnsureSuccessStatusCode();
            using var doc=JsonDocument.Parse(await detail.Content.ReadAsStringAsync(cancellationToken));
            var job=doc.RootElement.GetProperty("job"); var status=job.GetProperty("status").GetString();
            if(status=="failed"||status=="cancelled") throw new InvalidOperationException($"AMDL Apple Music download {status}.");
            if(status=="completed")
            {
                var items=doc.RootElement.GetProperty("items");
                var item=items.EnumerateArray().FirstOrDefault(x=>x.TryGetProperty("adam_id",out var id)&&id.ToString()==trackId);
                var path=item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("output_path",out var op)?op.GetString():null;
                if(string.IsNullOrWhiteSpace(path)||!File.Exists(path)) throw new FileNotFoundException("AMDL completed the job but its output path is not visible to Octo-Fiesta. Mount the backend download directory into this server.",path);
                var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,81920,FileOptions.Asynchronous|FileOptions.SequentialScan);
                var extension=Path.GetExtension(path).ToLowerInvariant();
                return new DownloadResult(stream,string.IsNullOrEmpty(extension)?".m4a":extension,null);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_settings.PollIntervalSeconds,1,30)),cancellationToken);
        }
        throw new TimeoutException("Timed out waiting for the AMDL Apple Music download job.");
    }
}
