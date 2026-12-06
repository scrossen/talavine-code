using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{
    private IReadOnlyList<ModelFavorite> _modelFavorites = [];
    private bool _favoriteBusy;
    private string? _favoriteError;
    private HashSet<string> SessionPinnedKeys => new(
        _modelFavorites
            .Where(f => !string.IsNullOrWhiteSpace(f.RouteName))
            .Select(f => $"{f.RouteName}|{f.Model}"),
        StringComparer.OrdinalIgnoreCase);

    private async Task LoadModelFavoritesAsync()
    {
        try
        {
            var favorites = await Task.Run(() => App.Preferences.Current.FavoriteModels?.ToArray() ?? []);
            if (_disposed) return;
            _modelFavorites = favorites; _favoriteError = null;
        }
        catch (Exception) { _favoriteError = "Pinned models could not be loaded. Reopen to retry."; }
    }

    private async Task ChangeModelFavoriteAsync(ModelFavoriteChange change)
    {
        await Task.Run(() => App.Preferences.SetModelFavorite(change.Favorite, change.Pinned));
        await LoadModelFavoritesAsync();
    }

    private async Task ToggleSessionModelPinAsync(string key)
    {
        var sep = key.IndexOf('|');
        if (sep <= 0 || sep >= key.Length - 1) return;
        var laneName = key[..sep];
        var model = key[(sep + 1)..];
        var isPinned = SessionPinnedKeys.Contains(key);
        var provider = Lanes.FirstOrDefault(l => l.Name == laneName)?.Provider
            ?? _modelFavorites.FirstOrDefault(f => string.Equals(f.RouteName, laneName, StringComparison.OrdinalIgnoreCase))?.Provider;
        if (string.IsNullOrWhiteSpace(provider)) return;

        await ChangeModelFavoriteAsync(new ModelFavoriteChange(new ModelFavorite(provider, model, laneName), !isPinned));
    }
}
