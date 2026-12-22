using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.BroadcastAtlas.Core;

/// <summary>
/// One parsed entry from an <c>#EXTM3U</c> playlist.
/// </summary>
/// <param name="StreamUrl">The stream URL line following <c>#EXTINF</c>.</param>
/// <param name="ChannelName">Display title after the comma (or <c>tvg-name</c> fallback).</param>
/// <param name="RawTvgId">Raw <c>tvg-id</c> attribute if present, else <c>null</c>.</param>
/// <param name="IptvOrgId">Validated iptv-org ID from <see cref="RawTvgId"/>, or <c>null</c> if unmatched.</param>
/// <param name="ChannelNumber">Optional <c>tvg-chno</c> / <c>channel-number</c> attribute.</param>
public sealed record M3uChannelEntry(
    string StreamUrl,
    string ChannelName,
    string? RawTvgId,
    string? IptvOrgId,
    string? ChannelNumber);

/// <summary>
/// Result of resolving a played Live TV channel against parsed M3U playlist data.
/// </summary>
/// <param name="FoundInPlaylist">True if the channel matched an entry in a parsed M3U playlist.</param>
/// <param name="IptvOrgId">Resolved iptv-org channel ID, or <c>null</c> when unmatched.</param>
public readonly record struct M3uLookupResult(bool FoundInPlaylist, string? IptvOrgId);

/// <summary>
/// Lookup index built from one or more M3U playlists configured in Jellyfin's M3U tuners.
/// </summary>
public sealed class ParsedM3uPlaylist
{
    private readonly List<M3uChannelEntry> _entries;
    private readonly Dictionary<(string Url, string Name), string?> _byUrlAndName = new();
    private readonly Dictionary<string, (string? Id, bool Ambiguous)> _byUrl = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Id, bool Ambiguous)> _byName = new(StringComparer.OrdinalIgnoreCase);

    internal ParsedM3uPlaylist(List<M3uChannelEntry> entries)
    {
        _entries = entries;
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.ChannelName))
            {
                _byUrlAndName[(entry.StreamUrl, entry.ChannelName.Trim())] = entry.IptvOrgId;
                AddCandidate(_byName, entry.ChannelName.Trim(), entry.IptvOrgId);
            }

            AddCandidate(_byUrl, entry.StreamUrl, entry.IptvOrgId);
        }
    }

    /// <summary>
    /// Gets all parsed entries in playlist order.
    /// </summary>
    public IReadOnlyList<M3uChannelEntry> Entries => _entries;

    /// <summary>
    /// Resolves a channel by its stream URL and/or display name.
    /// When an entry is found without a reportable <c>tvg-id</c> (iptv-org ID or UUID),
    /// <see cref="M3uLookupResult.FoundInPlaylist"/> is <c>true</c> and
    /// <see cref="M3uLookupResult.IptvOrgId"/> is <c>null</c> (explicitly unmatched).
    /// </summary>
    /// <param name="streamUrl">Channel stream URL (<c>ChannelInfo.Path</c>).</param>
    /// <param name="channelName">Channel display name.</param>
    /// <returns>The playlist lookup outcome.</returns>
    public M3uLookupResult Resolve(string? streamUrl, string? channelName)
    {
        var cleanUrl = streamUrl?.Trim();
        var cleanName = channelName?.Trim();

        if (!string.IsNullOrEmpty(cleanUrl) && !string.IsNullOrEmpty(cleanName))
        {
            if (_byUrlAndName.TryGetValue((cleanUrl, cleanName), out var exact))
            {
                return new M3uLookupResult(true, exact);
            }
        }

        if (!string.IsNullOrEmpty(cleanUrl) && _byUrl.TryGetValue(cleanUrl, out var urlHit) && !urlHit.Ambiguous)
        {
            return new M3uLookupResult(true, urlHit.Id);
        }

        if (!string.IsNullOrEmpty(cleanName) && _byName.TryGetValue(cleanName, out var nameHit) && !nameHit.Ambiguous)
        {
            return new M3uLookupResult(true, nameHit.Id);
        }

        return new M3uLookupResult(false, null);
    }

    private static void AddCandidate(Dictionary<string, (string? Id, bool Ambiguous)> map, string key, string? id)
    {
        if (!map.TryGetValue(key, out var existing))
        {
            map[key] = (id, false);
            return;
        }

        if (!string.Equals(existing.Id, id, StringComparison.Ordinal))
        {
            map[key] = (null, true);
        }
    }
}

