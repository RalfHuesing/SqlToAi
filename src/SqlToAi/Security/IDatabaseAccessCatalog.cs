using SqlToAi.Domain;

namespace SqlToAi.Security;

// Level drives the application guards and anonymization. LoginLevel selects the login that connects: it is always a level
// whose login reaches the database, which differs from Level only when ReadOnly and ReadWriteAnonymized meet on one database.
public sealed record TargetAccess(AccessLevel Level, AccessLevel LoginLevel)
{
    public static TargetAccess None { get; } = new(AccessLevel.None, AccessLevel.None);
}

// Note is set when the list may be incomplete or empty for a configuration reason; it is meant for the agent.
public sealed record DatabaseListing(IReadOnlyList<string> Names, string? Note);

public interface IDatabaseAccessCatalog
{
    Task<Result<TargetAccess>> GetAccessAsync(DatabaseTargetContext target, CancellationToken cancellationToken = default);

    Task<Result<DatabaseListing>> ListDatabasesAsync(string serverAlias, CancellationToken cancellationToken = default);
}
