using System.IO;
using System.Text.Json;
using RimWise.Core;
using RimWise.Integration.Configuration;
using RimWise.Integration.Scanning;
using RimWise.Integration.Game;

namespace RimWise.Desktop;

public partial class MainWindow
{
    private readonly ModActivityStore scanActivityStore = new(UserStorage.DirectoryPath);
    private Dictionary<string, ModActivityRecord> lastActivityRecords = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> recordedGameSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> gameSessionNextCheck = new(StringComparer.Ordinal);
    private bool gameUseObservationRunning;
    private bool startupActivityObservationPending = true;
    private DateTimeOffset nextActivityExpiryCheckUtc;

    private readonly SemaphoreSlim activityAccess = new(1, 1);
    private async Task<Dictionary<string, ModActivityRecord>> ReadActivityAsync(ModScanResult scan, bool observe,
        CancellationToken cancellation = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
        await activityAccess.WaitAsync(linked.Token);
        try
        {
            lastActivityRecords = await Task.Run(() => observe
                ? scanActivityStore.Observe(scan.Catalogue.Installations, DateTimeOffset.UtcNow, scan.ActivityRoots,
                    detectAdditions: startupActivityObservationPending)
                : scanActivityStore.Load(), linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (observe) startupActivityObservationPending = false;
            return lastActivityRecords;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException)
        { return lastActivityRecords; }
        finally { activityAccess.Release(); }
    }

    private void RefreshExpiredActivityMarkers()
    {
        var now = DateTimeOffset.UtcNow;
        if (now < nextActivityExpiryCheckUtc) return;
        nextActivityExpiryCheckUtc = now.AddMinutes(1);
        var today = now.ToLocalTime().Date;
        var hasExpired = lastActivityRecords.Values.Any(record =>
            record.AddedUtc is { } added && added <= now && added.ToLocalTime().Date < today
            || record.UpdatedEnabledUtc is { } enabled && enabled <= now && now - enabled >= TimeSpan.FromDays(1));
        if (hasExpired) ViewModel.ApplyActivityRecords(lastActivityRecords);
    }

    private async Task ObserveGameUseAsync()
    {
        RefreshExpiredActivityMarkers();
        if (gameUseObservationRunning || lifetime.IsCancellationRequested || ViewModel.IsScanning || ViewModel.IsEnrichingContent
            || ViewModel.IsShowingCache || ViewModel.CurrentCatalogue is not { } catalogue
            || string.IsNullOrWhiteSpace(paths.GameDirectory)) return;

        gameUseObservationRunning = true;
        try
        {
            var sessions = await Task.Run(() => GameProcessService.FindRunningSessions(paths.GameDirectory), lifetime.Token);
            foreach (var session in sessions)
            {
                var now = DateTimeOffset.UtcNow;
                if (recordedGameSessions.Contains(session.Identity) || now - session.StartedUtc < TimeSpan.FromSeconds(20)
                    || gameSessionNextCheck.GetValueOrDefault(session.Identity) > now)
                    continue;
                gameSessionNextCheck[session.Identity] = now.AddSeconds(15);

                var (startupLog, _) = LocateGameLogs();
                var explicitlyLoadedIds = await Task.Run(() => ReadFreshLoadedIds(startupLog, session.StartedUtc), lifetime.Token);
                if (explicitlyLoadedIds.Count == 0) continue;

                var configPath = CurrentOrderLocation.Resolve(paths);
                ModInstallation[] loaded;
                try
                {
                    loaded = await Task.Run(() =>
                    {
                        var document = files.Read(configPath);
                        return document.Order.PackageIds.Where(explicitlyLoadedIds.Contains).SelectMany(id =>
                        {
                            var match = catalogue.Resolve(id, ViewModel.EffectiveGameVersion);
                            return match.Candidates.Count == 1 ? match.Candidates : [];
                        }).Where(mod => mod.Source != ModSource.Game && !string.IsNullOrWhiteSpace(mod.Metadata?.ReleaseVersion))
                          .DistinctBy(mod => mod.Directory, StringComparer.OrdinalIgnoreCase).ToArray();
                    }, lifetime.Token);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                { continue; }
                if (!ReferenceEquals(catalogue, ViewModel.CurrentCatalogue)) continue;

                await activityAccess.WaitAsync(lifetime.Token);
                try
                {
                    lastActivityRecords = await Task.Run(() => scanActivityStore.RecordGameUse(loaded, DateTimeOffset.UtcNow), lifetime.Token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException)
                { continue; }
                finally { activityAccess.Release(); }

                recordedGameSessions.Add(session.Identity);
                ViewModel.ApplyActivityRecords(lastActivityRecords);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { RimWise.Integration.Diagnostics.DiagnosticEventLog.Current?.Record("mod-activity", "game-use-observation-failed", ex.GetType().Name); }
        finally { gameUseObservationRunning = false; }
    }

    private static IReadOnlySet<string> ReadFreshLoadedIds(string path, DateTimeOffset processStartedUtc)
    {
        try
        {
            path = RimWise.Integration.Safety.ScopedPaths.Ordinary(path, true);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > PlayerLogReader.MaximumBytes
                || new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) < processStartedUtc) return new HashSet<string>();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            return GameLoadedModReader.ReadLoadedIds(reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new HashSet<string>(); }
    }
}
