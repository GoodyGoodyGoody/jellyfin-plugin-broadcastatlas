using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.BroadcastAtlas.Core;

/// <summary>
/// Application identity block sent to Broadcast Atlas's report-back API.
/// </summary>
public sealed class ReportAppPayload
{
    /// <summary>
    /// Gets or sets the application name (<c>jellyfin-plugin-broadcastatlas</c>).
    /// </summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the plugin version string.
    /// </summary>
    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; set; }
}

/// <summary>
/// Finished UTC viewing period (<c>start</c> and <c>end</c> as ISO-8601 strings with zone).
/// </summary>
public sealed class ReportPeriodPayload
{
    /// <summary>
    /// Gets or sets the inclusive period start timestamp in UTC ISO-8601 format.
    /// </summary>
    [JsonPropertyName("start")]
    public string Start { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the exclusive period end timestamp in UTC ISO-8601 format.
    /// </summary>
    [JsonPropertyName("end")]
    public string End { get; set; } = string.Empty;
}

/// <summary>
/// One channel's whole minutes watched during the period.
/// </summary>
public sealed class ReportEntryPayload
{
    /// <summary>
    /// Gets or sets the channel's iptv-org <c>tvg-id</c>.
    /// </summary>
    [JsonPropertyName("channel")]
    public string Channel { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whole minutes of real playback.
    /// </summary>
    [JsonPropertyName("minutes")]
    public int Minutes { get; set; }
}

/// <summary>
/// Request body for <c>POST /api/v1/report/key?test=1</c>.
/// </summary>
public sealed class KeyRequestPayload
{
    /// <summary>
    /// Gets or sets the application metadata.
    /// </summary>
    [JsonPropertyName("app")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportAppPayload? App { get; set; }
}

/// <summary>
/// Request body for <c>POST /api/v1/report</c>.
/// Contains only the anonymous install key (when present), app name/version, period, and channel minutes.
/// </summary>
public sealed class ReportRequestPayload
{
    /// <summary>
    /// Gets or sets the anonymous key returned by Broadcast Atlas, or <c>null</c> on first live report.
    /// Must be omitted from JSON when <c>null</c>.
    /// </summary>
    [JsonPropertyName("key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; set; }

    /// <summary>
    /// Gets or sets the application name and version.
    /// </summary>
    [JsonPropertyName("app")]
    public ReportAppPayload App { get; set; } = new();

    /// <summary>
    /// Gets or sets the finished UTC period.
    /// </summary>
    [JsonPropertyName("period")]
    public ReportPeriodPayload Period { get; set; } = new();

    /// <summary>
    /// Gets or sets the watched channels and whole minutes (up to 100 entries).
    /// </summary>
    [JsonPropertyName("entries")]
    public IReadOnlyList<ReportEntryPayload> Entries { get; set; } = [];
}

/// <summary>
/// Response body from <c>POST /api/v1/report/key</c>.
/// </summary>
public sealed class KeyReplyPayload
{
    /// <summary>
    /// Gets or sets the issued <c>bar_...</c> key.
    /// </summary>
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the key is a test key.
    /// </summary>
    [JsonPropertyName("test")]
    public bool Test { get; set; }
}

/// <summary>
/// Response body from <c>POST /api/v1/report</c>.
/// </summary>
public sealed class ReportReplyPayload
{
    /// <summary>
    /// Gets or sets the active <c>bar_...</c> key to save for later reports.
    /// </summary>
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    /// <summary>
    /// Gets or sets the stored report UUID.
    /// </summary>
    [JsonPropertyName("report_id")]
    public string? ReportId { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this report was stored under a test key.
    /// </summary>
    [JsonPropertyName("test")]
    public bool Test { get; set; }

    /// <summary>
    /// Gets or sets the number of entries not in Broadcast Atlas's public catalog.
    /// </summary>
    [JsonPropertyName("dropped")]
    public int Dropped { get; set; }

    /// <summary>
    /// Gets or sets the minutes counted immediately in public ratings (0 for test keys).
    /// </summary>
    [JsonPropertyName("accepted_minutes")]
    public int AcceptedMinutes { get; set; }

    /// <summary>
    /// Gets or sets the minutes held for review (e.g. hosting/data-center networks).
    /// </summary>
    [JsonPropertyName("held_minutes")]
    public int HeldMinutes { get; set; }

    /// <summary>
    /// Gets or sets any rejected minutes.
    /// </summary>
    [JsonPropertyName("rejected_minutes")]
    public int RejectedMinutes { get; set; }
}

/// <summary>
/// Error envelope returned by <c>/api/v1/report</c>.
/// </summary>
public sealed class ApiErrorEnvelope
{
    /// <summary>
    /// Gets or sets the error detail object.
    /// </summary>
    [JsonPropertyName("error")]
    public ApiErrorDetail? Error { get; set; }
}

/// <summary>
/// Error code and message inside <see cref="ApiErrorEnvelope"/>.
/// </summary>
public sealed class ApiErrorDetail
{
    /// <summary>
    /// Gets or sets the machine-readable error code.
    /// </summary>
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    /// <summary>
    /// Gets or sets the plain-words error explanation.
    /// </summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
