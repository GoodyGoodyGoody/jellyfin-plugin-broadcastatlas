using System;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.BroadcastAtlas.Core;

/// <summary>
/// Validates playlist <c>tvg-id</c> attributes against Broadcast Atlas and iptv-org's
/// shared channel ID format (<c>Name.cc</c> or <c>Name.cc@Feed</c>), or the UUID
/// carried by Broadcast Atlas playlists. Unknown or non-public UUIDs are dropped by the server.
/// Blank IDs, numeric cable numbers, internal <c>m3u_</c> hashes and URLs are unmatched.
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

    private static readonly Regex UuidPattern = new(
        @"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Normalizes a raw <c>tvg-id</c> string to an iptv-org channel ID or UUID,
    /// or returns <c>null</c> when the value is missing or unsupported.
    /// </summary>
    /// <param name="raw">Raw <c>tvg-id</c> from an M3U playlist or tuner channel.</param>
    /// <returns>Trimmed playlist channel ID, or <c>null</c> if unmatched.</returns>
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

        if (UuidPattern.IsMatch(value))
        {
            return value;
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

        // iptv-org channel IDs carry a 2-letter country suffix after the final dot (e.g. DW.de@English).
        var suffix = baseChannel.AsSpan(dotIndex + 1);
        if (suffix.Length != 2 || !char.IsAsciiLetter(suffix[0]) || !char.IsAsciiLetter(suffix[1]))
        {
            return null;
        }

        return value;
    }
}
