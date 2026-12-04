using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Tests.TestSupport;

internal sealed class FakeAccessLevelProvider(AccessLevel level) : IAccessLevelProvider
{
    public AccessLevel Level => level;

    public Task<Result<AccessLevel>> GetTargetAccessLevelAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<AccessLevel>.Success(level));
}

internal sealed class FakeSecurityGuard(bool isAllowed)
{
    public bool IsAllowed { get; } = isAllowed;

    public IAccessLevelProvider Apply(IAccessLevelProvider provider) =>
        IsAllowed ? provider : new FakeAccessLevelProvider(AccessLevel.None);
}

internal sealed class FailingAccessLevelProvider(SqlToAiError error) : IAccessLevelProvider
{
    public Task<Result<AccessLevel>> GetTargetAccessLevelAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<AccessLevel>.Failure(error));
}

/// <summary>
/// Test double for <see cref="IReadOnlyGuard"/> returning a fixed <c>safe</c> result for every
/// query. Note: pipeline tests prefer the real <see cref="ReadOnlyGuard"/> so the regex-based detection
/// (sp_executesql, mutating keywords) is exercised end-to-end. This fake is used where a test wants
/// to bypass the read-only check explicitly.
/// </summary>
internal sealed class FakeReadOnlyGuard(bool safe) : IReadOnlyGuard
{
    public bool IsQuerySafe(string query) => safe;
}
