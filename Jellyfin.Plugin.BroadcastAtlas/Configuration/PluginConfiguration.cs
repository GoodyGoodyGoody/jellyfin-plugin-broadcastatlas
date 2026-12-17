using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.BroadcastAtlas.Configuration;

/// <summary>
/// Persistent settings for the Broadcast Atlas Ratings plugin.
/// Stores only the on/off switch, test mode switch, anonymous API keys returned
/// by Broadcast Atlas, and the last report timestamp and human-readable status.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether Live TV viewing minutes are counted
    /// and reported hourly. True by default because installing the plugin is the opt-in.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether reports use a Broadcast Atlas test key
    /// (checked and stored as test, never counted in the public ratings).
    /// </summary>
    public bool TestMode { get; set; }

    /// <summary>
    /// Gets or sets the anonymous install key (<c>bar_...</c>) returned by
    /// <c>POST /api/v1/report</c> for live reports.
    /// </summary>
    public string ReportingKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the anonymous test key (<c>bar_...</c>) returned by
    /// <c>POST /api/v1/report/key?test=1</c> when <see cref="TestMode"/> is enabled.
    /// </summary>
    public string TestKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the live reporting key was refused with HTTP 403.
    /// </summary>
    public bool KeyBlocked { get; set; }

    /// <summary>
    /// Gets or sets the UTC ISO-8601 timestamp of the last report attempt, or empty if none yet.
    /// </summary>
    public string LastReportTimeUtc { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a plain-language summary of the last report attempt.
    /// </summary>
    public string LastReportResult { get; set; } = "No report sent yet.";

    /// <summary>
    /// Gets or sets the running count of Live TV plays skipped because the channel
    /// had no iptv-org <c>tvg-id</c> in the playlist.
    /// </summary>
    public long UnmatchedChannelsSkipped { get; set; }
}
