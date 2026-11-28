using SnowPatcher.Core.Mods;
using SnowPatcher.Core.Patching;

namespace SnowPatcher.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string TranslationWarning = "Some translated labels couldn't be added. Select a result under Compatibility for details.";
    private string? _attemptedQueuedSelection;

    private void SaveSelection(IEnumerable<LibraryMod> mods)
    {
        if (_pendingInstallationRunning)
        {
            _library.Save(mods);
            return;
        }

        TrackSelection(mods);
    }

    private void TrackSelection(IEnumerable<LibraryMod> records)
    {
        var selection = records.ToArray();
        _library.SaveSelection(selection, EnabledSelectionFingerprint(selection, GameFolder));
        _attemptedQueuedSelection = null;
    }

    private static string EnabledSelectionFingerprint(IEnumerable<LibraryMod> mods, string folder) =>
        SelectionFingerprint(mods.Where(m => m.IsEnabled), folder);

    private bool HasQueuedSelection() => _library.QueuedSelection is { } queued &&
        queued == EnabledSelectionFingerprint(Mods.Select(m => m.ToRecord()), GameFolder);

    private void TrackCheckedSelection(PatchCheckResult check)
    {
        if (check.Report.BuildId is null || check.NeedsRecovery || _pendingInstallationRunning)
        {
            return;
        }

        var records = Mods.Select(m => m.ToRecord()).ToArray();
        // Adopt the pre-auto-apply library once, or bind an import made before choosing a folder.
        if (!_library.SelectionTrackingInitialized || _library.QueuedSelection == EnabledSelectionFingerprint(records, ""))
        {
            TrackSelection(records);
        }
    }

    public async Task ApplyQueuedSelectionAsync()
    {
        if (_patchCheck is not { HasPendingChanges: true } check || !IsReadyForMaintenance ||
            _applyTask is { IsCompleted: false } || _library.QueuedSelection == _attemptedQueuedSelection ||
            !HasQueuedSelection())
        {
            return;
        }

        if (!CanApplySelection || check.NeedsRecovery || check.Report.HasBlockingIssues || check.BlockReason is not null)
        {
            return;
        }

        if (IsGameRunning)
        {
            SetCompatibilitySummary(SelectionSummary(check));
            return;
        }

        var request = _library.QueuedSelection;
        _attemptedQueuedSelection = request;
        await ApplySelectionAsync();
        if (_library.QueuedSelection == request && IsGameRunning)
        {
            // A launch between the process check and Apply can defer the same request again.
            _attemptedQueuedSelection = null;
            SetStatus("");
            SetCompatibilitySummary(SelectionSummary(check));
        }
    }

    private void StopTrackingSelection()
    {
        if (_libraryReady && (HasQueuedSelection() || !_library.SelectionTrackingInitialized))
        {
            _library.SaveSelection(Mods.Select(m => m.ToRecord()), null);
        }
    }

    private string SelectionSummary(PatchCheckResult check)
    {
        if ((check.NeedsRecovery || check.InstallationBlocked) && check.BlockReason is { } installationIssue)
        {
            return installationIssue;
        }

        var report = check.Report;
        if (report.Mods.FirstOrDefault(m => m.HasBlockingIssues) is { } blocked)
        {
            return $"SnowPatcher can't apply {blocked.Name}. Select its result under Compatibility to see why.";
        }

        if (check.BlockReason is { } reason)
        {
            return reason;
        }

        if (check.HasPendingChanges)
        {
            if (!HasQueuedSelection())
            {
                return _library.SelectionTrackingInitialized && _library.QueuedSelection is null
                    ? "Auto-apply is paused for backup restore. Turn a mod on or off to apply mods again."
                    : "Your current mod choices haven't been applied to this copy of SnowRunner. Turn a mod on or off to apply them here.";
            }

            if (IsGameRunning)
            {
                return "Mods will be applied when you close SnowRunner.";
            }

            return _library.QueuedSelection == _attemptedQueuedSelection
                ? "Couldn't apply the mods. Select Check mods to try again." : "Mods are ready to apply automatically.";
        }

        return report.HasWarnings ? "Mods applied. " + TranslationWarning
            : report.Mods.Length > 0 ? "Mods applied." : "";
    }
}
