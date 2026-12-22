using System;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.BroadcastAtlas.Core;

namespace Jellyfin.Plugin.BroadcastAtlas.Tests;

public class PlaybackAccumulatorTests
{
    private const string Dw = "DWNews.de@SD";

    private static DateTimeOffset At(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>Plays like a Jellyfin client: a progress event every 10 seconds from <paramref name="from"/> to <paramref name="to"/>.</summary>
    private static void Play(PlaybackAccumulator acc, string session, string? channel, DateTimeOffset from, DateTimeOffset to, bool paused = false)
    {
        for (var t = from; t < to; t = t.AddSeconds(10))
        {
            acc.OnPlaybackEvent(session, channel, "token-" + session, paused, t);
        }

        acc.OnPlaybackEvent(session, channel, "token-" + session, paused, to);
    }

    [Fact]
    public void CountsOnlyRealPlaybackInWholeMinutes()
    {
        var acc = new PlaybackAccumulator();
        var t0 = At("2026-12-16T10:00:00Z");
        Play(acc, "s1", Dw, t0, t0.AddMinutes(5).AddSeconds(30));
        Play(acc, "s1", Dw, t0.AddMinutes(5).AddSeconds(30), t0.AddMinutes(30), paused: true);
        Play(acc, "s1", Dw, t0.AddMinutes(30), t0.AddMinutes(40).AddSeconds(10));
        acc.OnPlaybackStopped("s1", t0.AddMinutes(40).AddSeconds(10));
        // Stopped: nothing more counts, even long after.
        var batch = acc.DrainFinishedReport(At("2026-12-16T11:00:05Z"));

        Assert.NotNull(batch);
        Assert.Equal(At("2026-12-16T10:00:00Z"), batch!.PeriodStartUtc);
        Assert.Equal(At("2026-12-16T11:00:00Z"), batch.PeriodEndUtc);
        var entry = Assert.Single(batch.Entries);
        Assert.Equal(Dw, entry.Channel);
        Assert.Equal(15, entry.Minutes); // 5.5 + 10 min 10 s = 15 min 40 s, whole minutes only
    }

    [Fact]
    public void SplitsPlaybackAcrossHourBoundariesWithoutOverlap()
    {
        var acc = new PlaybackAccumulator();
        Play(acc, "s1", Dw, At("2026-12-16T10:50:00Z"), At("2026-12-16T11:00:30Z"));

        var first = acc.DrainFinishedReport(At("2026-12-16T11:00:30Z"));
        Assert.NotNull(first);
        Assert.Equal(At("2026-12-16T11:00:00Z"), first!.PeriodEndUtc);
        Assert.Equal(10, Assert.Single(first.Entries).Minutes);

        // The open hour is never sent early, and a finished hour never twice.
        Assert.Null(acc.DrainFinishedReport(At("2026-12-16T11:10:00Z")));

        Play(acc, "s1", Dw, At("2026-12-16T11:00:30Z"), At("2026-12-16T11:20:00Z"));
        acc.OnPlaybackStopped("s1", At("2026-12-16T11:20:00Z"));
        var second = acc.DrainFinishedReport(At("2026-12-16T12:00:01Z"));
        Assert.NotNull(second);
        Assert.Equal(At("2026-12-16T11:00:00Z"), second!.PeriodStartUtc);
        Assert.Equal(At("2026-12-16T12:00:00Z"), second.PeriodEndUtc);
        Assert.Equal(20, Assert.Single(second.Entries).Minutes);
    }

    [Fact]
    public void AClientThatVanishesCountsOnlyUntilItsLastCheckIn()
    {
        var acc = new PlaybackAccumulator();
        Play(acc, "s1", Dw, At("2026-12-16T10:00:00Z"), At("2026-12-16T10:03:00Z"));
        // No PlaybackStopped, no more progress: the tab was closed.
        var batch = acc.DrainFinishedReport(At("2026-12-16T11:05:00Z"));
        Assert.Equal(3, Assert.Single(batch!.Entries).Minutes);
    }

    [Fact]
    public void ChannelsWithoutAReportableIdAreSkippedAndOnlyCounted()
    {
        var acc = new PlaybackAccumulator();
        var t0 = At("2026-12-16T10:00:00Z");
        Assert.True(acc.OnPlaybackEvent("s1", "1234", "item-a", false, t0));
        Assert.False(acc.OnPlaybackEvent("s1", "1234", "item-a", false, t0.AddSeconds(10)));
        Assert.True(acc.OnPlaybackEvent("s1", null, "item-b", false, t0.AddSeconds(20)));
        for (var t = t0.AddSeconds(30); t <= t0.AddMinutes(30); t = t.AddSeconds(10))
        {
            Assert.False(acc.OnPlaybackEvent("s1", null, "item-b", false, t));
        }

        Assert.Equal(2, acc.UnmatchedPlaysSkipped);
        Assert.Null(acc.DrainFinishedReport(At("2026-12-16T11:00:01Z")));
    }

    [Theory]
    [InlineData("c3a9f2e0-1111-4222-8333-944455556666")]
    [InlineData("C3A9F2E0-1111-4222-8333-944455556666")]
    public void CountsPlaylistUuidPlayback(string channel)
    {
        var acc = new PlaybackAccumulator();
        var start = At("2026-12-16T10:00:00Z");
        Play(acc, "radio", channel, start, start.AddMinutes(3));
        acc.OnPlaybackStopped("radio", start.AddMinutes(3));
        var entry = Assert.Single(acc.DrainFinishedReport(start.AddHours(1))!.Entries);
        Assert.Equal(channel, entry.Channel);
        Assert.Equal(3, entry.Minutes);
        Assert.Equal(0, acc.UnmatchedPlaysSkipped);
    }

    [Fact]
    public void SwitchingOffStopsCountingAndDropsUnsentMinutes()
    {
        var acc = new PlaybackAccumulator();
        Play(acc, "s1", Dw, At("2026-12-16T10:00:00Z"), At("2026-12-16T10:30:00Z"));
        acc.Configure(enabled: false, testMode: false);
        Play(acc, "s1", Dw, At("2026-12-16T10:30:00Z"), At("2026-12-16T10:50:00Z"));
        Assert.Null(acc.DrainFinishedReport(At("2026-12-16T11:00:01Z")));
    }

    [Fact]
    public void SwitchingTestModeNeverSendsLiveMinutesAsTestOrTheOtherWay()
    {
        var acc = new PlaybackAccumulator();
        Play(acc, "s1", Dw, At("2026-12-16T10:00:00Z"), At("2026-12-16T10:30:00Z"));
        acc.Configure(enabled: true, testMode: true, testWindowMinutes: 60, now: At("2026-12-16T10:30:00Z"));
        Play(acc, "s1", Dw, At("2026-12-16T10:30:00Z"), At("2026-12-16T10:40:00Z"));
        acc.OnPlaybackStopped("s1", At("2026-12-16T10:40:00Z"));
        var batch = acc.DrainFinishedReport(At("2026-12-16T11:00:01Z"));
        Assert.Equal(10, Assert.Single(batch!.Entries).Minutes);
    }

    [Fact]
    public void TestModeCanUseAShortReportInterval()
    {
        var acc = new PlaybackAccumulator();
        acc.Configure(enabled: true, testMode: true, testWindowMinutes: 1, now: At("2026-12-16T10:00:00Z"));
        Play(acc, "s1", Dw, At("2026-12-16T10:00:00Z"), At("2026-12-16T10:02:30Z"));
        acc.OnPlaybackStopped("s1", At("2026-12-16T10:02:30Z"));
        var batch = acc.DrainFinishedReport(At("2026-12-16T10:03:00Z"));
        Assert.Equal(At("2026-12-16T10:00:00Z"), batch!.PeriodStartUtc);
        Assert.Equal(At("2026-12-16T10:03:00Z"), batch.PeriodEndUtc);
        Assert.Equal(2, Assert.Single(batch.Entries).Minutes);

        // Live mode ignores a short interval: always whole hours.
        var live = new PlaybackAccumulator();
        live.Configure(enabled: true, testMode: false, testWindowMinutes: 1);
        Play(live, "s1", Dw, At("2026-12-16T10:00:00Z"), At("2026-12-16T10:02:30Z"));
        Assert.Null(live.DrainFinishedReport(At("2026-12-16T10:03:00Z")));
    }

    [Fact]
    public void MinutesNeverExceedThePeriodEvenWithManyViewers()
    {
        var acc = new PlaybackAccumulator();
        Play(acc, "a", Dw, At("2026-12-16T10:00:00Z"), At("2026-12-16T11:00:00Z"));
        Play(acc, "b", Dw, At("2026-12-16T10:00:00Z"), At("2026-12-16T11:00:00Z"));
        var batch = acc.DrainFinishedReport(At("2026-12-16T11:00:01Z"));
        Assert.Equal(60, Assert.Single(batch!.Entries).Minutes);
    }

    [Fact]
    public void SendsTheTop100AndKeepsToTheDailyLimits()
    {
        var acc = new PlaybackAccumulator(TimeSpan.FromHours(2));
        var t0 = At("2026-12-16T10:00:00Z");
        for (var i = 0; i < 150; i++)
        {
            var channel = "Channel" + i.ToString(CultureInfo.InvariantCulture) + ".us";
            acc.OnPlaybackEvent("s" + i.ToString(CultureInfo.InvariantCulture), channel, null, false, t0);
            acc.OnPlaybackStopped("s" + i.ToString(CultureInfo.InvariantCulture), t0.AddMinutes(1 + (i % 59)));
        }

        var batch = acc.DrainFinishedReport(At("2026-12-16T11:00:01Z"));
        Assert.Equal(100, batch!.Entries.Count);
        Assert.Equal(batch.Entries.OrderByDescending(e => e.Minutes).Select(e => e.Minutes), batch.Entries.Select(e => e.Minutes));

        // 80 channels x 60 minutes = 4,800 in one hour: the household's 4,320 a day is the most sent.
        var busy = new PlaybackAccumulator(TimeSpan.FromHours(2));
        for (var i = 0; i < 80; i++)
        {
            var key = "s" + i.ToString(CultureInfo.InvariantCulture);
            busy.OnPlaybackEvent(key, "Busy" + i.ToString(CultureInfo.InvariantCulture) + ".us", null, false, t0);
            busy.OnPlaybackStopped(key, t0.AddHours(1));
        }

        var capped = busy.DrainFinishedReport(At("2026-12-16T11:00:01Z"));
        Assert.Equal(PlaybackAccumulator.MaxTotalMinutesPerUtcDay, capped!.Entries.Sum(e => e.Minutes));
    }

    [Fact]
    public void AReportCoversAtMost24Hours()
    {
        var acc = new PlaybackAccumulator();
        var start = At("2026-12-15T04:00:00Z");
        for (var t = start; t <= start.AddHours(30); t = t.AddMinutes(1))
        {
            acc.OnPlaybackEvent("s1", Dw, null, false, t);
        }

        var batch = acc.DrainFinishedReport(start.AddHours(30).AddSeconds(5));
        Assert.NotNull(batch);
        Assert.Equal(TimeSpan.FromHours(24), batch!.PeriodEndUtc - batch.PeriodStartUtc);
        Assert.Equal(start.AddHours(30), batch.PeriodEndUtc);
        Assert.True(Assert.Single(batch.Entries).Minutes <= PlaybackAccumulator.MaxChannelMinutesPerUtcDay);
    }
}
