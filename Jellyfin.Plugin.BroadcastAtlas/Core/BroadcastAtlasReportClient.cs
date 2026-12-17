using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.BroadcastAtlas.Core;

/// <summary>
/// Abstraction over plugin settings persistence so <see cref="BroadcastAtlasReportClient"/>
/// can be unit-tested without a running Jellyfin host.
/// </summary>
public interface IReportSettingsSnapshot
{
    /// <summary>
    /// Gets a value indicating whether reporting is enabled.
    /// </summary>
    bool Enabled { get; }

    /// <summary>
    /// Gets a value indicating whether test mode is active.
    /// </summary>
    bool TestMode { get; }

    /// <summary>
    /// Gets the stored live reporting key (<c>bar_...</c>), or empty.
    /// </summary>
    string ReportingKey { get; }

    /// <summary>
    /// Gets the stored test reporting key (<c>bar_...</c>), or empty.
    /// </summary>
    string TestKey { get; }

    /// <summary>
    /// Gets a value indicating whether the live key was blocked with HTTP 403.
    /// </summary>
    bool KeyBlocked { get; }

    /// <summary>
    /// Atomically mutates and persists the plugin settings.
    /// </summary>
    /// <param name="mutate">Mutation callback applied to the latest settings.</param>
    void Update(Action<ReportSettingsUpdate> mutate);
}

/// <summary>
/// Mutable view of persisted settings passed to <see cref="IReportSettingsSnapshot.Update"/>.
/// </summary>
public sealed class ReportSettingsUpdate
{
    /// <summary>
    /// Gets or sets the live reporting key, or <c>null</c> to leave unchanged.
    /// </summary>
    public string? ReportingKey { get; set; }

    /// <summary>
    /// Gets or sets the test reporting key, or <c>null</c> to leave unchanged.
    /// </summary>
    public string? TestKey { get; set; }

    /// <summary>
    /// Gets or sets whether the live key is blocked, or <c>null</c> to leave unchanged.
    /// </summary>
    public bool? KeyBlocked { get; set; }

    /// <summary>
    /// Gets or sets the UTC ISO-8601 timestamp of the last report attempt.
    /// </summary>
    public string? LastReportTimeUtc { get; set; }

    /// <summary>
    /// Gets or sets the human-readable result of the last report attempt.
    /// </summary>
    public string? LastReportResult { get; set; }

    /// <summary>
    /// Gets or sets how many unmatched channel plays to add to the running count (applied under the settings lock).
    /// </summary>
    public long? AddUnmatchedChannelsSkipped { get; set; }
}

/// <summary>
/// Sends finished viewing batches to Broadcast Atlas (<c>POST /api/v1/report</c>).
/// Never logs keys or request bodies, never retries in a loop, and respects
/// 401 (clear key), 403 (halt key), and 429/503 (<c>Retry-After</c> backoff).
/// </summary>
public sealed class BroadcastAtlasReportClient
{
    /// <summary>
    /// Default public Broadcast Atlas origin.
    /// </summary>
    public const string DefaultBaseUrl = "https://broadcastatlas.com";

    private static readonly Regex ValidKeyRegex = new(
        @"^bar_[A-Za-z0-9_-]{43}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false
    };

    private readonly HttpClient _httpClient;
    private readonly IReportSettingsSnapshot _settings;
    private readonly string _appName;
    private readonly string _appVersion;
    private readonly Uri _reportEndpoint;
    private readonly Uri _testKeyEndpoint;

    private DateTimeOffset _pausedUntilUtc = DateTimeOffset.MinValue;
    private bool _testKeyBlocked;

    /// <summary>
    /// Initializes a new instance of the <see cref="BroadcastAtlasReportClient"/> class.
    /// </summary>
    /// <param name="httpClient">HTTP client used for API requests.</param>
    /// <param name="settings">Settings snapshot and persistence adapter.</param>
    /// <param name="appName">Reported application name (<c>jellyfin-plugin-broadcastatlas</c>).</param>
    /// <param name="appVersion">Reported plugin version.</param>
    /// <param name="baseUrl">Broadcast Atlas origin (defaults to <c>https://broadcastatlas.com</c>).</param>
    public BroadcastAtlasReportClient(
        HttpClient httpClient,
        IReportSettingsSnapshot settings,
        string appName,
        string appVersion,
        string? baseUrl = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _appName = appName;
        _appVersion = appVersion;

        var root = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim().TrimEnd('/');
        _reportEndpoint = new Uri(root + "/api/v1/report", UriKind.Absolute);
        _testKeyEndpoint = new Uri(root + "/api/v1/report/key?test=1", UriKind.Absolute);
    }

    /// <summary>
    /// Gets the timestamp until which requests are paused due to a 429/503 response.
    /// </summary>
    public DateTimeOffset PausedUntilUtc => _pausedUntilUtc;

