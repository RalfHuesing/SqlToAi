namespace SqlToAi.Security;

public interface IReadOnlyGuard
{
    bool IsQuerySafe(string query);
}
