using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SqlToAi.Configuration;
using SqlToAi.Database;
using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Tests.TestSupport;

internal sealed class TestGrants
{
    public List<string> ReadWrite { get; set; } = [];
    public List<string> ReadWriteAnonymized { get; set; } = [];
    public List<string> ReadOnly { get; set; } = [];
    public List<string> ReadOnlyAnonymized { get; set; } = [];
    public List<string> SchemaOnly { get; set; } = [];

    internal List<string> For(AccessLevel level) => level switch
    {
        AccessLevel.ReadWrite => ReadWrite,
        AccessLevel.ReadWriteAnonymized => ReadWriteAnonymized,
        AccessLevel.ReadOnly => ReadOnly,
        AccessLevel.ReadOnlyAnonymized => ReadOnlyAnonymized,
        AccessLevel.SchemaOnly => SchemaOnly,
        _ => []
    };
}

internal static class TestGrantsExtensions
{
    private static readonly ConditionalWeakTable<SqlToAiOptions, TestGrants> Grants = new();

    extension(SqlToAiOptions options)
    {
        public TestGrants Databases => Grants.GetValue(options, static _ => new TestGrants());
    }
}

internal sealed class GrantsLevelSource(SqlToAiOptions options) : ILevelDatabaseSource
{
    public Task<LevelDatabases> LoadAsync(string serverAlias, AccessLevel level, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        foreach (string grant in options.Databases.For(level))
        {
            var parsed = DatabaseTargetParser.Parse(grant);
            if (parsed.IsSuccess && string.Equals(parsed.Value.ServerAlias, serverAlias, StringComparison.Ordinal))
            {
                names.Add(parsed.Value.DatabaseName);
            }
        }

        return Task.FromResult(new LevelDatabases(names, IsServerAdmin: false));
    }
}

internal static class TestAccessExtensions
{
    // The policy level only, for tests that do not look at the login level.
    internal static async Task<Result<AccessLevel>> GetTargetAccessLevelAsync(
        this IAccessLevelProvider provider, DatabaseTargetContext target, CancellationToken cancellationToken = default)
    {
        var access = await provider.GetTargetAccessAsync(target, cancellationToken);
        return access.IsSuccess ? access.Value.Level : access.Error;
    }

    internal static TargetAccess AsAccess(this AccessLevel level) =>
        level == AccessLevel.None ? TargetAccess.None : new TargetAccess(level, level);
}

internal static class TestAccess
{
    // No caching, so tests can change the grants after construction.
    internal static DatabaseAccessCatalog Catalog(SqlToAiOptions options, ILogger<DatabaseAccessCatalog>? logger = null)
    {
        foreach (AccessLevel level in new[] { AccessLevel.SchemaOnly, AccessLevel.ReadOnlyAnonymized, AccessLevel.ReadOnly, AccessLevel.ReadWriteAnonymized, AccessLevel.ReadWrite })
        {
            LevelLoginOptions login = options.Logins.Get(level)!;
            if (!login.IsConfigured && login.Enabled)
            {
                login.IntegratedSecurity = true;
            }
        }

        options.Discovery.CacheTtlSeconds = 0;
        return new DatabaseAccessCatalog(new GrantsLevelSource(options), Options.Create(options), logger ?? NullLogger<DatabaseAccessCatalog>.Instance);
    }

    internal static DatabaseAccessCatalog Catalog(IOptions<SqlToAiOptions> options) => Catalog(options.Value);

    internal static AccessLevelProvider Provider(SqlToAiOptions options) => new(Catalog(options));

    internal static AccessLevelProvider Provider(IOptions<SqlToAiOptions> options) => Provider(options.Value);
}
