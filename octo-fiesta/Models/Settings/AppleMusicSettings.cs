namespace octo_fiesta.Models.Settings;

public sealed class AppleMusicSettings
{
    /// <summary>Apple Music storefront, such as us or gb.</summary>
    public string Storefront { get; set; } = "us";
    /// <summary>AMDL API base URL, including /api/v1/; used for catalog metadata and downloads.</summary>
    public string DownloaderUrl { get; set; } = "http://localhost:18080/api/v1/";
    /// <summary>Downloads root as mounted inside AMDL; Octo-Fiesta maps paths relative to its own download root.</summary>
    public string DownloaderOutputPath { get; set; } = "/app/data/downloads";
    /// <summary>How often to check a queued downloader job.</summary>
    public int PollIntervalSeconds { get; set; } = 2;
    /// <summary>Maximum time to wait for the downloader job.</summary>
    public int JobTimeoutMinutes { get; set; } = 30;
}
