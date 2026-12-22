using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.BroadcastAtlas.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.BroadcastAtlas;

/// <summary>
/// Main entry point for the Broadcast Atlas Ratings Jellyfin plugin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Stable GUID identifying this plugin in Jellyfin and in manifest.json.
    /// </summary>
    public const string PluginGuidString = "8b4c9a12-6d3e-4f8b-9c21-7e5a3f10d334";

    /// <summary>
    /// Application name reported to Broadcast Atlas's report-back API.
    /// </summary>
    public const string ReportAppName = "jellyfin-plugin-broadcastatlas";

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin application paths.</param>
    /// <param name="xmlSerializer">Jellyfin XML configuration serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>
    /// Gets the active singleton plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Broadcast Atlas Ratings";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(PluginGuidString);

    /// <inheritdoc />
    public override string Description =>
        "Counts anonymous Live TV viewing minutes per channel (matched by the playlist's tvg-id) in Broadcast Atlas's open TV ratings.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    GetType().Namespace)
            }
        ];
    }
}
