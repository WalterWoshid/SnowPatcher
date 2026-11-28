namespace SnowPatcher.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public async Task AddArchivesAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        if (!CanEditMods)
        {
            return;
        }

        if (!_libraryReady)
        {
            SetStatus("Your saved mod list isn't ready yet. Try adding the mod again in a moment.");
            return;
        }
        var selectedPaths = paths.ToArray();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _archiveImportCancellation.Token);
        cancellationToken = cancellation.Token;
        try
        {
            await _archiveImportLock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        try
        {
            var failures = new List<string>();
            var added = 0;
            foreach (var path in selectedPaths)
            {
                try
                {
                    var fullPath = Path.GetFullPath(path);
                    SetStatus($"Checking {Path.GetFileName(fullPath)}...");
                    var archive = await _library.ImportAsync(fullPath, cancellationToken: cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (await AcceptArchiveAsync(archive, null, cancellationToken))
                    {
                        added++;
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    NoticeApplicationRequirement(error);
                    if (error is not SnowPatcher.Core.SnowPatcherUpdateRequiredException)
                    {
                        failures.Add($"Couldn't add {Path.GetFileName(path)}. {error.Message}");
                    }
                }
            }

            RefreshModCount();
            SetStatus(failures.Count > 0
                ? string.Join(Environment.NewLine, failures)
                : added > 0 || HasModInstallRequest
                    ? ""
                    : "Those mods are already in your list.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { _archiveImportLock.Release(); RefreshCompatibilityActions(); RequestApplicationUpdateDialog(); }
    }

    public async Task AddFromModioAsync(string link, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (_isApplying || _updatingApplication || IsClosing)
        {
            return;
        }

        if (!_libraryReady)
        {
            throw new IOException("Your saved mod list isn't ready yet. Try adding the mod again in a moment.");
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _archiveImportCancellation.Token);
        var token = cancellation.Token;
        await _archiveImportLock.WaitAsync(token);
        try
        {
            var release = await _modio.ResolveAsync(link, token);
            var existing = Mods.FirstOrDefault(m => m.Source?.ModId == release.Source.ModId);
            if (existing is not null)
            {
                existing.SetChecked(release);
                SaveLibrary();
                SetStatus("That mod is already in your list.");
                return;
            }
            var download = await _library.DownloadAsync(_modio, release, progress, token);
            token.ThrowIfCancellationRequested();
            await AcceptArchiveAsync(download.Archive, download.Source, token);
            SetStatus("");
        }
        catch (SnowPatcher.Core.SnowPatcherUpdateRequiredException error)
        {
            NoticeApplicationRequirement(error);
            throw;
        }
        finally { _archiveImportLock.Release(); RefreshCompatibilityActions(); RequestApplicationUpdateDialog(); }
    }
}
