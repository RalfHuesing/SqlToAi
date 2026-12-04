namespace SqlToAi.Domain;

public sealed record ParsedDatabaseTarget
{
    internal ParsedDatabaseTarget(string serverAlias, string databaseName)
    {
        ServerAlias = serverAlias;
        DatabaseName = databaseName;
    }

    public string ServerAlias { get; }

    public string DatabaseName { get; }
}
