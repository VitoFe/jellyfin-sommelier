namespace Jellyfin.Plugin.MlRecommendations.Providers;

/// <summary>
/// Provider names shown in the library settings.
/// </summary>
internal static class ProviderNames
{
    /// <summary>
    /// The similar-items provider name. Jellyfin stores it in each library's provider order, so changing it resets that order.
    /// </summary>
    public const string Similar = "Sommelier";
}
