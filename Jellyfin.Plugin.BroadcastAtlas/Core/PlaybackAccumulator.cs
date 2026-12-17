using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.BroadcastAtlas.Core;

/// <summary>
/// A drained, non-overlapping report batch ready to send to <c>POST /api/v1/report</c>.
/// </summary>
/// <param name="PeriodStartUtc">Inclusive UTC period start.</param>
/// <param name="PeriodEndUtc">Exclusive UTC period end.</param>
/// <param name="Entries">Top channels (up to 100) with whole minutes watched.</param>
public sealed record ReadyReportBatch(
    DateTimeOffset PeriodStartUtc,
    DateTimeOffset PeriodEndUtc,
    IReadOnlyList<ReportEntryPayload> Entries);

/// <summary>
/// Thread-safe accumulator of real Live TV playback time per iptv-org channel.
/// Paused or stopped sessions do not count. Playback crossing window boundaries
/// splits cleanly across aligned UTC buckets, and household daily limits match
/// Broadcast Atlas's report-back API (1,440 min/channel/day, 4,320 total min/day,
/// top 100 entries, at most 24 hours per report, never overlapping).
/// </summary>
public sealed class PlaybackAccumulator
{
    /// <summary>
    /// Maximum minutes credited to a single channel per UTC day per install key.
    /// </summary>
    public const int MaxChannelMinutesPerUtcDay = 1440;

    /// <summary>
    /// Maximum total minutes credited across all channels per UTC day per install key.
    /// </summary>
    public const int MaxTotalMinutesPerUtcDay = 4320;

    /// <summary>
    /// Maximum entries included in a single report request.
    /// </summary>
    public const int MaxEntriesPerReport = 100;

    private const long MinuteMs = 60_000L;
    private const long HourMs = 3_600_000L;
    private const long MaxReportSpanMs = 24 * HourMs;

    // Jellyfin clients report PlaybackProgress every ~10 seconds during active playback.
    // If a client tab closes abruptly without PlaybackStopped, stop crediting at its last check-in.
    private static readonly long DefaultStaleSessionMs = 120_000L;

    private readonly object _gate = new();
    private readonly long _staleSessionMs;
    private readonly Dictionary<string, ActiveSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<long, Dictionary<string, long>> _buckets = new();
    private readonly Dictionary<string, DayUsage> _dayUsage = new(StringComparer.Ordinal);

    private bool _enabled = true;
    private bool _testMode;
    private int _windowMinutes = 60;
    private long _sentUntilMs;
    private long _unmatchedPlaysSkipped;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackAccumulator"/> class.
    /// </summary>
    /// <param name="staleSessionTimeout">Optional timeout after which an idle session without progress stops counting.</param>
    public PlaybackAccumulator(TimeSpan? staleSessionTimeout = null)
    {
        _staleSessionMs = staleSessionTimeout.HasValue
            ? Math.Max(10_000L, (long)staleSessionTimeout.Value.TotalMilliseconds)
            : DefaultStaleSessionMs;
    }

    /// <summary>
    /// Gets the total number of distinct unmatched Live TV plays skipped locally.
    /// </summary>
    public long UnmatchedPlaysSkipped
    {
        get
        {
            lock (_gate)
            {
                return _unmatchedPlaysSkipped;
            }
        }
    }