/// <summary>
/// Dependency-free parser for <c>#EXTM3U</c> playlists used by Jellyfin's M3U Tuner.
/// </summary>
public static class M3uPlaylistParser
{
    private static readonly Regex AttributeRegex = new(
        @"([A-Za-z0-9_-]+)\s*=\s*(?:""([^""]*)""|'([^']*)')",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Parses M3U playlist text into a <see cref="ParsedM3uPlaylist"/> index.
    /// </summary>
    /// <param name="m3uContent">Raw M3U playlist contents.</param>
    /// <returns>Parsed playlist index.</returns>
    public static ParsedM3uPlaylist Parse(string? m3uContent)
    {
        var entries = new List<M3uChannelEntry>();
        if (string.IsNullOrWhiteSpace(m3uContent))
        {
            return new ParsedM3uPlaylist(entries);
        }

        using var reader = new StringReader(m3uContent);
        Dictionary<string, string>? pendingAttrs = null;
        string? pendingTitle = null;

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                (pendingAttrs, pendingTitle) = ParseExtInf(trimmed);
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                // Ignore #EXTM3U, #EXTVLCOPT, #KODIPROP, #EXTGRP and comment lines while keeping pending #EXTINF.
                continue;
            }

            if (pendingAttrs is not null)
            {
                pendingAttrs.TryGetValue("tvg-id", out var rawTvgId);
                pendingAttrs.TryGetValue("tvg-name", out var tvgName);
                if (!pendingAttrs.TryGetValue("tvg-chno", out var chno))
                {
                    pendingAttrs.TryGetValue("channel-number", out chno);
                }

                var displayName = !string.IsNullOrWhiteSpace(pendingTitle)
                    ? pendingTitle!
                    : (tvgName?.Trim() ?? string.Empty);

                entries.Add(new M3uChannelEntry(
                    StreamUrl: trimmed,
                    ChannelName: displayName,
                    RawTvgId: rawTvgId,
                    IptvOrgId: IptvOrgChannelId.Normalize(rawTvgId),
                    ChannelNumber: string.IsNullOrWhiteSpace(chno) ? null : chno.Trim()));

                pendingAttrs = null;
                pendingTitle = null;
            }
        }

        return new ParsedM3uPlaylist(entries);
    }

    /// <summary>
    /// Combines multiple parsed playlists into a single lookup index.
    /// </summary>
    /// <param name="playlists">Parsed playlists to merge.</param>
    /// <returns>Combined lookup index.</returns>
    public static ParsedM3uPlaylist Combine(IEnumerable<ParsedM3uPlaylist> playlists)
    {
        var combined = new List<M3uChannelEntry>();
        foreach (var playlist in playlists)
        {
            combined.AddRange(playlist.Entries);
        }

        return new ParsedM3uPlaylist(combined);
    }

    private static (Dictionary<string, string> Attributes, string Title) ParseExtInf(string extInfLine)
    {
        var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Find the first comma outside quotes separating #EXTINF attributes from the channel title.
        var inDouble = false;
        var inSingle = false;
        var commaIndex = -1;
        for (var i = "#EXTINF:".Length; i < extInfLine.Length; i++)
        {
            var c = extInfLine[i];
            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
            }
            else if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (c == ',' && !inDouble && !inSingle)
            {
                commaIndex = i;
                break;
            }
        }

        var headerPart = commaIndex >= 0 ? extInfLine[..commaIndex] : extInfLine;
        var titlePart = commaIndex >= 0 && commaIndex + 1 < extInfLine.Length
            ? extInfLine[(commaIndex + 1)..].Trim()
            : string.Empty;

        foreach (Match match in AttributeRegex.Matches(headerPart))
        {
            var key = match.Groups[1].Value;
            var val = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
            attrs[key] = val;
        }

        return (attrs, titlePart);
    }
}
