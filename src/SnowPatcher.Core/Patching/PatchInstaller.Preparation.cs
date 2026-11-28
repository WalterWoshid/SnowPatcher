using System.Collections.Immutable;
using SnowPatcher.Core.Backups;
using SnowPatcher.Core.Compatibility;
using SnowPatcher.Core.Installations;
using SnowPatcher.Core.Mods;

namespace SnowPatcher.Core.Patching;

public sealed partial class PatchInstaller
{
    private async Task<Prepared> PrepareAsync(GameInstallation installation, CompatibilityInput[] inputs, CancellationToken token)
    {
        var store = new PatchStorage(_root, installation);
        var inspection = await GameInstallationVerifier.InspectAsync(installation, token).ConfigureAwait(false);
        var previous = store.ReadState();
        GameInstallState? installationState = null;
        string? reason = null;
        try
        {
            installationState = GameInstallState.Read(installation);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException)
        {
            reason = error.Message;
        }

        var baseline = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        var observed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usesSavedBaseline = false;
        Dictionary<string, byte[]?>? mergedBaseline = null;
        var needsRecovery = store.ReadJournal() is not null;
        if (needsRecovery)
        {
            reason = "SnowPatcher was interrupted while applying mods. Close SnowRunner, then select Recover to fix the game files.";
            var recoveryReport = new CompatibilityReport(DateTimeOffset.UtcNow, Path.GetFullPath(installation.RootDirectory), installationState?.BuildId ?? inspection.BuildId, inspection.State, [], [], [], [], inputs.Select(i => new ModCompatibility(i.LibraryId, i.Archive.DisplayName, [new CompatibilityIssue("unsupported", reason)])).ToImmutableArray(), Store: inspection.Store);
            return new Prepared(new PatchCheckResult(recoveryReport, true, true, reason, NeedsRecovery: true), installationState, previous, baseline, [], []);
        }

        if (previous is not null && installationState is not null)
        {
            var sameBuild = previous.BuildId == installationState.BuildId && previous.DepotFingerprint == installationState.Fingerprint;
            var current = previous.Files.ToDictionary(f => f.Path, f => PatchStorage.ReadFile(PatchStorage.GamePath(installation, f.Path)), StringComparer.OrdinalIgnoreCase);
            foreach (var pair in current)
            {
                observed[pair.Key] = PatchStorage.Hash(pair.Value);
            }

            // Without launcher references, exact saved file hashes still identify our own state after an unrelated update.
            var canUseSavedFiles = sameBuild || installationState.Store == GameStore.Manual;
            var managed = canUseSavedFiles && previous.Files.All(f => observed[f.Path] == f.OutputHash || observed[f.Path] == f.BaselineHash);
            var restored = !managed && sameBuild ? store.FindMatchingHistory(installationState, current, token) : null;
            string? mergeConflict = null;
            if (!managed && restored is null && sameBuild)
            {
                try
                {
                    mergedBaseline = previous.Files.ToDictionary(file => file.Path, file =>
                    {
                        var starting = store.Blob(file.BaselineHash);
                        return observed[file.Path] == file.BaselineHash || observed[file.Path] == file.OutputHash
                            ? starting
                            : ExternalEdits.Rebase(starting, store.Blob(file.OutputHash), current[file.Path], file.Path, token);
                    }, StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception error) when (error is CheckFailure or InvalidDataException or EndOfStreamException)
                {
                    mergeConflict = error.Message;
                }
            }

            if (mergedBaseline is not null)
            {
                baseline = mergedBaseline;
                usesSavedBaseline = true;
            }
            else if (managed || restored is not null)
            {
                foreach (var file in (restored ?? previous).Files)
                {
                    baseline[file.Path] = store.Blob(file.BaselineHash);
                }

                usesSavedBaseline = true;
            }
            else
            {
                // Unknown external edits could bake existing patches into the new baseline.
                try
                {
                    GameInstallationVerifier.VerifyOriginals(installation, installationState, current);
                    foreach (var pair in current)
                    {
                        baseline[pair.Key] = pair.Value;
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException)
                {
                    reason = "SnowPatcher couldn't safely merge changes to your game files. Nothing was changed. " + (mergeConflict ?? error.Message);
                    foreach (var file in previous.Files)
                    {
                        baseline[file.Path] = store.Blob(file.BaselineHash);
                    }

                    usesSavedBaseline = true;
                }
            }
        }

        foreach (var target in inputs.SelectMany(i => i.Archive.Package?.Manifest.Operations.Select(o => o.Target.File) ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (baseline.ContainsKey(target))
            {
                continue;
            }

            // A new target starts from the user's current bytes, including
            // existing manual mods. Patch guards still apply to those bytes;
            // Apply saves this baseline before it writes anything.
            baseline[target] = PatchStorage.ReadFile(PatchStorage.GamePath(installation, target));
            observed[target] = PatchStorage.Hash(baseline[target]);
        }

        var checkedSet = CompatibilityChecker.Check(installation, inputs, inspection, token, baseline);
        var report = checkedSet.Report with
        {
            UsesManagedBaseline = usesSavedBaseline,
            GameFiles = checkedSet.Report.GameFiles.Concat(observed.Select(p => new CheckedFile(PatchStorage.GamePath(installation, p.Key), p.Value))).Distinct().ToImmutableArray()
        };
        var outputs = baseline.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in checkedSet.Outputs)
        {
            outputs[pair.Key] = pair.Value;
        }

        var packages = inputs.Where(i => i.Archive.Package is not null).GroupBy(i => i.Archive.Package!.Manifest.Id, StringComparer.Ordinal).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Archive.Package!, StringComparer.Ordinal);
        var appliedOperations = report.Operations.Select(o => (o.ModId, o.OperationId)).ToHashSet();
        var mods = report.ModOrder.Where(packages.ContainsKey).Select(id => packages[id]).Select(p => new ManagedMod(p.Manifest.Id, p.Manifest.Version, p.ArchiveSha256,
            p.Manifest.Operations.Where(o => appliedOperations.Contains((p.Manifest.Id, o.Id))).Select(o => o.Id).ToArray())).ToArray();
        var matchesSelection = previous is not null && SameMods(previous.Mods, mods);
        var pending = mergedBaseline is not null ||
            outputs.Any(p => PatchStorage.Hash(p.Value) != PatchStorage.Hash(PatchStorage.ReadFile(PatchStorage.GamePath(installation, p.Key)))) ||
            (previous is null ? mods.Length > 0 : !matchesSelection || previous.Mods.Zip(mods).Any(pair => !pair.First.Operations.SequenceEqual(pair.Second.Operations)));
        var installationBlocked = reason is not null;
        if (report.HasBlockingIssues)
        {
            reason ??= CompatibilityBlockMessage;
        }

        var gameChanged = previous is not null && (previous.BuildId != installationState?.BuildId || previous.DepotFingerprint != installationState?.Fingerprint ||
            previous.Files.Any(f => f.OutputHash != (observed.TryGetValue(f.Path, out var hash) ? hash : PatchStorage.Hash(PatchStorage.ReadFile(PatchStorage.GamePath(installation, f.Path))))));
        return new Prepared(new PatchCheckResult(report, reason is null && pending && installationState is not null, pending, reason,
            GameNeedsReapply: gameChanged && pending, MatchesAppliedSelection: matchesSelection, InstallationBlocked: installationBlocked),
            installationState, previous, baseline, outputs, mods);
    }

    private static bool SameMods(ManagedMod[] a, ManagedMod[] b) => a.Length == b.Length && a.Zip(b).All(pair => pair.First.Id == pair.Second.Id && pair.First.Version == pair.Second.Version && pair.First.ArchiveHash == pair.Second.ArchiveHash);
    private sealed record Prepared(PatchCheckResult Check, GameInstallState? Installation, ManagedState? Previous, Dictionary<string, byte[]?> Baseline, Dictionary<string, byte[]?> Outputs, ManagedMod[] Mods);
}
