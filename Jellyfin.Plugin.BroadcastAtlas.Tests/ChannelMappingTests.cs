using Jellyfin.Plugin.BroadcastAtlas.Core;

namespace Jellyfin.Plugin.BroadcastAtlas.Tests;

public class ChannelMappingTests
{
    private const string Playlist =
        "#EXTM3U x-tvg-url=\"https://broadcastatlas.com/guide.xml\"\n" +
        "# Built by Broadcast Atlas\n" +
        "#EXTINF:-1 tvg-id=\"DWNews.de@SD\" tvg-logo=\"https://example.com/dw.png\" group-title=\"News\",DW News\n" +
        "https://a.example/dw/index.m3u8\n" +
        "#EXTINF:-1 tvg-id=\"\" ,No Id Channel\n" +
        "https://b.example/x.m3u8\n" +
        "#EXTINF:-1 tvg-id=\"c3a9f2e0-1111-4222-8333-944455556666\",A channel with only our own ID\n" +
        "https://c.example/y.m3u8\n" +
        "#EXTINF:-1 tvg-id=\"BBCNews.uk\" group-title=\"News, World\",BBC News, London\r\n" +
        "#EXTVLCOPT:http-user-agent=Mozilla/5.0\r\n" +
        "https://d.example/bbc.m3u8\r\n" +
        "#EXTINF:-1 tvg-id=\"Same.us\",Twin\n" +
        "https://e.example/1.m3u8\n" +
        "#EXTINF:-1 tvg-id=\"Other.us\",Twin\n" +
        "https://e.example/2.m3u8\n";

    [Theory]
    [InlineData("DWNews.de", "DWNews.de")]
    [InlineData("DWNews.de@SD", "DWNews.de@SD")]
    [InlineData("  BBCNews.uk@HD ", "BBCNews.uk@HD")]
    [InlineData("France24.fr@English", "France24.fr@English")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("1234", null)]
    [InlineData("m3u_8f3a9c", null)]
    [InlineData("c3a9f2e0-1111-4222-8333-944455556666", "c3a9f2e0-1111-4222-8333-944455556666")]
    [InlineData(" C3A9F2E0-1111-4222-8333-944455556666 ", "C3A9F2E0-1111-4222-8333-944455556666")]
    [InlineData("c3a9f2e0-1111-4222-8333-94445555666", null)]
    [InlineData("{c3a9f2e0-1111-4222-8333-944455556666}", null)]
    [InlineData("https://a.example/dw.m3u8", null)]
    [InlineData("DWNews.deu", null)]
    [InlineData("DW News.de", null)]
    [InlineData(".de", null)]
    public void PlaylistIptvOrgIdsAndUuidsAreAccepted(string? raw, string? expected)
    {
        Assert.Equal(expected, IptvOrgChannelId.Normalize(raw));
    }

    [Fact]
    public void ReadsTvgIdsFromThePlaylist()
    {
        var parsed = M3uPlaylistParser.Parse(Playlist);
        Assert.Equal(6, parsed.Entries.Count);
        Assert.Equal("DW News", parsed.Entries[0].ChannelName);
        Assert.Equal("DWNews.de@SD", parsed.Entries[0].IptvOrgId);
        Assert.Equal("BBC News, London", parsed.Entries[3].ChannelName);
        Assert.Equal("https://d.example/bbc.m3u8", parsed.Entries[3].StreamUrl);
        Assert.Equal("BBCNews.uk", parsed.Entries[3].IptvOrgId);
    }

    [Fact]
    public void MapsAPlayedChannelByStreamAndName()
    {
        var parsed = M3uPlaylistParser.Parse(Playlist);
        Assert.Equal(new M3uLookupResult(true, "DWNews.de@SD"), parsed.Resolve("https://a.example/dw/index.m3u8", "DW News"));
        Assert.Equal(new M3uLookupResult(true, "DWNews.de@SD"), parsed.Resolve("https://a.example/dw/index.m3u8", "Renamed in Jellyfin"));
        Assert.Equal(new M3uLookupResult(true, "BBCNews.uk"), parsed.Resolve(null, "BBC News, London"));

        // Missing IDs stay unmatched; the playlist's UUID is reportable as it is.
        Assert.Equal(new M3uLookupResult(true, null), parsed.Resolve("https://b.example/x.m3u8", "No Id Channel"));
        Assert.Equal(new M3uLookupResult(true, "c3a9f2e0-1111-4222-8333-944455556666"), parsed.Resolve("https://c.example/y.m3u8", null));

        // Two entries share a name: the name alone decides nothing, the stream does.
        Assert.Equal(new M3uLookupResult(false, null), parsed.Resolve(null, "Twin"));
        Assert.Equal(new M3uLookupResult(true, "Other.us"), parsed.Resolve("https://e.example/2.m3u8", "Twin"));

        Assert.Equal(new M3uLookupResult(false, null), parsed.Resolve("https://nowhere.example/z.m3u8", "Unknown"));
    }

    [Fact]
    public void CombinesSeveralPlaylists()
    {
        var combined = M3uPlaylistParser.Combine(new[]
        {
            M3uPlaylistParser.Parse(Playlist),
            M3uPlaylistParser.Parse("#EXTM3U\n#EXTINF:-1 tvg-id=\"Arte.fr\",Arte\nhttps://f.example/arte.m3u8\n"),
        });
        Assert.Equal(new M3uLookupResult(true, "Arte.fr"), combined.Resolve("https://f.example/arte.m3u8", "Arte"));
        Assert.Equal(new M3uLookupResult(true, "DWNews.de@SD"), combined.Resolve("https://a.example/dw/index.m3u8", null));
        Assert.Empty(M3uPlaylistParser.Parse(null).Entries);
    }
}
