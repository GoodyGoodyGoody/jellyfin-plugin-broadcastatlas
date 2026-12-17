using System;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.BroadcastAtlas.Core;

/// <summary>
/// Validates playlist <c>tvg-id</c> attributes against Broadcast Atlas and iptv-org's
/// shared channel ID format (<c>Name.cc</c> or <c>Name.cc@Feed</c>).
/// Non-iptv-org values (blank IDs, numeric cable numbers, internal <c>m3u_</c> hashes,
/// UUID fallbacks, or URLs) return <c>null</c> so they are skipped locally as unmatched.
/// </summary>
public static partial class IptvOrgChannelId
{
    /// <summary>
    /// Maximum channel identifier length accepted by <c>POST /api/v1/report</c>.
    /// </summary>
    public const int MaxLength = 200;

    // Matches Broadcast Atlas's public API iptv-org rule (lib/public-api/params.ts):
    // ^([A-Za-z0-9][A-Za-z0-9_.+-]{0,119})(?:@([A-Za-z0-9_.+-]{1,60}))?$ with a dot in group 1.
    private static readonly Regex Pattern = new(
        @"^([A-Za-z0-9][A-Za-z0-9_.+-]{0,119})(?:@([A-Za-z0-9_.+-]{1,60}))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Normalizes a raw <c>tvg-id</c> string to a valid iptv-org channel ID,
    /// or returns <c>null</c> when the value is missing or not an iptv-org ID.
    /// </summary>
    /// <param name="raw">Raw <c>tvg-id</c> from an M3U playlist or tuner channel.</param>
    /// <returns>Trimmed iptv-org channel ID, or <c>null</c> if unmatched.</returns>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        if (value.Length > MaxLength)
        {
            return null;
        }

        if (value.StartsWith("m3u_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = Pattern.Match(value);
        if (!match.Success)
        {
            return null;
        }

        var baseChannel = match.Groups[1].Value;
        var dotIndex = baseChannel.LastIndexOf('.');
        if (dotIndex <= 0 || dotIndex >= baseChannel.Length - 1)
        {
            return null;
        }

        // iptv-org channel IDs carry a 2-letter country suffix after the final dot (e.g. DWNews.de).
        var suffix = baseChannel.AsSpan(dotIndex + 1);
        if (suffix.Length != 2 || !char.IsAsciiLetter(suffix[0]) || !char.IsAsciiLetter(suffix[1]))
        {
            return null;
        }

        return value;
    }
}
