using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.BroadcastAtlas.Core;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.BroadcastAtlas.Services;

/// <summary>
/// Background hosted service that listens to Jellyfin's Live TV playback events,
/// counts whole minutes of real playback per iptv-org channel, and sends finished
/// hourly batches to Broadcast Atlas (<c>POST /api/v1/report</c>).
/// </summary>
public sealed class RatingsHostedService : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(15);

    private readonly ISessionManager _sessionManager;
    private readonly M3uChannelResolver _channelResolver;
    private readonly PluginSettingsAdapter _settings;
    private readonly BroadcastAtlasReportClient _reportClient;
    private readonly PlaybackAccumulator _accumulator = new();
    private readonly byte[] _ephemeralSalt = RandomNumberGenerator.GetBytes(32);
    private readonly int _testWindowMinutes;

    /// <summary>
    /// Initializes a new instance of the <see cref="RatingsHostedService"/> class.
    /// </summary>
    /// <param name="sessionManager">Jellyfin session manager.</param>
    /// <param name="channelResolver">M3U <c>tvg-id</c> resolver.</param>
    /// <param name="settings">Plugin settings adapter.</param>
    /// <param name="reportClient">Broadcast Atlas HTTP report client.</param>
    public RatingsHostedService(
        ISessionManager sessionManager,
        M3uChannelResolver channelResolver,
        PluginSettingsAdapter settings,
        BroadcastAtlasReportClient reportClient)
    {
        _sessionManager = sessionManager;
        _channelResolver = channelResolver;
        _settings = settings;
        _reportClient = reportClient;
        _testWindowMinutes = ReadTestWindowMinutes();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SyncConfiguration();

        _sessionManager.PlaybackStart += OnPlaybackStartOrProgress;
        _sessionManager.PlaybackProgress += OnPlaybackStartOrProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;

        try
        {
            using var timer = new PeriodicTimer(TickInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await StepAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal server shutdown.
        }
        finally
        {
            _sessionManager.PlaybackStart -= OnPlaybackStartOrProgress;
            _sessionManager.PlaybackProgress -= OnPlaybackStartOrProgress;
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        }
    }

    private static int ReadTestWindowMinutes()
    {
        var raw = Environment.GetEnvironmentVariable("BATLAS_TEST_INTERVAL_MINUTES");
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
        {
            return Math.Clamp(minutes, 1, 60);
        }

        return 60;
    }

    private void SyncConfiguration()
    {
        _accumulator.Configure(_settings.Enabled, _settings.TestMode, _testWindowMinutes, DateTimeOffset.UtcNow);
    }

    private string EphemeralKey(string? rawId)
    {
        if (string.IsNullOrEmpty(rawId))
        {
            return string.Empty;
        }

        // Hash with a per-process random key so even ephemeral memory never holds raw session identifiers.
        var bytes = HMACSHA256.HashData(_ephemeralSalt, Encoding.UTF8.GetBytes(rawId));
        return Convert.ToHexString(bytes);
    }

    private void OnPlaybackStartOrProgress(object? sender, PlaybackProgressEventArgs e)
    {
        // Only Live TV channels are ever inspected; movies, shows, music and recordings are ignored.
        if (e.Item is not LiveTvChannel liveChannel)
        {
            return;
        }

        SyncConfiguration();
        if (!_settings.Enabled)
        {
            return;
        }

        var sessionKey = EphemeralKey(e.Session?.Id);
        if (sessionKey.Length == 0)
        {
            return;
        }

        var isPaused = e.IsPaused;
        var itemToken = EphemeralKey(liveChannel.Id.ToString("N"));

        _ = Task.Run(async () =>
        {
            try
            {
                var iptvOrgId = await _channelResolver.ResolveIptvOrgIdAsync(liveChannel, CancellationToken.None).ConfigureAwait(false);
                var newlySkipped = _accumulator.OnPlaybackEvent(
                    ephemeralSessionKey: sessionKey,
                    iptvOrgChannelId: iptvOrgId,
                    unmatchedItemToken: itemToken,
                    isPaused: isPaused,
                    now: DateTimeOffset.UtcNow);

                if (newlySkipped)
                {
                    _settings.Update(u => u.AddUnmatchedChannelsSkipped = 1);
                }
            }
            catch (Exception)
            {
                // Fail silently; playback monitoring must never affect Jellyfin streaming.
            }
        });
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Item is not LiveTvChannel)
        {
            return;
        }

        var sessionKey = EphemeralKey(e.Session?.Id);
        if (sessionKey.Length == 0)
        {
            return;
        }

        _accumulator.OnPlaybackStopped(sessionKey, DateTimeOffset.UtcNow);
    }

    private async Task StepAsync(CancellationToken stoppingToken)
    {
        SyncConfiguration();
        var now = DateTimeOffset.UtcNow;
        _accumulator.Tick(now);

        if (!_reportClient.CanSend(now))
        {
            return;
        }

        var batch = _accumulator.DrainFinishedReport(now);
        if (batch is null)
        {
            return;
        }

        await _reportClient.SendBatchAsync(batch, now, stoppingToken).ConfigureAwait(false);
    }
}
