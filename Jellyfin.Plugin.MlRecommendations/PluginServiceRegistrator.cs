using Jellyfin.Plugin.MlRecommendations.Library;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.MlRecommendations;

/// <summary>
/// Registers the plugin's shared services. Providers and scheduled tasks are created by Jellyfin
/// through constructor injection, so the trained model has to live in a singleton they all share.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<LibraryDocumentReader>();
        serviceCollection.AddSingleton<UserHistoryReader>();
        serviceCollection.AddSingleton<RecommendationService>();
    }
}
