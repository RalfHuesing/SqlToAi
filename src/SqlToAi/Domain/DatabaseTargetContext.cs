namespace SqlToAi.Domain;

public sealed record DatabaseTargetContext
{
    internal DatabaseTargetContext(string serverAlias, string databaseName)
    {
        ServerAlias = serverAlias;
        DatabaseName = databaseName;
    }

    public string ServerAlias { get; }

    public string DatabaseName { get; }

    public string QualifiedName => $"{ServerAlias}/{DatabaseName}";

    public bool HasSamePolicyIdentity(DatabaseTargetContext other) =>
        string.Equals(ServerAlias, other.ServerAlias, StringComparison.Ordinal)
        && StringComparer.OrdinalIgnoreCase.Equals(DatabaseName, other.DatabaseName);
}