    /// <summary>
    /// Updates whether counting is enabled and the active bucket size.
    /// Turning counting off immediately clears active sessions and unsent buckets.
    /// A shortened window (<c>1..60</c> minutes) is honored only while <paramref name="testMode"/> is true.
    /// </summary>
    /// <param name="enabled">Whether counting is enabled.</param>
    /// <param name="testMode">Whether test mode is enabled.</param>
    /// <param name="testWindowMinutes">Configured window length in minutes when in test mode.</param>
    /// <param name="now">Current UTC timestamp; playback before it is never counted under the new mode.</param>
    public void Configure(bool enabled, bool testMode, int testWindowMinutes = 60, DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            var nextWindow = testMode ? Math.Clamp(testWindowMinutes, 1, 60) : 60;
            if (nextWindow != _windowMinutes || testMode != _testMode)
            {
                // A new bucket width, or a switch between test and live, drops unsent minutes:
                // live minutes are never sent under a test key, nor test minutes under the live key.
                // Sessions keep playing and count from now on.
                foreach (var session in _sessions.Values)
                {
                    var fromMs = now?.ToUnixTimeMilliseconds() ?? session.LastCheckInMs;
                    session.LastCreditedMs = Math.Max(session.LastCreditedMs, fromMs);
                }

                _buckets.Clear();
                _windowMinutes = nextWindow;
                _testMode = testMode;
            }

            _enabled = enabled;
            if (!enabled)
            {
                _sessions.Clear();
                _buckets.Clear();
            }
        }
    }

    /// <summary>
    /// Records a <c>PlaybackStart</c> or <c>PlaybackProgress</c> event for a Live TV channel.
    /// </summary>
    /// <param name="ephemeralSessionKey">In-memory session key (never persisted or sent).</param>
    /// <param name="iptvOrgChannelId">Resolved iptv-org channel ID, or <c>null</c> if unmatched.</param>
    /// <param name="unmatchedItemToken">Opaque token distinguishing one unmatched channel play from another.</param>
    /// <param name="isPaused">Whether playback is currently paused.</param>
    /// <param name="now">Current UTC timestamp.</param>
    /// <returns>True if this event newly incremented the unmatched play counter.</returns>
    public bool OnPlaybackEvent(
        string ephemeralSessionKey,
        string? iptvOrgChannelId,
        string? unmatchedItemToken,
        bool isPaused,
        DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(ephemeralSessionKey))
        {
            return false;
        }

        var nowMs = now.ToUnixTimeMilliseconds();
        var validatedId = IptvOrgChannelId.Normalize(iptvOrgChannelId);

        lock (_gate)
        {
            if (!_enabled)
            {
                return false;
            }

            if (validatedId is null)
            {
                var token = string.IsNullOrEmpty(unmatchedItemToken) ? "__unmatched__" : unmatchedItemToken;
                var newlySkipped = false;
                if (_sessions.TryGetValue(ephemeralSessionKey, out var existing))
                {
                    CreditSessionUpTo(existing, nowMs);
                    if (existing.ChannelId is not null || !string.Equals(existing.UnmatchedToken, token, StringComparison.Ordinal))
                    {
                        _unmatchedPlaysSkipped++;
                        newlySkipped = true;
                    }
                }
                else
                {
                    _unmatchedPlaysSkipped++;
                    newlySkipped = true;
                }

                _sessions[ephemeralSessionKey] = new ActiveSession
                {
                    ChannelId = null,
                    UnmatchedToken = token,
                    IsPaused = isPaused,
                    LastCreditedMs = nowMs,
                    LastCheckInMs = nowMs
                };
                return newlySkipped;
            }

            if (_sessions.TryGetValue(ephemeralSessionKey, out var active))
            {
                CreditSessionUpTo(active, nowMs);
                active.ChannelId = validatedId;
                active.UnmatchedToken = null;
                active.IsPaused = isPaused;
                active.LastCreditedMs = nowMs;
                active.LastCheckInMs = nowMs;
            }
            else
            {
                _sessions[ephemeralSessionKey] = new ActiveSession
                {
                    ChannelId = validatedId,
                    UnmatchedToken = null,
                    IsPaused = isPaused,
                    LastCreditedMs = nowMs,
                    LastCheckInMs = nowMs
                };
            }

            return false;
        }
    }

    /// <summary>
    /// Records a <c>PlaybackStopped</c> event for a session.
    /// </summary>
    /// <param name="ephemeralSessionKey">In-memory session key.</param>
    /// <param name="now">Current UTC timestamp.</param>
    public void OnPlaybackStopped(string ephemeralSessionKey, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(ephemeralSessionKey))
        {
            return;
        }

        var nowMs = now.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (_sessions.Remove(ephemeralSessionKey, out var active) && _enabled)
            {
                CreditSessionUpTo(active, nowMs);
            }
        }
    }

    /// <summary>
    /// Advances active unpaused sessions up to <paramref name="now"/> and evicts
    /// silent sessions whose client disappeared without sending <c>PlaybackStopped</c>.
    /// </summary>
    /// <param name="now">Current UTC timestamp.</param>
    public void Tick(DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (!_enabled)
            {
                return;
            }

            List<string>? staleKeys = null;
            foreach (var (key, session) in _sessions)
            {
                if (nowMs - session.LastCheckInMs > _staleSessionMs)
                {
                    // Credit only up to the last confirmed client check-in, then evict.
                    CreditSessionUpTo(session, session.LastCheckInMs);
                    staleKeys ??= [];
                    staleKeys.Add(key);
                    continue;
                }

                CreditSessionUpTo(session, nowMs);
                session.LastCreditedMs = Math.Max(session.LastCreditedMs, nowMs);
            }

            if (staleKeys is not null)
            {
                foreach (var key in staleKeys)
                {
                    _sessions.Remove(key);
                }
            }

            // While reporting is paused or refused nothing is drained: keep memory bounded
            // to what a report could still carry (the API takes periods starting within 48 hours).
            var oldestUsefulMs = nowMs - (2 * MaxReportSpanMs);
            List<long>? expired = null;
            foreach (var bucketStart in _buckets.Keys)
            {
                if (bucketStart < oldestUsefulMs)
                {
                    (expired ??= []).Add(bucketStart);
                }
            }

            if (expired is not null)
            {
                foreach (var bucketStart in expired)
                {
                    _buckets.Remove(bucketStart);
                }
            }
        }
    }

    /// <summary>
    /// Drains all finished UTC windows before the current open window into a single
    /// non-overlapping report batch (at most 24 hours, whole minutes only, top 100 channels,
    /// capped to household daily limits). Returns <c>null</c> when no finished window has
    /// at least 1 whole minute to report.
    /// </summary>
    /// <param name="now">Current UTC timestamp.</param>
    /// <returns>A ready report batch, or <c>null</c> if nothing is ready to send.</returns>
    public ReadyReportBatch? DrainFinishedReport(DateTimeOffset now)
    {
        Tick(now);

        var nowMs = now.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (!_enabled || _buckets.Count == 0)
            {
                return null;
            }

            var windowMs = _windowMinutes * MinuteMs;
            var currentWindowStartMs = FloorToWindow(nowMs, windowMs);
            if (currentWindowStartMs <= _sentUntilMs)
            {
                return null;
            }

            var minAllowedStartMs = Math.Max(_sentUntilMs, currentWindowStartMs - MaxReportSpanMs);
            long earliestStartMs = long.MaxValue;
            var totalsByChannel = new Dictionary<string, long>(StringComparer.Ordinal);
            var finishedKeys = new List<long>();

            foreach (var (bucketStart, channelMap) in _buckets)
            {
                if (bucketStart >= currentWindowStartMs)
                {
                    continue;
                }

                finishedKeys.Add(bucketStart);
                if (bucketStart < minAllowedStartMs)
                {
                    continue;
                }

                if (bucketStart < earliestStartMs)
                {
                    earliestStartMs = bucketStart;
                }

                foreach (var (channel, playedMs) in channelMap)
                {
                    totalsByChannel[channel] = totalsByChannel.GetValueOrDefault(channel) + playedMs;
                }
            }

            if (finishedKeys.Count == 0)
            {
                return null;
            }

            foreach (var key in finishedKeys)
            {
                _buckets.Remove(key);
            }

            if (earliestStartMs == long.MaxValue || earliestStartMs >= currentWindowStartMs)
            {
                return null;
            }

            var periodMaxMinutes = (int)((currentWindowStartMs - earliestStartMs) / MinuteMs);
            if (periodMaxMinutes <= 0)
            {
                return null;
            }

            var candidates = totalsByChannel
                .Select(kvp => (Channel: kvp.Key, Minutes: Math.Min(periodMaxMinutes, (int)(kvp.Value / MinuteMs))))
                .Where(item => item.Minutes > 0)
                .OrderByDescending(item => item.Minutes)
                .ThenBy(item => item.Channel, StringComparer.Ordinal)
                .Take(MaxEntriesPerReport)
                .ToList();

            if (candidates.Count == 0)
            {
                return null;
            }

            var dayKey = DateTimeOffset.FromUnixTimeMilliseconds(earliestStartMs)
                .UtcDateTime
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var entries = ApplyDailyCaps(dayKey, candidates);
            if (entries.Count == 0)
            {
                return null;
            }

            _sentUntilMs = currentWindowStartMs;
            return new ReadyReportBatch(
                DateTimeOffset.FromUnixTimeMilliseconds(earliestStartMs),
                DateTimeOffset.FromUnixTimeMilliseconds(currentWindowStartMs),
                entries);
        }
    }

    private static long FloorToWindow(long timestampMs, long windowMs)
    {
        var rem = timestampMs % windowMs;
        if (rem < 0)
        {
            rem += windowMs;
        }

        return timestampMs - rem;
    }

    private void CreditSessionUpTo(ActiveSession session, long targetMs)
    {
        var effectiveEndMs = Math.Min(targetMs, session.LastCheckInMs + _staleSessionMs);
        if (!session.IsPaused && session.ChannelId is not null && effectiveEndMs > session.LastCreditedMs)
        {
            CreditInterval(session.ChannelId, session.LastCreditedMs, effectiveEndMs);
        }

        if (targetMs > session.LastCreditedMs)
        {
            session.LastCreditedMs = targetMs;
        }
    }

    private void CreditInterval(string channelId, long fromMs, long toMs)
    {
        var windowMs = _windowMinutes * MinuteMs;
        var cursor = fromMs;
        while (cursor < toMs)
        {
            var bucketStart = FloorToWindow(cursor, windowMs);
            var bucketEnd = Math.Min(toMs, bucketStart + windowMs);
            if (!_buckets.TryGetValue(bucketStart, out var channelMap))
            {
                channelMap = new Dictionary<string, long>(StringComparer.Ordinal);
                _buckets[bucketStart] = channelMap;
            }

            channelMap[channelId] = channelMap.GetValueOrDefault(channelId) + (bucketEnd - cursor);
            cursor = bucketEnd;
        }
    }

    private List<ReportEntryPayload> ApplyDailyCaps(string utcDay, List<(string Channel, int Minutes)> candidates)
    {
        // Prune older day counters so in-memory state stays bounded to recent days.
        if (_dayUsage.Count > 4)
        {
            var keep = _dayUsage.Keys.OrderByDescending(k => k, StringComparer.Ordinal).Take(3).ToHashSet(StringComparer.Ordinal);
            foreach (var oldKey in _dayUsage.Keys.Where(k => !keep.Contains(k)).ToList())
            {
                _dayUsage.Remove(oldKey);
            }
        }

        if (!_dayUsage.TryGetValue(utcDay, out var usage))
        {
            usage = new DayUsage();
            _dayUsage[utcDay] = usage;
        }

        var output = new List<ReportEntryPayload>(candidates.Count);
        foreach (var (channel, requested) in candidates)
        {
            var usedOnChannel = usage.PerChannel.GetValueOrDefault(channel);
            var allowed = Math.Min(
                requested,
                Math.Min(MaxChannelMinutesPerUtcDay - usedOnChannel, MaxTotalMinutesPerUtcDay - usage.Total));
            if (allowed <= 0)
            {
                continue;
            }

            usage.PerChannel[channel] = usedOnChannel + allowed;
            usage.Total += allowed;
            output.Add(new ReportEntryPayload
            {
                Channel = channel,
                Minutes = allowed
            });
        }

        return output;
    }

    private sealed class ActiveSession
    {
        public string? ChannelId { get; set; }

        public string? UnmatchedToken { get; set; }

        public bool IsPaused { get; set; }

        public long LastCreditedMs { get; set; }

        public long LastCheckInMs { get; set; }
    }

    private sealed class DayUsage
    {
        public Dictionary<string, int> PerChannel { get; } = new(StringComparer.Ordinal);

        public int Total { get; set; }
    }
}
