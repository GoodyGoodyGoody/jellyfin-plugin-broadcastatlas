using System;
using System.Net.Http;
using Jellyfin.Plugin.BroadcastAtlas.Core;
using Jellyfin.Plugin.BroadcastAtlas.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.BroadcastAtlas;

/// <summary>
/// Registers Broadcast Atlas Ratings background services with Jellyfin's dependency injection container.
/// Only this plugin's own types are registered: a bare <see cref="HttpClient"/> would replace whatever
/// other parts of Jellyfin resolve for that type, so the client is wrapped in <see cref="PluginHttp"/>.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<PluginHttp>();
        serviceCollection.AddSingleton<PluginSettingsAdapter>();
        serviceCollection.AddSingleton<M3uChannelResolver>();
        serviceCollection.AddSingleton(sp => new BroadcastAtlasReportClient(
            sp.GetRequiredService<PluginHttp>().Client,
            sp.GetRequiredService<PluginSettingsAdapter>(),
            Plugin.ReportAppName,
            PluginHttp.PluginVersion,
            Environment.GetEnvironmentVariable("BATLAS_API_BASE_URL")));
        serviceCollection.AddHostedService<RatingsHostedService>();
    }
}

/// <summary>
/// The plugin's own HTTP client: no cookies, short timeouts, a plain user agent naming the plugin.
/// </summary>
public sealed class PluginHttp : IDisposable
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginHttp"/> class.
    /// </summary>
    public PluginHttp()
    {
        Client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            UseCookies = false,
            MaxAutomaticRedirections = 3,
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
            // Big world playlists are a few MB; nothing we read is larger than this.
            MaxResponseContentBufferSize = 64L * 1024 * 1024,
        };
        Client.DefaultRequestHeaders.UserAgent.ParseAdd(Plugin.ReportAppName + "/" + PluginVersion);
    }

    /// <summary>
    /// Gets the plugin's version as reported to Broadcast Atlas (four parts, e.g. <c>1.0.0.0</c>).
    /// </summary>
    public static string PluginVersion => typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

    /// <summary>
    /// Gets the HTTP client.
    /// </summary>
    public HttpClient Client { get; }

    /// <inheritdoc />
    public void Dispose() => Client.Dispose();
}
