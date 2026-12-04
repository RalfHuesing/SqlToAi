using SqlToAi.Configuration;
using SqlToAi.Domain;

namespace SqlToAi.Security;

internal static class TargetAccessPolicy
{
    // SQL Server grants the system databases to every login through the guest user, so the logins' permissions cannot hide them.
    // An exclusion pattern that cannot be evaluated in time counts as a match, so the database stays hidden.
    internal static bool IsExcluded(NamedServerOptions server, string databaseName) =>
        server.ExcludeSystemDatabases && NamedServerOptions.SystemDatabases.Contains(databaseName, StringComparer.OrdinalIgnoreCase)
        || server.ExcludedDatabases.Any(pattern => GlobMatcher.IsMatch(databaseName, pattern, matchOnTimeout: true));

    internal static AccessLevel Combine(IReadOnlyCollection<AccessLevel> levels)
    {
        if (levels.Contains(AccessLevel.SchemaOnly)) return AccessLevel.SchemaOnly;
        if (levels.Contains(AccessLevel.ReadOnlyAnonymized)) return AccessLevel.ReadOnlyAnonymized;
        bool readOnly = levels.Contains(AccessLevel.ReadOnly);
        bool readWriteAnonymized = levels.Contains(AccessLevel.ReadWriteAnonymized);
        // Neither level alone keeps both restrictions, so the combination is read-only and anonymized.
        if (readOnly && readWriteAnonymized) return AccessLevel.ReadOnlyAnonymized;
        if (readOnly) return AccessLevel.ReadOnly;
        if (readWriteAnonymized) return AccessLevel.ReadWriteAnonymized;
        return levels.Contains(AccessLevel.ReadWrite) ? AccessLevel.ReadWrite : AccessLevel.None;
    }

    // Fail closed: a level whose login could not be checked may be the more restrictive one.
    internal static AccessLevel Combine(IReadOnlyCollection<AccessLevel> granted, IReadOnlyCollection<AccessLevel> failed)
    {
        AccessLevel level = Combine(granted);
        if (level == AccessLevel.None || failed.Count == 0)
        {
            return level;
        }

        return Combine([.. granted, .. failed]) == level ? level : AccessLevel.None;
    }

    internal static TargetAccess Resolve(IReadOnlyCollection<AccessLevel> granted, IReadOnlyCollection<AccessLevel> failed)
    {
        AccessLevel level = Combine(granted, failed);
        if (level == AccessLevel.None)
        {
            return TargetAccess.None;
        }

        // ReadOnly together with ReadWriteAnonymized has no login of its own: connect read-only and let the application mask.
        AccessLevel loginLevel = granted.Contains(level) ? level : AccessLevel.ReadOnly;
        return new TargetAccess(level, loginLevel);
    }
}
