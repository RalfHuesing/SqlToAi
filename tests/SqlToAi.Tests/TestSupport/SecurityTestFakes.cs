using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Tests.TestSupport;

internal sealed class FakeAccessLevelProvider(AccessLevel level, AccessLevel? loginLevel = null) : IAccessLevelProvider
{
    public AccessLevel Level => level;

    public AccessLevel LoginLevel => loginLevel ?? level;

    public int Requests { get; private set; }

    public Task<Result<TargetAccess>> GetTargetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default)
    {
        Requests++;
        return Task.FromResult(Result<TargetAccess>.Success(level == AccessLevel.None ? TargetAccess.None : new TargetAccess(level, LoginLevel)));
    }
}

internal sealed class FailingAccessLevelProvider(SqlToAiError error) : IAccessLevelProvider
{
    public Task<Result<TargetAccess>> GetTargetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<TargetAccess>.Failure(error));
}

internal sealed class FakeReadOnlyGuard(bool safe) : IReadOnlyGuard
{
    public bool IsQuerySafe(string query) => safe;
}