    /// <summary>
    /// Determines whether the client is currently allowed to drain and send a report.
    /// </summary>
    /// <param name="now">Current UTC timestamp.</param>
    /// <returns>True when enabled, not blocked, and not in a <c>Retry-After</c> pause window.</returns>
    public bool CanSend(DateTimeOffset now)
    {
        if (!_settings.Enabled)
        {
            return false;
        }

        if (now < _pausedUntilUtc)
        {
            return false;
        }

        if (_settings.TestMode)
        {
            return !_testKeyBlocked;
        }

        return !_settings.KeyBlocked;
    }

    /// <summary>
    /// Builds the exact JSON request payload for a drained batch without making network calls.
    /// </summary>
    /// <param name="batch">Finished viewing batch.</param>
    /// <param name="key">Optional saved <c>bar_...</c> key.</param>
    /// <returns>Request payload matching <c>reportRequestSchema</c>.</returns>
    public ReportRequestPayload BuildPayload(ReadyReportBatch batch, string? key)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var validKey = IsValidKey(key) ? key!.Trim() : null;
        return new ReportRequestPayload
        {
            Key = validKey,
            App = new ReportAppPayload
            {
                Name = _appName,
                Version = string.IsNullOrWhiteSpace(_appVersion) ? null : _appVersion
            },
            Period = new ReportPeriodPayload
            {
                Start = FormatUtcIso(batch.PeriodStartUtc),
                End = FormatUtcIso(batch.PeriodEndUtc)
            },
            Entries = batch.Entries
        };
    }

    /// <summary>
    /// Serializes a <see cref="ReportRequestPayload"/> to compact UTF-8 JSON.
    /// </summary>
    /// <param name="payload">Payload to serialize.</param>
    /// <returns>JSON string.</returns>
    public static string SerializePayload(ReportRequestPayload payload)
    {
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    /// <summary>
    /// Sends one finished batch to Broadcast Atlas. Never throws and never retries in a loop.
    /// </summary>
    /// <param name="batch">Drained non-overlapping batch.</param>
    /// <param name="now">Current UTC timestamp.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task SendBatchAsync(ReadyReportBatch batch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!CanSend(now) || batch.Entries.Count == 0)
        {
            return;
        }

        var isTest = _settings.TestMode;
        var nowIso = FormatUtcIso(now);

        try
        {
            var key = await ResolveKeyAsync(isTest, now, nowIso, cancellationToken).ConfigureAwait(false);
            if (isTest && string.IsNullOrEmpty(key))
            {
                // Test mode never falls back to sending without a test key (which would create a live key).
                return;
            }

            var payload = BuildPayload(batch, key);
            using var request = CreateJsonPost(_reportEndpoint, SerializePayload(payload));
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var bodyText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var reply = DeserializeSafe<ReportReplyPayload>(bodyText);
                var returnedKey = IsValidKey(reply?.Key) ? reply!.Key!.Trim() : null;
                var totalSentMinutes = batch.Entries.Sum(e => e.Minutes);
                var channelWord = batch.Entries.Count == 1 ? "1 channel" : string.Create(CultureInfo.InvariantCulture, $"{batch.Entries.Count} channels");
                var minuteWord = totalSentMinutes == 1 ? "1 min" : string.Create(CultureInfo.InvariantCulture, $"{totalSentMinutes} min");

                string summary;
                if (isTest || reply?.Test == true)
                {
                    summary = string.Create(CultureInfo.InvariantCulture, $"Test report accepted ({channelWord}, {minuteWord}; stored as test, not counted publicly).");
                }
                else if ((reply?.HeldMinutes ?? 0) > 0 && (reply?.AcceptedMinutes ?? 0) == 0)
                {
                    summary = string.Create(CultureInfo.InvariantCulture, $"Report received ({channelWord}, {reply!.HeldMinutes} min held for review).");
                }
                else
                {
                    var counted = reply?.AcceptedMinutes ?? totalSentMinutes;
                    summary = string.Create(CultureInfo.InvariantCulture, $"Sent ({channelWord}, {counted} min counted).");
                }

                if ((reply?.Dropped ?? 0) > 0)
                {
                    summary += string.Create(CultureInfo.InvariantCulture, $" {reply!.Dropped} unlisted skipped by server.");
                }

                _settings.Update(u =>
                {
                    if (returnedKey is not null)
                    {
                        if (isTest)
                        {
                            u.TestKey = returnedKey;
                        }
                        else
                        {
                            u.ReportingKey = returnedKey;
                        }
                    }

                    u.LastReportTimeUtc = nowIso;
                    u.LastReportResult = summary;
                });
                return;
            }

            HandleErrorStatus(response, bodyText, isTest, now, nowIso);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Server shutting down; exit quietly.
        }
        catch (Exception)
        {
            // Never log exception details that might echo URLs, headers or keys; fail silently for this hour.
            _settings.Update(u =>
            {
                u.LastReportTimeUtc = nowIso;
                u.LastReportResult = "Could not reach Broadcast Atlas; skipped this hour without retrying.";
            });
        }
    }

    private static bool IsValidKey(string? candidate)
    {
        return !string.IsNullOrWhiteSpace(candidate) && ValidKeyRegex.IsMatch(candidate.Trim());
    }

    private static string FormatUtcIso(DateTimeOffset timestamp)
    {
        return timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    private static HttpRequestMessage CreateJsonPost(Uri endpoint, string json)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private static T? DeserializeSafe<T>(string json)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<string?> ResolveKeyAsync(bool isTest, DateTimeOffset now, string nowIso, CancellationToken cancellationToken)
    {
        var saved = isTest ? _settings.TestKey : _settings.ReportingKey;
        if (IsValidKey(saved))
        {
            return saved.Trim();
        }

        if (!isTest)
        {
            // Live mode omits key on first report; the API creates and returns one automatically.
            return null;
        }

        var keyReq = new KeyRequestPayload
        {
            App = new ReportAppPayload
            {
                Name = _appName,
                Version = string.IsNullOrWhiteSpace(_appVersion) ? null : _appVersion
            }
        };

        using var request = CreateJsonPost(_testKeyEndpoint, JsonSerializer.Serialize(keyReq, JsonOptions));
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var bodyText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            HandleErrorStatus(response, bodyText, isTest: true, now, nowIso);
            return null;
        }

        var reply = DeserializeSafe<KeyReplyPayload>(bodyText);
        if (reply?.Test != true || !IsValidKey(reply.Key))
        {
            _settings.Update(u =>
            {
                u.LastReportTimeUtc = nowIso;
                u.LastReportResult = "Could not create a test key; nothing was sent.";
            });
            return null;
        }

        var issued = reply.Key!.Trim();
        _settings.Update(u => u.TestKey = issued);
        return issued;
    }

    private void HandleErrorStatus(HttpResponseMessage response, string bodyText, bool isTest, DateTimeOffset now, string nowIso)
    {
        var status = (int)response.StatusCode;
        var errorCode = DeserializeSafe<ApiErrorEnvelope>(bodyText)?.Error?.Code;

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            _settings.Update(u =>
            {
                if (isTest)
                {
                    u.TestKey = string.Empty;
                }
                else
                {
                    u.ReportingKey = string.Empty;
                }

                u.LastReportTimeUtc = nowIso;
                u.LastReportResult = "Saved key was not recognized and has been cleared; the next report will get a new key.";
            });
            return;
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (isTest)
            {
                _testKeyBlocked = true;
            }

            _settings.Update(u =>
            {
                if (!isTest)
                {
                    u.KeyBlocked = true;
                }

                u.LastReportTimeUtc = nowIso;
                u.LastReportResult = "Refused (403): this reporting key is blocked. Reporting has stopped.";
            });
            return;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            var delaySeconds = ParseRetryAfterSeconds(response, now);
            _pausedUntilUtc = now.AddSeconds(delaySeconds);
            var waitMinutes = Math.Max(1, (int)Math.Round(delaySeconds / 60.0));
            _settings.Update(u =>
            {
                u.LastReportTimeUtc = nowIso;
                u.LastReportResult = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Paused ({status}{(string.IsNullOrEmpty(errorCode) ? string.Empty : " " + errorCode)}): waiting {waitMinutes} min before next report.");
            });
            return;
        }

        var codeNote = string.IsNullOrEmpty(errorCode) ? string.Empty : " (" + errorCode + ")";
        _settings.Update(u =>
        {
            u.LastReportTimeUtc = nowIso;
            u.LastReportResult = string.Create(CultureInfo.InvariantCulture, $"Report not accepted: HTTP {status}{codeNote}. Skipped without retrying.");
        });
    }

    private static int ParseRetryAfterSeconds(HttpResponseMessage response, DateTimeOffset now)
    {
        const int DefaultSeconds = 3600;
        const int MinSeconds = 60;
        const int MaxSeconds = 172_800; // 48 hours

        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta)
        {
            return Math.Clamp((int)Math.Ceiling(delta.TotalSeconds), MinSeconds, MaxSeconds);
        }

        if (retryAfter?.Date is DateTimeOffset until)
        {
            var diff = (int)Math.Ceiling((until - now).TotalSeconds);
            return Math.Clamp(diff, MinSeconds, MaxSeconds);
        }

        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            var first = values.FirstOrDefault();
            if (int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return Math.Clamp(parsed, MinSeconds, MaxSeconds);
            }
        }

        return DefaultSeconds;
    }
}
