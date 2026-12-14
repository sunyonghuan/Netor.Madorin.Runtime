namespace Madorin.AI.Runtime.Providers.Abstractions;

/// <summary>Host-mode skill path resolution without any Agent Framework dependency.</summary>
public static class HostModeSkillPathResolver
{
    /// <summary>
    /// Resolves materialized paths for the current host-mode Loadable set.
    /// Progressive: Activation ∩ Allowlist (optional Initial SkillNames).
    /// Direct: Allowlist names with resolvable catalog/scope paths (no activation ceiling).
    /// </summary>
    public static string[] ResolveHostLoadableMaterializedPaths(SkillsInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var loadableNames = SkillDiscoveryModes.IsDirect(context.SkillDiscoveryMode)
            ? ResolveDirectLoadableNames(context)
            : ResolveProgressiveLoadableNames(context);

        if (loadableNames.Length == 0)
        {
            return [];
        }

        var paths = new List<string>(loadableNames.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in loadableNames)
        {
            if (!TryResolveMaterializedPath(context, name, out var path)
                || !seen.Add(path))
            {
                continue;
            }

            paths.Add(path);
        }

        return [.. paths];
    }

    /// <summary>
    /// Validates that <paramref name="name"/> is loadable in host mode and resolves its path.
    /// Progressive requires activation; direct only requires allowlist + resolvable path.
    /// Independent mode always returns the path map hit.
    /// </summary>
    public static bool TryResolveLoadPath(
        SkillsInvocationContext context,
        string name,
        out string materializedPath,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(context);
        materializedPath = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Skill name is required.";
            return false;
        }

        var normalized = name.Trim();
        if (context.IsHostMode)
        {
            if (!SkillActivationStore.IsAllowed(normalized, context.AllowlistSkillIds))
            {
                error = $"Skill '{normalized}' is outside the current allowlist.";
                return false;
            }

            var isDirect = SkillDiscoveryModes.IsDirect(context.SkillDiscoveryMode);
            if (!isDirect
                && (context.ActivationStore is null
                    || !context.ActivationStore.IsLoadable(normalized, context.AllowlistSkillIds)))
            {
                error = $"Skill '{normalized}' is not activated. Call skill.search first.";
                return false;
            }
        }

        if (!TryResolveMaterializedPath(context, normalized, out materializedPath))
        {
            error = $"Skill '{normalized}' has no materialized path in the current catalog.";
            return false;
        }

        return true;
    }

    private static string[] ResolveProgressiveLoadableNames(SkillsInvocationContext context)
    {
        var loadableNames = context.ActivationStore?.GetLoadableNames(context.AllowlistSkillIds)
            ?? [];
        if (loadableNames.Length == 0
            && context.SkillNames is { Length: > 0 }
            && context.SkillMaterializedPaths is { Length: > 0 })
        {
            // Optional InitialSkills already projected into SkillNames/paths.
            loadableNames = context.SkillNames
                .Where(name => SkillActivationStore.IsAllowed(name, context.AllowlistSkillIds))
                .ToArray();
        }

        return loadableNames;
    }

    /// <summary>
    /// Direct Loadable names = Allowlist (null → all catalog names; [] → none),
    /// without consuming progressive activation slots.
    /// Path resolvability is checked by the caller when building path lists.
    /// </summary>
    private static string[] ResolveDirectLoadableNames(SkillsInvocationContext context)
    {
        var allowlist = context.AllowlistSkillIds;
        if (allowlist is { Length: 0 })
        {
            return [];
        }

        if (allowlist is { Length: > 0 })
        {
            return allowlist
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Select(static name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        // null allowlist = undeclared → all known catalog names (use with care).
        if (context.CatalogMaterializedPathsByName is { Count: > 0 } catalog)
        {
            return catalog.Keys
                .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        if (context.SkillNames is { Length: > 0 })
        {
            return context.SkillNames
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Select(static name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        return [];
    }

    private static bool TryResolveMaterializedPath(
        SkillsInvocationContext context,
        string name,
        out string path)
    {
        path = string.Empty;
        if (context.CatalogMaterializedPathsByName is not null
            && context.CatalogMaterializedPathsByName.TryGetValue(name, out var catalogPath)
            && !string.IsNullOrWhiteSpace(catalogPath))
        {
            path = catalogPath;
            return true;
        }

        if (context.SkillNames is { Length: > 0 }
            && context.SkillMaterializedPaths is { Length: > 0 })
        {
            var count = Math.Min(context.SkillNames.Length, context.SkillMaterializedPaths.Length);
            for (var i = 0; i < count; i++)
            {
                if (string.Equals(context.SkillNames[i], name, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(context.SkillMaterializedPaths[i]))
                {
                    path = context.SkillMaterializedPaths[i];
                    return true;
                }
            }
        }

        // Lazy resolve from bound source roots (scope from activation when present).
        return TryResolveFromScopeRoots(context, name, out path);
    }

    private static bool TryResolveFromScopeRoots(
        SkillsInvocationContext context,
        string name,
        out string path)
    {
        path = string.Empty;
        if (context.ScopeSourceRoots is not { Count: > 0 })
        {
            return false;
        }

        string? preferredScope = null;
        if (context.ActivationStore is not null)
        {
            foreach (var entry in context.ActivationStore.Snapshot())
            {
                if (string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    preferredScope = entry.Scope;
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(preferredScope))
        {
            foreach (var root in context.ScopeSourceRoots)
            {
                if (string.Equals(root.ScopeId, preferredScope, StringComparison.OrdinalIgnoreCase)
                    && TryResolveSkillDirectory(root.DirectoryPath, name, out path))
                {
                    return true;
                }
            }
        }

        // Shadow order follows catalog source order: workspace > user-global > explicit.
        foreach (var root in context.ScopeSourceRoots)
        {
            if (TryResolveSkillDirectory(root.DirectoryPath, name, out path))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveSkillDirectory(string sourceRoot, string skillName, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
        {
            return false;
        }

        var direct = Path.Combine(sourceRoot, skillName);
        if (Directory.Exists(direct)
            && File.Exists(Path.Combine(direct, "SKILL.md")))
        {
            path = direct;
            return true;
        }

        foreach (var directory in Directory.EnumerateDirectories(sourceRoot))
        {
            var folderName = Path.GetFileName(directory);
            if (!string.Equals(folderName, skillName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.Exists(Path.Combine(directory, "SKILL.md")))
            {
                path = directory;
                return true;
            }
        }

        return false;
    }
}
