using SqlToAi.Domain;
using SqlToAi.Security;

namespace SqlToAi.Database;

// AccessLevel is the policy level (guards, anonymization); LoginLevel is the level whose login connects. Callers resolve both
// from this one result, so the guard and the connection cannot disagree.
public sealed record QuerySafetyCheckResult(AccessLevel AccessLevel, bool IsWriteAllowed)
{
    // Preserve the caller's immutable target for downstream operations.
    public DatabaseTargetContext? Target { get; init; }

    public AccessLevel LoginLevel { get; init; } = AccessLevel;
}

public interface IQuerySafetyValidator
{
    Task<Result<QuerySafetyCheckResult>> ValidateTargetQuerySafetyAsync(
        DatabaseTargetContext target, string query, bool allowSchemaOnly = false,
        CancellationToken cancellationToken = default);

    Task<Result<QuerySafetyCheckResult>> ValidateTargetBatchSafetyAsync(
        DatabaseTargetContext target, string query, CancellationToken cancellationToken = default);
}

internal sealed class QuerySafetyValidator : IQuerySafetyValidator
{
    private readonly IAccessLevelProvider _accessLevelProvider;
    private readonly IReadOnlyGuard _readOnlyGuard;

    public QuerySafetyValidator(
        IAccessLevelProvider accessLevelProvider,
        IReadOnlyGuard readOnlyGuard)
    {
        _accessLevelProvider = accessLevelProvider;
        _readOnlyGuard = readOnlyGuard;
    }

    public Task<Result<QuerySafetyCheckResult>> ValidateTargetQuerySafetyAsync(
        DatabaseTargetContext target, string query, bool allowSchemaOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ValidateAsync(target, query, allowSchemaOnly,
            rejectMultipleStatements: true, cancellationToken);
    }

    public Task<Result<QuerySafetyCheckResult>> ValidateTargetBatchSafetyAsync(
        DatabaseTargetContext target, string query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ValidateAsync(target, query, allowSchemaOnly: false,
            rejectMultipleStatements: false, cancellationToken);
    }

    private async Task<Result<QuerySafetyCheckResult>> ValidateAsync(
        DatabaseTargetContext target,
        string query,
        bool allowSchemaOnly,
        bool rejectMultipleStatements,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return SqlToAiError.InvalidParameters("Query must not be empty.");
        }

        // Reject database context switching via USE statements across all access levels.
        if (SqlUseStatementDetector.ContainsUseStatement(query))
        {
            return SqlToAiError.SafetyCheckFailed("Switching database context via USE statement is not permitted; specify the target database in the tool arguments.");
        }

        var accessResult = await _accessLevelProvider.GetTargetAccessAsync(target, cancellationToken).ConfigureAwait(false);
        if (accessResult.IsFailure)
        {
            return accessResult.Error;
        }

        AccessLevel accessLevel = accessResult.Value.Level;
        if (accessLevel == AccessLevel.None)
        {
            return AccessDenied.Error(target);
        }

        if (!allowSchemaOnly && accessLevel == AccessLevel.SchemaOnly)
        {
            return SqlToAiError.WriteOperationBlocked(
                $"Database '{target.QualifiedName}' is not permitted to run this query (AccessLevel: {accessLevel}).");
        }

        bool writeAllowed = accessLevel.IsWriteAllowed();
        if (!writeAllowed && !_readOnlyGuard.IsQuerySafe(query))
        {
            return SqlToAiError.WriteOperationBlocked(
                "The query contains mutating SQL statements (e.g. INSERT, UPDATE, DELETE, MERGE, DDL, EXEC) and was rejected in read-only mode.");
        }

        // Script batches allow multiple statements; single-query calls retain their boundary.
        if (rejectMultipleStatements && SqlMultiStatementDetector.ContainsMultipleStatements(query))
        {
            return SqlToAiError.MultipleStatementsForbidden();
        }

        return new QuerySafetyCheckResult(accessLevel, writeAllowed) { Target = target, LoginLevel = accessResult.Value.LoginLevel };
    }
}
