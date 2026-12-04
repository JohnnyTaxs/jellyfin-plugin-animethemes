using System;
using System.Net.Http.Headers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeThemes;

/// <inheritdoc />
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<AnimeThemesDownloader>();

        var productHeader = new ProductInfoHeaderValue(
            "jf-plugin-animethemes",
            applicationHost.ApplicationVersionString);

        // API queries are small: each attempt gets 30 seconds, and the client's timeout leaves room for the
        // retries with their backoff and a Retry-After of up to two minutes.
        serviceCollection
            .AddHttpClient("AnimeThemes", c =>
            {
                c.BaseAddress = new Uri(AnimeThemesApi.BaseAddress);
                c.Timeout = TimeSpan.FromMinutes(10);
                c.DefaultRequestHeaders.UserAgent.Add(productHeader);
            })
            .AddHttpMessageHandler(sp => new PollyResilienceHandler(
                sp.GetRequiredService<ILogger<PollyResilienceHandler>>(),
                attemptTimeout: TimeSpan.FromSeconds(30)));

        // Media files can be large, so this client gets a generous timeout and no per-attempt limit.
        serviceCollection
            .AddHttpClient(AnimeThemesDownloader.DownloadClientName, c =>
            {
                c.Timeout = TimeSpan.FromMinutes(30);
                c.DefaultRequestHeaders.UserAgent.Add(productHeader);
            })
            .AddHttpMessageHandler(sp => new PollyResilienceHandler(sp.GetRequiredService<ILogger<PollyResilienceHandler>>()));
    }
}
