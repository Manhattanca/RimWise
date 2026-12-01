using RimWise.Core;

namespace RimWise.Integration.AI;

/// <summary>An experimental exclusion, not a proven culprit or a player's removal approval.</summary>
public sealed record TrialExclusion(string SelectedId, string[] RemovedIds, string[] TestedOrder,
    string[] DiagnosticCodes, int Attempt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadFailureRemoval { get; init; } = false;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadFailureUnattributed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SuspectedFailureVerification { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CascadingFailureRemoval { get; init; }
    public string? TriggeredByRemovedId { get; init; }
    public string? FailureFingerprint { get; init; }
    public string[] ErrorSignatures { get; init; } = [];
    internal void Validate()
    {
        if (ReadFailureUnattributed && !ReadFailureRemoval)
            throw new InvalidDataException("读取异常的未归因标记缺少读取失败移出授权。");
        if (SuspectedFailureVerification && (ReadFailureRemoval || DiagnosticCodes is null
            || !DiagnosticCodes.Any(SuspectedModFailureTrials.IsFailureCode)))
            throw new InvalidDataException("疑似故障验证记录缺少对应的加载失败证据。");
        if (CascadingFailureRemoval != (TriggeredByRemovedId is not null)
            || CascadingFailureRemoval && (ErrorSignatures is null || ErrorSignatures.Length == 0)
            || TriggeredByRemovedId is { } trigger && (string.IsNullOrWhiteSpace(trigger)
                || trigger.Length > AiModIdentifier.MaximumLength || trigger.Any(char.IsControl)
                || trigger.Equals(SelectedId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("连带故障移除记录无效。");
        if (!MaintenanceErrorMemory.Valid(ErrorSignatures) || ErrorSignatures.Length > 100)
            throw new InvalidDataException("试排除错误明细指纹无效。");
        if (FailureFingerprint is not null && !MaintenanceFailureSignature.Valid(FailureFingerprint))
            throw new InvalidDataException("试排除错误指纹无效。");
        static bool Invalid(string[]? ids) => ids is null || ids.Length is < 1 or > 20000
            || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > AiModIdentifier.MaximumLength || id.Any(char.IsControl))
            || ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length;
        if (string.IsNullOrWhiteSpace(SelectedId) || Invalid(RemovedIds) || Invalid(TestedOrder)
            || !RemovedIds.Contains(SelectedId, StringComparer.OrdinalIgnoreCase)
            || RemovedIds.Any(id => !TestedOrder.Contains(id, StringComparer.OrdinalIgnoreCase))
            || DiagnosticCodes is null || DiagnosticCodes.Length is < 1 or > 8
            || DiagnosticCodes.Any(code => !RuntimeConflictEvidence.IsDiagnosticCode(code)) || Attempt < 1)
            throw new InvalidDataException("临时试排除记录无效。");
    }

    internal TrialExclusion Copy() => this with { RemovedIds = RemovedIds.ToArray(),
        TestedOrder = TestedOrder.ToArray(), ErrorSignatures = ErrorSignatures.ToArray(), DiagnosticCodes = DiagnosticCodes.ToArray() };
}

/// <summary>Trusted local hypotheses and dependency/protection checks, independent of model confidence.</summary>
internal static class TrialExclusionPlanning
{
    // Combine independent, uniquely attributed error subjects. Shared stacks, shared patch
    // targets and overlapping dependency closures are not independent experiments.
    internal static TrialExclusion[] Batch(MaintenanceGameReport report, ModCatalogue catalogue,
        IReadOnlyList<string> order, IReadOnlyList<string> retained, GameVersion version,
        TrialExclusion first)
    {
        var result = new List<TrialExclusion> { first };
        if (MaintenanceFailureSignature.Blocker(report) is not null) return result.ToArray();
        var owners = report.LogContext?.Owners ?? [];
        var independent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var error in report.Errors)
        {
            var subjects = Game.DiagnosticLogContext.SubjectSymbols([error]).ToHashSet(StringComparer.Ordinal);
            var packages = owners.Where(o => o.Basis == "assembly-type" && subjects.Contains(o.Symbol))
                .Select(o => o.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (packages.Length == 1) independent.Add(packages[0]);
            else ambiguous.UnionWith(packages);
        }
        var patches = TrialPatchSubjects.Find(report);
        independent.UnionWith(patches.Keys);
        foreach (var patch in patches)
            if (patches.Any(other => !other.Key.Equals(patch.Key, StringComparison.OrdinalIgnoreCase)
                && other.Value.Intersect(patch.Value, StringComparer.Ordinal).Any()))
                ambiguous.Add(patch.Key);
        independent.ExceptWith(ambiguous);
        bool Supported(string id) => independent.Contains(catalogue.Resolve(id, version).UniqueInstallation?.PackageId ?? id);
        if (!Supported(first.SelectedId)) return result.ToArray();
        var removed = first.RemovedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remaining = order.Except(removed, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var candidate in Candidates(report, catalogue, order, retained, version, first.Attempt))
        {
            if (!Supported(candidate.SelectedId) || candidate.RemovedIds.Any(removed.Contains)) continue;
            var next = Candidates(report, catalogue, remaining, retained, version, first.Attempt)
                .FirstOrDefault(c => c.SelectedId.Equals(candidate.SelectedId, StringComparison.OrdinalIgnoreCase));
            if (next is null) continue;
            result.Add(next);
            removed.UnionWith(next.RemovedIds);
            remaining = remaining.Except(next.RemovedIds, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return result.ToArray();
    }

    internal static TrialExclusion? Select(MaintenanceGameReport report, ModCatalogue catalogue,
        IReadOnlyList<string> order, IReadOnlyList<string> retained, GameVersion version, int attempt)
        => Candidates(report, catalogue, order, retained, version, attempt).FirstOrDefault();

    internal static IReadOnlyList<TrialExclusion> Candidates(MaintenanceGameReport report, ModCatalogue catalogue,
        IReadOnlyList<string> order, IReadOnlyList<string> retained, GameVersion version, int attempt,
        IReadOnlyList<string>? cycleMembers = null)
    {
        if (!report.CanDiagnose || report.Errors.Count == 0 || report.StartupFailure?.Context.EnvironmentFailure == true)
            return [];
        string? Active(string id) => order.FirstOrDefault(active => active.Equals(id, StringComparison.OrdinalIgnoreCase)
            || catalogue.Resolve(active, version).UniqueInstallation?.PackageId.Equals(id, StringComparison.OrdinalIgnoreCase) == true);
        var facts = report.DiagnosticFacts.Where(f => RuntimeConflictEvidence.IsDiagnosticCode(f.Code)
            && Active(f.PackageId) is not null).ToArray();
        // Files are bounded, error-targeted local evidence. A reference is a hypothesis, never proof.
        var files = report.LogContext?.Files.Where(f => f.OrderIndex > 0 && Active(f.PackageId) is not null).ToArray() ?? [];
        var subjects = RimWise.Integration.Game.DiagnosticLogContext.SubjectSymbols(report.Errors);
        var subjectOwners = report.LogContext?.Owners.Where(owner => owner.Basis == "assembly-type"
            && subjects.Contains(owner.Symbol, StringComparer.Ordinal)).Select(owner => Active(owner.PackageId))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var members = facts.Select(f => Active(f.PackageId)!).Concat(files.Select(f => Active(f.PackageId)!))
            .Concat(subjectOwners).Concat((cycleMembers ?? []).Select(Active).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (cycleMembers is not null)
            members = members.Intersect(cycleMembers, StringComparer.OrdinalIgnoreCase).ToArray();
        // Fix the current blocker before experimenting on unrelated loading errors. If its
        // owners are protected, excluding unrelated mods cannot bypass that protection.
        var blockers = facts.Where(f => f.Code == "GameTestBlockingFailure")
            .Select(f => Active(f.PackageId)!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // A captured journey blocker with unresolved ownership must not turn unrelated
        // startup errors into a series of speculative exclusions.
        if (MaintenanceFailureSignature.Blocker(report) is not null && blockers.Length == 0) return [];
        if (blockers.Length > 0) members = blockers;
        var options = DeclaredConflictResolution.Options(catalogue, order, retained, version, members);
        // Interceptor stacks list innocent patches too. A verified type named by
        // the error itself is a more specific experimental candidate than those frames.
        var candidates = options.Where(o => o.BlockedReason is null)
            .OrderBy(o => subjectOwners.Contains(o.Identifier) ? 0 : 1)
            .ThenBy(o => facts.Any(f => Active(f.PackageId) == o.Identifier && f.Code is "GamePatchFailure" or "GameTypeLoadFailure") ? 0
                : files.Any(f => Active(f.PackageId) == o.Identifier && f.Kind == "active-patch") ? 1
                : files.Any(f => Active(f.PackageId) == o.Identifier && f.Kind == "active-reference") ? 2
                : facts.Any(f => Active(f.PackageId) == o.Identifier) ? 3 : 4)
            .ThenBy(o => o.RemovedIds.Count);
        return candidates.Select(selected =>
        {
            var codes = facts.Where(f => Active(f.PackageId) == selected.Identifier).Select(f => f.Code).Distinct().ToArray();
            return new TrialExclusion(selected.Identifier, selected.RemovedIds.ToArray(), order.ToArray(),
                codes.Length == 0 ? ["GameLogError"] : codes, attempt)
                { FailureFingerprint = MaintenanceFailureSignature.Create(report), ErrorSignatures = report.ErrorSignatures.ToArray() };
        }).ToArray();
    }

    // A removal may expose a second mod's failure even without a declared dependency edge.
    // Permit this only when the new, fully captured error set contains a new signature and
    // current red-error symbols have exactly one verified active owner.
    internal static IReadOnlyList<TrialExclusion> CascadingCandidates(MaintenanceGameReport report,
        ModCatalogue catalogue, IReadOnlyList<string> order, IReadOnlyList<string> retained,
        GameVersion version, int attempt, TrialExclusion previous)
    {
        if (!report.CanDiagnose || report.Errors.Count == 0 || report.ErrorSignatures.Length == 0
            || !report.ErrorSignatures.Except(previous.ErrorSignatures, StringComparer.Ordinal).Any()) return [];
        var owners = report.LogContext?.Owners ?? [];
        var errorOwners = report.Errors.SelectMany(error =>
        {
            var subjects = Game.DiagnosticLogContext.SubjectSymbols([error]).ToHashSet(StringComparer.Ordinal);
            return owners.Where(owner => owner.Basis == "assembly-type" && subjects.Contains(owner.Symbol))
                .Select(owner => order.FirstOrDefault(id => id.Equals(owner.PackageId, StringComparison.OrdinalIgnoreCase)
                    || catalogue.Resolve(id, version).UniqueInstallation?.PackageId.Equals(owner.PackageId, StringComparison.OrdinalIgnoreCase) == true));
        }).Where(id => id is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (errorOwners.Length != 1) return [];
        return Candidates(report, catalogue, order, retained, version, attempt)
            .Where(candidate => candidate.SelectedId.Equals(errorOwners[0], StringComparison.OrdinalIgnoreCase))
            .Select(candidate => candidate with { CascadingFailureRemoval = true, TriggeredByRemovedId = previous.SelectedId })
            .ToArray();
    }

    internal static string[] Replay(ModCatalogue catalogue, IReadOnlyList<string> original,
        IReadOnlyList<string> retained, GameVersion version, IReadOnlyList<TrialExclusion> trials)
    {
        var current = original.ToArray();
        TrialExclusion? previous = null;
        foreach (var trial in trials)
        {
            trial.Validate();
            if (trial.CascadingFailureRemoval)
            {
                if (previous is null || !trial.TriggeredByRemovedId!.Equals(previous.SelectedId, StringComparison.OrdinalIgnoreCase)
                    || !previous.RemovedIds.Contains(trial.TriggeredByRemovedId, StringComparer.OrdinalIgnoreCase)
                    || !trial.ErrorSignatures.Except(previous.ErrorSignatures, StringComparer.Ordinal).Any())
                    throw new InvalidDataException("连带故障移除缺少前序移除来源或新增红字证据。");
            }
            if (!current.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(trial.TestedOrder))
                throw new InvalidDataException("临时试排除的测试组合已变化。");
            if (trial.ReadFailureRemoval && (!MetadataReadFailureTrials.IsAffected(catalogue, trial.SelectedId, version)
                || trial.ReadFailureUnattributed && trial.FailureFingerprint is null
                || !MetadataReadFailureTrials.SafeRemoval(catalogue, current, retained, version, trial.SelectedId, trial.RemovedIds)))
                throw new InvalidDataException("读取失败试排除的元数据标记或依赖保护已变化。");
            var option = trial.ReadFailureRemoval
                ? MetadataReadFailureTrials.Option(catalogue, trial.TestedOrder, retained, version, trial.SelectedId)
                : DeclaredConflictResolution.Options(catalogue, trial.TestedOrder, retained, version, [trial.SelectedId]).Single();
            if (option.BlockedReason is not null || !option.RemovedIds.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(trial.RemovedIds))
                throw new InvalidDataException("临时试排除的保护或连带依赖已变化。");
            current = current.Except(trial.RemovedIds, StringComparer.OrdinalIgnoreCase).ToArray();
            previous = trial;
        }
        return current;
    }

    internal static AiOrderPlan Plan(IReadOnlyList<string> before, IReadOnlyList<string> target,
        ModCatalogue catalogue, IReadOnlyList<string> retained, GameVersion version,
        IReadOnlyList<CustomOrderRule> rules, IReadOnlyList<TrialExclusion> trials,
        IReadOnlyList<ConflictRemovalApproval>? approvals = null, ModCatalogue? validationCatalogue = null,
        bool privateDiagnostic = false)
    {
        var constraints = validationCatalogue ?? catalogue;
        var expanded = AiOrderPlanner.ExpandRequiredOrder(before, constraints, version, allowMissing: true);
        var approved = DeclaredConflictResolution.Replay(constraints, expanded, retained, version, approvals ?? []);
        var allowed = Replay(constraints, approved, retained, version, trials);
        AiOrderPlanner.ExpandRequiredOrder(allowed, constraints, version);
        var rejected = new List<string>();
        if (target.Count > 20000 || target.Distinct(StringComparer.OrdinalIgnoreCase).Count() != target.Count
            || !allowed.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(target))
            rejected.Add("试排除候选包含未授权增删。");
        if (rejected.Count == 0)
        {
            var verified = new LoadOrderSorter().Validate(constraints, target, version, version, rules, deferAdvisoryCycles: true, allowUnreadableMetadata: true);
            // A private differential test may preserve existing order violations, never add new
            // edits. This exception is NOT available to final publication (default is strict).
            var unchangedSurvivors = privateDiagnostic && trials.LastOrDefault() is { SuspectedFailureVerification: true } last
                && last.TestedOrder.Except(last.RemovedIds, StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(target, StringComparer.Ordinal);
            var orderOnly = verified.Diagnostics.Any(d => d.Code == "OrderConstraintViolated")
                && !verified.Diagnostics.Any(d => d.Code is "OrderModMissing" or "OrderModAmbiguous" or "DuplicateOrderEntry"
                    or "DuplicateActiveInstallation" or "DependencyNotInstalled" or "DependencyNotResolvedInOrder"
                    or "DeclaredConflict" or "MetadataUnreadable" or "TargetVersionUnknown" or "OrderingCycle");
            var preservedViolations = false;
            if (unchangedSurvivors && orderOnly)
            {
                var baseline = new LoadOrderSorter().Validate(constraints, trials[^1].TestedOrder, version, version,
                    rules, deferAdvisoryCycles: true, allowUnreadableMetadata: true);
                var existing = baseline.Diagnostics.Where(d => d.Code == "OrderConstraintViolated")
                    .Select(d => (d.Identifier, d.Message)).ToHashSet();
                preservedViolations = verified.Diagnostics.Where(d => d.Code == "OrderConstraintViolated")
                    .All(d => existing.Contains((d.Identifier, d.Message)));
            }
            if ((!verified.Complete || verified.Changed) && !preservedViolations)
                rejected.Add(verified.FailureReason ?? "试排除候选违反排序规则。");
        }
        return new(before.ToArray(), rejected.Count == 0 ? target.ToArray() : before.ToArray(),
            AiOrderPlanner.Fingerprint(before, catalogue, retained, rules, version), rejected.ToArray(),
            trials.Select(t => (t.CascadingFailureRemoval ? $"移除前序故障项 {t.TriggeredByRemovedId} 后，该模组出现了可唯一归属的新红字，已连带从本轮排序剔除（安装文件保留）："
                : t.ReadFailureRemoval ? MetadataReadFailureTrials.RemovalReason(t) + "："
                : t.SuspectedFailureVerification ? "疑似故障模组验证（临时停用，未证明根因）：" : "临时试排除（未证明根因）：") + t.SelectedId)
                .Concat(trials.Any(t => t.ReadFailureRemoval) && MetadataReadFailureTrials.HasUnknownDependencies(constraints, target, version)
                    ? [MetadataReadFailureTrials.UnknownDependenciesNotice] : Array.Empty<string>()).ToArray());
    }
}

/// <summary>Only the private test adapter accepts these temporary authorities; the editor does not.</summary>
internal interface IMaintenanceTrialSession
{
    void AuthorizeTrialExclusions(IReadOnlyList<TrialExclusion> trials);
}
