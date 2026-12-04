using SqlToAi.Domain;

namespace SqlToAi.Database;

public interface IQueryTokenResolver
{
    // Tokens issued for another target and unrecognized tokens stay literal SQL text.
    string ResolveTokens(string query, DatabaseTargetContext target);
}
