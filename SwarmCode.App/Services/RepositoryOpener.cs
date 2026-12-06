namespace SwarmCode.App.Services;

/// <summary>Folder picker + workspace open flow shared by the sidebar, home page, and session header.</summary>
public sealed class RepositoryOpener(IFolderPickerService picker, AppState state)
{
    /// <summary>Shows the native folder dialog starting at the current project (never the internal chat workspace).</summary>
    public Task<string?> PickFolderAsync(string title = "Open project folder", CancellationToken ct = default)
        => picker.PickFolderAsync(new FolderPickerRequest(title, state.HasProject ? state.RepositoryRoot : null), ct);

    /// <summary>Shows the native folder dialog and opens the chosen repository. False when cancelled or failed.</summary>
    public async Task<bool> PickAndOpenAsync()
    {
        var chosen = await PickFolderAsync("Open project folder");
        return !string.IsNullOrWhiteSpace(chosen) && await state.OpenWorkspaceAsync(chosen);
    }

    public Task<bool> OpenAsync(string path) => state.OpenWorkspaceAsync(path);
}
