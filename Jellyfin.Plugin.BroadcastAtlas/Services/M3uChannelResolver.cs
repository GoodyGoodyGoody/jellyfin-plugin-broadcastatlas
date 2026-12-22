using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.BroadcastAtlas.Core;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BroadcastAtlas.Services;

/// <summary>
/// Resolves a played Jellyfin <see cref="LiveTvChannel"/> to its playlist <c>tvg-id</c>
/// by combining Jellyfin's M3U <see cref="ITunerHost"/> channel metadata with direct
/// parsing of the configured M3U playlist(s). Channels without an iptv-org ID or UUID
/// resolve to <c>null</c> and are skipped locally.
/// </summary>
public sealed class M3uChannelResolver
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);

    private readonly IServerConfigurationManager _configManager;
    private readonly IEnumerable<ITunerHost> _tunerHosts;
    private readonly HttpClient _httpClient;
    private readonly ILogger<M3uChannelResolver> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private CachedSnapshot? _snapshot;

    /// <summary>
    /// Initializes a new instance of the <see cref="M3uChannelResolver"/> class.
    /// </summary>
    /// <param name="configManager">Jellyfin server configuration manager.</param>
    /// <param name="tunerHosts">Registered Live TV tuner hosts.</param>
    /// <param name="http">The plugin's HTTP client, for remote M3U URLs.</param>
    /// <param name="logger">Logger instance.</param>
    public M3uChannelResolver(
        IServerConfigurationManager configManager,
        IEnumerable<ITunerHost> tunerHosts,
        PluginHttp http,
        ILogger<M3uChannelResolver> logger)
    {
        _configManager = configManager;
        _tunerHosts = tunerHosts;
        _httpClient = http.Client;
        _logger = logger;
    }

    /// <summary>
    /// Resolves a <see cref="LiveTvChannel"/> to a validated iptv-org channel ID,
    /// or returns <c>null</c> when the channel has no reportable playlist ID.
    /// </summary>
    /// <param name="channel">The Live TV channel item being played.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The channel's iptv-org ID or UUID, or <c>null</c> if unmatched.</returns>
    public async Task<string?> ResolveIptvOrgIdAsync(LiveTvChannel channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);

        var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

        ChannelInfo? tunerChannel = null;
        if (!string.IsNullOrWhiteSpace(channel.ExternalId))
        {
            snapshot.TunerChannelsById.TryGetValue(channel.ExternalId, out tunerChannel);
        }

        // If a newly added channel isn't in our cached tuner map yet, refresh once.
        if (tunerChannel is null && !string.IsNullOrWhiteSpace(channel.ExternalId) && DateTimeOffset.UtcNow - snapshot.LoadedAtUtc > TimeSpan.FromSeconds(30))
        {
            snapshot = await GetSnapshotAsync(cancellationToken, forceRefresh: true).ConfigureAwait(false);
            snapshot.TunerChannelsById.TryGetValue(channel.ExternalId, out tunerChannel);
        }

        var streamPath = !string.IsNullOrWhiteSpace(tunerChannel?.Path) ? tunerChannel.Path : channel.Path;
        var channelName = !string.IsNullOrWhiteSpace(tunerChannel?.Name) ? tunerChannel.Name : channel.Name;

        // 1. Direct M3U #EXTINF tvg-id match (authoritative: distinguishes missing tvg-id from a synthesized TunerChannelId).
        var m3uHit = snapshot.Playlists.Resolve(streamPath, channelName);
        if (m3uHit.FoundInPlaylist)
        {
            return m3uHit.IptvOrgId;
        }

        // 2. Fallback to Jellyfin's parsed TunerChannelId or ExternalId when validated as an iptv-org ID or UUID.
        var fromTuner = IptvOrgChannelId.Normalize(tunerChannel?.TunerChannelId);
        if (fromTuner is not null)
        {
            return fromTuner;
        }

        return IptvOrgChannelId.Normalize(channel.ExternalId);
    }

    private async Task<CachedSnapshot> GetSnapshotAsync(CancellationToken cancellationToken, bool forceRefresh = false)
    {
        var urls = ConfiguredM3uUrls();
        var signature = string.Join("\n", urls);
        var current = _snapshot;
        var now = DateTimeOffset.UtcNow;

        if (!forceRefresh
            && current is not null
            && string.Equals(current.UrlSignature, signature, StringComparison.Ordinal)
            && now - current.LoadedAtUtc < CacheTtl)
        {
            return current;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = _snapshot;
            now = DateTimeOffset.UtcNow;
            if (!forceRefresh
                && current is not null
                && string.Equals(current.UrlSignature, signature, StringComparison.Ordinal)
                && now - current.LoadedAtUtc < CacheTtl)
            {
                return current;
            }

            var parsedPlaylists = new List<ParsedM3uPlaylist>(urls.Count);
            foreach (var source in urls)
            {
                var content = await LoadM3uContentAsync(source, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    parsedPlaylists.Add(M3uPlaylistParser.Parse(content));
                }
            }

            var tunerChannels = new Dictionary<string, ChannelInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var host in _tunerHosts)
            {
                if (!string.Equals(host.Type, "m3u", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var list = await host.GetChannels(enableCache: true, cancellationToken).ConfigureAwait(false);
                    foreach (var item in list)
                    {
                        if (!string.IsNullOrWhiteSpace(item.Id))
                        {
                            tunerChannels[item.Id] = item;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("Could not query M3U tuner host channels for ratings mapping.");
                }
            }

            var built = new CachedSnapshot(
                LoadedAtUtc: DateTimeOffset.UtcNow,
                UrlSignature: signature,
                Playlists: M3uPlaylistParser.Combine(parsedPlaylists),
                TunerChannelsById: tunerChannels);
            _snapshot = built;
            return built;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private List<string> ConfiguredM3uUrls()
    {
        if (_configManager.GetConfiguration("livetv") is not LiveTvOptions options || options.TunerHosts is null)
        {
            return [];
        }

        return options.TunerHosts
            .Where(t => t is not null
                && string.Equals(t.Type, "m3u", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(t.Url))
            .Select(t => t.Url.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private async Task<string?> LoadM3uContentAsync(string urlOrPath, CancellationToken cancellationToken)
    {
        try
        {
            if (Uri.TryCreate(urlOrPath, UriKind.Absolute, out var uri)
                && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                using var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            var localPath = uri is { IsFile: true } ? uri.LocalPath : urlOrPath;
            if (File.Exists(localPath))
            {
                return await File.ReadAllTextAsync(localPath, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Could not read M3U playlist for ratings mapping.");
        }

        return null;
    }

    private sealed record CachedSnapshot(
        DateTimeOffset LoadedAtUtc,
        string UrlSignature,
        ParsedM3uPlaylist Playlists,
        Dictionary<string, ChannelInfo> TunerChannelsById);
}
