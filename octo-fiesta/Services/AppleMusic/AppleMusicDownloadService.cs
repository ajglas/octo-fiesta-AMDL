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
        using var submitted=JsonDocument.Parse(await submit.Content.ReadAsStringAsync(cancellationToken));
        var result=FirstSubmitResult(submitted.RootElement);
        var resultStatus=result.ValueKind==JsonValueKind.Object&&result.TryGetProperty("status",out var rs)?rs.GetString():null;
        var resource=result.ValueKind==JsonValueKind.Object&&result.TryGetProperty("resource",out var resourceNode)?resourceNode:default;
        var resourceKind=resource.ValueKind==JsonValueKind.Object&&resource.TryGetProperty("kind",out var kindNode)?kindNode.GetString():null;
        var resourceId=resource.ValueKind==JsonValueKind.Object&&resource.TryGetProperty("id",out var resourceIdNode)?resourceIdNode.GetString():null;
        var existingJobId=result.ValueKind==JsonValueKind.Object&&result.TryGetProperty("existing_job_id",out var existingJobNode)?existingJobNode.GetString():null;
        var jobId=result.ValueKind==JsonValueKind.Object&&result.TryGetProperty("job",out var jobNode)&&jobNode.ValueKind==JsonValueKind.Object&&jobNode.TryGetProperty("id",out var submittedJobId)
            ?submittedJobId.GetString():existingJobId;
        if(!submit.IsSuccessStatusCode&&!(resultStatus=="duplicate_active"&&!string.IsNullOrWhiteSpace(jobId)))
        {
            var error=submitted.RootElement.ValueKind==JsonValueKind.Object&&submitted.RootElement.TryGetProperty("error",out var errorNode)?errorNode:default;
            var errorCode=error.ValueKind==JsonValueKind.Object&&error.TryGetProperty("code",out var codeNode)?codeNode.GetString():null;
            var errorMessage=error.ValueKind==JsonValueKind.Object&&error.TryGetProperty("message",out var messageNode)?messageNode.GetString():null;
            throw new HttpRequestException($"AMDL rejected the Apple Music download ({(int)submit.StatusCode} {submit.StatusCode}{(string.IsNullOrWhiteSpace(errorCode)?"":$", {errorCode}")}{(string.IsNullOrWhiteSpace(errorMessage)?"":$": {errorMessage}")}).",null,submit.StatusCode);
        }
        if(string.IsNullOrWhiteSpace(jobId)&&resultStatus=="already_downloaded")
        {
            var existingPath=await GetCompletedLibraryTrackPathAsync(resourceKind,resourceId,trackId,cancellationToken);
            return OpenCompletedFile(existingPath);
        }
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
                if(string.IsNullOrWhiteSpace(path)&&!string.IsNullOrWhiteSpace(resourceKind)&&!string.IsNullOrWhiteSpace(resourceId))
                    path=await GetCompletedLibraryTrackPathAsync(resourceKind,resourceId,trackId,cancellationToken);
                var visiblePath=string.IsNullOrWhiteSpace(path)?null:ResolveVisibleOutputPath(path);
                if(visiblePath is null)
                    throw new FileNotFoundException($"AMDL completed the job, but Octo-Fiesta cannot see the output. Mount the same host download directory at '{_settings.DownloaderOutputPath}' in AMDL and at '{DownloadPath}' in Octo-Fiesta.",path);
                var stream=new FileStream(visiblePath,FileMode.Open,FileAccess.Read,FileShare.Read,81920,FileOptions.Asynchronous|FileOptions.SequentialScan);
                var extension=Path.GetExtension(visiblePath).ToLowerInvariant();
                // AMDL has already finished and tagged this file. Register its visible library
                // path directly so Octo-Fiesta doesn't create a duplicate copy alongside it.
                return new DownloadResult(stream,string.IsNullOrEmpty(extension)?".m4a":extension,null)
                {
                    ExistingFilePath = visiblePath
                };
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_settings.PollIntervalSeconds,1,30)),cancellationToken);
        }
        throw new TimeoutException("Timed out waiting for the AMDL Apple Music download job.");
    }

    internal static JsonElement FirstSubmitResult(JsonElement response)
    {
        if(response.ValueKind==JsonValueKind.Object&&response.TryGetProperty("results",out var results)&&results.ValueKind==JsonValueKind.Array)
            return results.EnumerateArray().FirstOrDefault();
        if(response.ValueKind==JsonValueKind.Object&&response.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.Object&&
           error.TryGetProperty("details",out var details)&&details.ValueKind==JsonValueKind.Object&&
           details.TryGetProperty("results",out var errorResults)&&errorResults.ValueKind==JsonValueKind.Array)
            return errorResults.EnumerateArray().FirstOrDefault();
        return default;
    }

    private async Task<string> GetCompletedLibraryTrackPathAsync(string? resourceKind,string? resourceId,string trackId,CancellationToken cancellationToken)
    {
        if(string.IsNullOrWhiteSpace(resourceKind)||string.IsNullOrWhiteSpace(resourceId))
            throw new InvalidOperationException("AMDL says the track is already downloaded but did not identify its library record.");

        var pluralKind=resourceKind switch
        {
            "album"=>"albums",
            "playlist"=>"playlists",
            _=>throw new InvalidOperationException($"AMDL returned unsupported library resource kind '{resourceKind}'.")
        };
        using var response=await _backend.GetAsync($"library/{pluralKind}/{Uri.EscapeDataString(resourceId)}",cancellationToken);
        response.EnsureSuccessStatusCode();
        using var record=JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if(!record.RootElement.TryGetProperty("tracks",out var tracks)||tracks.ValueKind!=JsonValueKind.Array)
            throw new InvalidDataException("AMDL library record did not contain tracks.");
        var completedPath=FindCompletedTrackPath(tracks,trackId);
        if(completedPath is not null) return completedPath;
        throw new FileNotFoundException($"AMDL marked Apple Music track {trackId} as already downloaded, but its library record has no completed main audio file.");
    }

    internal static string? FindCompletedTrackPath(JsonElement tracks,string trackId)
    {
        if(tracks.ValueKind!=JsonValueKind.Array) return null;
        foreach(var track in tracks.EnumerateArray())
        {
            if(!track.TryGetProperty("song_id",out var songId)||songId.GetString()!=trackId||
               !track.TryGetProperty("files",out var files)||files.ValueKind!=JsonValueKind.Array) continue;
            foreach(var file in files.EnumerateArray())
            {
                if(file.TryGetProperty("slot",out var slot)&&slot.GetString()=="main"&&
                   file.TryGetProperty("audio_state",out var state)&&state.GetString()=="done"&&
                   file.TryGetProperty("path",out var path)&&!string.IsNullOrWhiteSpace(path.GetString()))
                    return path.GetString();
            }
        }
        return null;
    }

    private DownloadResult OpenCompletedFile(string path)
    {
        var visiblePath=ResolveVisibleOutputPath(path);
        if(visiblePath is null)
            throw new FileNotFoundException($"AMDL reports the completed track at '{path}', but Octo-Fiesta cannot see it. Both containers need the same host music directory mounted at their configured download roots.",path);
        var stream=new FileStream(visiblePath,FileMode.Open,FileAccess.Read,FileShare.Read,81920,FileOptions.Asynchronous|FileOptions.SequentialScan);
        var extension=Path.GetExtension(visiblePath).ToLowerInvariant();
        return new DownloadResult(stream,string.IsNullOrEmpty(extension)?".m4a":extension,null) { ExistingFilePath=visiblePath };
    }

    private string? ResolveVisibleOutputPath(string amdlPath)
    {
        try
        {
            var fullBackendPath=Path.GetFullPath(amdlPath);
            if(File.Exists(fullBackendPath)) return fullBackendPath;

            var backendRoot=Path.GetFullPath(_settings.DownloaderOutputPath);
            var relative=Path.GetRelativePath(backendRoot,fullBackendPath);
            if(relative=="."||relative==".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)||Path.IsPathRooted(relative))
                return null;

            var octoRoot=Path.GetFullPath(DownloadPath);
            var mappedPath=Path.GetFullPath(Path.Combine(octoRoot,relative));
            var rootPrefix=octoRoot.EndsWith(Path.DirectorySeparatorChar)?octoRoot:octoRoot+Path.DirectorySeparatorChar;
            if(!mappedPath.StartsWith(rootPrefix,StringComparison.Ordinal)) return null;
            return File.Exists(mappedPath)?mappedPath:null;
        }
        catch(Exception ex) when(ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Logger.LogWarning(ex,"Could not map AMDL output path into Octo-Fiesta's download mount");
            return null;
        }
    }
}
