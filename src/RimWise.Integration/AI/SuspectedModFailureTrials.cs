using RimWise.Core;

namespace RimWise.Integration.AI;

/// <summary>Loading failures are hypotheses for a private differential test, not removal approvals.
/// Version declarations, model prose, warnings and incidental shared-library stacks are not evidence.</summary>
internal static class SuspectedModFailureTrials
{
    // A failed PatchOperation is often the most precise local pointer to the definition
    // that could not be loaded. Do not require the broader, sometimes unattributed,
    // GameTypeLoadFailure fact to carry the package id as well.
    internal static bool IsFailureCode(string code) => code is "GameTypeLoadFailure" or "GameMissingXmlParent"
        or "GameModContentFailure" or "GamePatchFailure" or "GameStackCodeAssociation";

    internal static string[] Sources(MaintenanceGameReport report, ModCatalogue catalogue,
        IReadOnlyList<string> order, GameVersion version)
    {
        if (!report.CanDiagnose || report.Errors.Count == 0
            || report.StartupFailure?.Context is { EnvironmentFailure: true } or { CanAdjustOrder: false }
            || report.StartupFailure?.Context.Evidence.Any(e => e.Code == "TestOrderMismatch") == true)
            return [];

        var packages = report.DiagnosticFacts.Where(f => IsFailureCode(f.Code) && !string.IsNullOrWhiteSpace(f.PackageId))
            .Select(f => f.PackageId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The local XML evidence is scoped to active installations and selected from the
        // current error. A named failing patch/reference is a source candidate, not proof
        // that the owning mod is the ultimate cause.
        var errorTexts = report.Errors.Concat(report.LogContext?.Excerpts.Where(e => e.Source is "game-errors" or "startup")
            .Select(e => e.Text) ?? []).ToArray();
        var subjects = RimWise.Integration.Game.DiagnosticLogContext.SubjectSymbols(errorTexts)
            .ToHashSet(StringComparer.Ordinal);
        // The failure fact may have no PackageId when the game reports a runtime patch
        // installation exception. Correlate the actual exception stack method (not arbitrary
        // owners in the same shared stack) with locally decompiled active-mod code evidence.
        // This is local evidence for a reversible test only; it never converts AI prose into
        // an action or authorizes permanent removal.
        packages.UnionWith(StackCodeSources(report, catalogue, order, version));
        foreach (var file in report.LogContext?.Files ?? [])
        {
            if (file.OrderIndex <= 0 || file.Kind is not ("active-patch" or "active-reference" or "active-definition")) continue;
            if (subjects.Contains(file.DefinitionName)
                || subjects.Any(symbol => file.Text.Contains(symbol, StringComparison.Ordinal)))
                packages.Add(file.PackageId);
        }
        foreach (var owner in report.LogContext?.Owners ?? [])
            if (subjects.Contains(owner.Symbol)) packages.Add(owner.PackageId);

        return order.Where(id => packages.Contains(id)
                || packages.Contains(catalogue.Resolve(id, version).UniqueInstallation?.PackageId ?? id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string[] StackCodeSources(MaintenanceGameReport report, ModCatalogue catalogue,
        IReadOnlyList<string> order, GameVersion version)
    {
        if (report.Errors.Count == 0 || report.LogContext is not { Code.Count: > 0 } context) return [];
        var errorTexts = report.Errors.Concat(context.Excerpts.Where(e => e.Source is "game-errors" or "startup")
            .Select(e => e.Text));
        var stackMethods = errorTexts.SelectMany(RimWise.Integration.Game.DiagnosticLogContext.ExceptionSymbols)
            .Distinct(StringComparer.Ordinal).ToArray();
        var localCode = context.Code;
        var associated = new List<string>();
        foreach (var method in stackMethods)
        {
            var owners = localCode.Where(code => code.Method.Equals(method, StringComparison.Ordinal)
                    || code.Method.StartsWith(method + ".", StringComparison.Ordinal))
                .Select(code => code.PackageId)
                .Where(package => order.Any(id => id.Equals(package, StringComparison.OrdinalIgnoreCase)
                    || catalogue.Resolve(id, version).UniqueInstallation?.PackageId
                        .Equals(package, StringComparison.OrdinalIgnoreCase) == true))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (owners.Length == 1) associated.Add(owners[0]);
            // The first matching stack frame is the most specific local evidence. If it maps
            // ambiguously (for example, duplicate active installations), do not walk upward to
            // a caller and guess a different owner.
            if (owners.Length > 0) break;
        }
        return associated.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static IReadOnlyList<TrialExclusion> Candidates(MaintenanceGameReport report,
        ModCatalogue catalogue, IReadOnlyList<string> order, IReadOnlyList<string> retained,
        GameVersion version, int attempt)
    {
        var suspects = Sources(report, catalogue, order, version).Where(id =>
            catalogue.Resolve(id, version).UniqueInstallation is not null).ToArray();
        if (suspects.Length == 0) return [];
        var codeSources = StackCodeSources(report, catalogue, order, version);
        // Reuse dependency closure, official content and retained-mod protections. The generic
        // planner prioritizes a journey blocker; intersect again so it cannot broaden this scope.
        return TrialExclusionPlanning.Candidates(report, catalogue, order, retained, version, attempt, suspects,
                locallyAssociatedSources: codeSources,
                localAssociationCode: codeSources.Length > 0 ? "GameStackCodeAssociation" : null)
            .Where(t => suspects.Contains(t.SelectedId, StringComparer.OrdinalIgnoreCase))
            .Select(t => t with { SuspectedFailureVerification = true }).ToArray();
    }

    /// <summary>Small, reversible adjacent-position probes centered on locally identified
    /// error sources. Every candidate is checked against the full dependency/order graph.</summary>
    internal static IReadOnlyList<string[]> OrderCandidates(MaintenanceGameReport report,
        ModCatalogue catalogue, IReadOnlyList<string> order, IReadOnlyList<string> probeBase, IReadOnlyList<string> retained,
        GameVersion version, IReadOnlyList<CustomOrderRule> rules, IReadOnlyList<string[]> seen)
    {
        var errorTexts = report.Errors.Concat(report.LogContext?.Excerpts.Where(e => e.Source is "game-errors" or "startup")
            .Select(e => e.Text) ?? []);
        // Stack methods are accepted only when they can be matched to the local decompiler's
        // evidence for the same active installation. A wrapper frame by itself is not enough.
        var subjects = RimWise.Integration.Game.DiagnosticLogContext.SubjectSymbols(errorTexts)
            .Concat(errorTexts.SelectMany(RimWise.Integration.Game.DiagnosticLogContext.ExceptionSymbols))
            .ToHashSet(StringComparer.Ordinal);
        bool SameInstallation(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase)
            || catalogue.Resolve(left, version).UniqueInstallation?.PackageId
                .Equals(catalogue.Resolve(right, version).UniqueInstallation?.PackageId, StringComparison.OrdinalIgnoreCase) == true;
        bool HasDefinitionEvidence(string source)
        {
            if (report.DiagnosticFacts.Any(f => SameInstallation(f.PackageId, source)
                && f.Code is "GameTypeLoadFailure" or "GameMissingXmlParent" or "GameModContentFailure")) return true;
            if (!subjects.Any() || report.LogContext is not { } context) return false;
            if (context.Owners.Any(owner => SameInstallation(owner.PackageId, source) && subjects.Contains(owner.Symbol))) return true;
            if (context.Files.Any(file => file.OrderIndex > 0 && SameInstallation(file.PackageId, source)
                && file.Kind is "active-patch" or "active-reference" or "active-definition"
                && (subjects.Contains(file.DefinitionName) || subjects.Any(symbol => file.Text.Contains(symbol, StringComparison.Ordinal))))) return true;
            if (context.Code.Any(code => SameInstallation(code.PackageId, source)
                && subjects.Any(symbol => code.Method.Contains(symbol, StringComparison.Ordinal)
                    || code.Text.Contains(symbol, StringComparison.Ordinal)))) return true;
            return context.Assemblies.Any(fact => subjects.Contains(fact.Symbol)
                && (SameInstallation(fact.PackageId, source) || SameInstallation(fact.RelatedPackageId, source)));
        }

        // A generic PatchOperation failure can identify a patch author without identifying
        // which definition/type failed. Only start automatic position probes once the local
        // evidence points to the failed type/parent/content or correlates a symbol to an
        // active definition, XML file, method, or assembly fact.
        var sources = Sources(report, catalogue, order, version).Where(HasDefinitionEvidence).ToArray();
        if (sources.Length == 0 || !probeBase.ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(order)) return [];
        var candidates = new List<string[]>();
        var comparer = StringComparer.OrdinalIgnoreCase;
        foreach (var source in sources)
        {
            var index = -1;
            for (var i = 0; i < probeBase.Count; i++)
                if (probeBase[i].Equals(source, StringComparison.OrdinalIgnoreCase)
                    || (catalogue.Resolve(probeBase[i], version).UniqueInstallation?.PackageId
                        .Equals(catalogue.Resolve(source, version).UniqueInstallation?.PackageId, StringComparison.OrdinalIgnoreCase) == true))
                { index = i; break; }
            if (index < 0) continue;
            foreach (var next in new[] { index - 1, index + 1 })
            {
                if (next < 0 || next >= order.Count) continue;
                var changed = probeBase.ToArray();
                (changed[index], changed[next]) = (changed[next], changed[index]);
                if (seen.Any(previous => previous.SequenceEqual(changed, comparer))
                    || candidates.Any(previous => previous.SequenceEqual(changed, comparer))) continue;
                var validation = new LoadOrderSorter().Validate(catalogue, changed, version, version, rules,
                    deferAdvisoryCycles: true, allowUnreadableMetadata: true);
                if (!validation.Complete || validation.Changed) continue;
                candidates.Add(changed);
            }
        }
        return candidates;
    }
}
