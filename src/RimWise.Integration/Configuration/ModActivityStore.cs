using RimWise.Core;

namespace RimWise.Integration.Configuration;

/// <summary>Tracks first-seen and observed update times in the application's own data directory.</summary>
public sealed class ModActivityStore(string applicationDirectory)
{
    private readonly AppJsonFile<StoredActivity> file = new(applicationDirectory, "mod-activity", 16 * 1024 * 1024);
    private const int MaximumRecords = 20_000;

    public Dictionary<string, ModActivityRecord> Load()
    {
        var stored = ReadStored();
        return Records(stored);
    }

    private StoredActivity? ReadStored()
    {
        var stored = file.Load();
        if (stored is not null && (stored.SchemaVersion is not (1 or 2 or 3 or 4) || stored.Records is null))
            throw new InvalidDataException("近期模组记录版本不受支持。");
        return stored;
    }

    private static Dictionary<string, ModActivityRecord> Records(StoredActivity? stored) =>
        (stored?.Records ?? new Dictionary<string, ModActivityRecord>(StringComparer.OrdinalIgnoreCase))
            .Where(item => !string.IsNullOrWhiteSpace(item.Key) && item.Value is not null)
            .OrderByDescending(item => item.Value.LastSeenUtc).Take(MaximumRecords)
            .ToDictionary(item => Normalize(item.Key), item => item.Value, StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ModActivityRecord> Observe(IEnumerable<ModInstallation> installations, DateTimeOffset now,
        IEnumerable<string>? scannedRoots = null, bool detectAdditions = true)
    {
        var stored = ReadStored();
        var records = Records(stored);

        // Each newly configured library gets its own baseline. Existing/legacy records cannot
        // establish a player's addition sequence, so do not treat first launch as an install event.
        var baselineRoots = (stored?.BaselineRoots ?? records.Keys.Select(Root).ToArray())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var observed = installations.Where(mod => mod.Source != ModSource.Game).ToArray();
        var observedRoots = observed.Select(mod => Root(mod.Directory)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        observedRoots.UnionWith((scannedRoots ?? []).Select(Normalize));

        foreach (var installation in observed)
        {
            var key = Normalize(installation.Directory);
            var observedWrite = installation.LastUpdatedUtc ?? DateTimeOffset.MinValue;
            if (!records.TryGetValue(key, out var current))
            {
                records[key] = new ModActivityRecord(key, now, now, observedWrite, observedWrite)
                {
                    AddedUtc = detectAdditions && baselineRoots.Contains(Root(key)) ? now : null,
                    PendingAddition = !detectAdditions && baselineRoots.Contains(Root(key))
                };
                continue;
            }

            var lastUpdated = installation.LastUpdatedUtc ?? current.LastUpdatedUtc;
            records[key] = current with
            {
                LastSeenUtc = now,
                LastUpdatedUtc = lastUpdated,
                LastObservedWriteUtc = observedWrite,
                AddedUtc = current.AddedUtc ?? (detectAdditions && current.PendingAddition ? now : null),
                PendingAddition = detectAdditions ? false : current.PendingAddition
            };
        }

        if (records.Count > MaximumRecords)
            records = records.OrderByDescending(item => item.Value.LastSeenUtc).Take(MaximumRecords)
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);

        baselineRoots.UnionWith(observedRoots);
        file.Save(new StoredActivity(4, records, baselineRoots.ToArray()));
        return records;
    }

    /// <summary>Records versions only after RimWorld has actually been observed running with these mods enabled.</summary>
    public Dictionary<string, ModActivityRecord> RecordGameUse(IEnumerable<ModInstallation> loadedMods, DateTimeOffset now)
    {
        var stored = ReadStored();
        var records = Records(stored);
        foreach (var mod in loadedMods.Where(mod => mod.Source != ModSource.Game && mod.Metadata is not null))
        {
            var key = Normalize(mod.Directory);
            var version = mod.Metadata!.ReleaseVersion.Trim();
            if (version.Length == 0 || !records.TryGetValue(key, out var current)) continue;

            // A first observed launch establishes the baseline; later launches reveal a version change.
            var changed = current.LastUsedVersion is { Length: > 0 } previous
                && !string.Equals(previous, version, StringComparison.OrdinalIgnoreCase);
            var updatedEnabled = changed ? now : current.UpdatedEnabledUtc;
            if (!changed && updatedEnabled is { } enabled
                && (enabled > now || now - enabled >= TimeSpan.FromDays(1))) updatedEnabled = null;
            records[key] = current with
            {
                LastUsedVersion = version,
                LastUsedUtc = now,
                UpdatedEnabledUtc = updatedEnabled
            };
        }
        file.Save(new StoredActivity(4, records, stored?.BaselineRoots));
        return records;
    }

    private static string Normalize(string value)
    {
        try { return Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (ArgumentException) { return value.Trim(); }
    }

    private static string Root(string directory) => Path.GetDirectoryName(Normalize(directory)) ?? Normalize(directory);

    private sealed record StoredActivity(int SchemaVersion, Dictionary<string, ModActivityRecord> Records, string[]? BaselineRoots = null);
}

public sealed record ModActivityRecord(string Directory, DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc,
    DateTimeOffset LastUpdatedUtc, DateTimeOffset LastObservedWriteUtc)
{
    public DateTimeOffset? AddedUtc { get; init; }
    public string? LastUsedVersion { get; init; }
    public DateTimeOffset? LastUsedUtc { get; init; }
    public DateTimeOffset? UpdatedEnabledUtc { get; init; }
    public bool PendingAddition { get; init; }
}
