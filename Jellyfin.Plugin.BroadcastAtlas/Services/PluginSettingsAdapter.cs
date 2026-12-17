using System;
using Jellyfin.Plugin.BroadcastAtlas.Configuration;
using Jellyfin.Plugin.BroadcastAtlas.Core;

namespace Jellyfin.Plugin.BroadcastAtlas.Services;

/// <summary>
/// Thread-safe adapter connecting <see cref="Plugin.Instance"/> configuration
/// to <see cref="IReportSettingsSnapshot"/>.
/// </summary>
public sealed class PluginSettingsAdapter : IReportSettingsSnapshot
{
    private readonly object _gate = new();

    /// <inheritdoc />
    public bool Enabled => Current?.Enabled ?? false;

    /// <inheritdoc />
    public bool TestMode => Current?.TestMode ?? false;

    /// <inheritdoc />
    public string ReportingKey => Current?.ReportingKey ?? string.Empty;

    /// <inheritdoc />
    public string TestKey => Current?.TestKey ?? string.Empty;

    /// <inheritdoc />
    public bool KeyBlocked => Current?.KeyBlocked ?? false;

    private static PluginConfiguration? Current => Plugin.Instance?.Configuration;

    /// <inheritdoc />
    public void Update(Action<ReportSettingsUpdate> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (_gate)
        {
            var plugin = Plugin.Instance;
            if (plugin is null)
            {
                return;
            }

            var config = plugin.Configuration;
            var patch = new ReportSettingsUpdate();
            mutate(patch);

            if (patch.ReportingKey is not null)
            {
                config.ReportingKey = patch.ReportingKey;
            }

            if (patch.TestKey is not null)
            {
                config.TestKey = patch.TestKey;
            }

            if (patch.KeyBlocked.HasValue)
            {
                config.KeyBlocked = patch.KeyBlocked.Value;
            }

            if (patch.LastReportTimeUtc is not null)
            {
                config.LastReportTimeUtc = patch.LastReportTimeUtc;
            }

            if (patch.LastReportResult is not null)
            {
                config.LastReportResult = patch.LastReportResult;
            }

            if (patch.AddUnmatchedChannelsSkipped is long added && added > 0)
            {
                config.UnmatchedChannelsSkipped += added;
            }

            plugin.SaveConfiguration();
        }
    }
}
