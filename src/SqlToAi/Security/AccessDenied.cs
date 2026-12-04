using SqlToAi.Domain;

namespace SqlToAi.Security;

internal static class AccessDenied
{
    internal static SqlToAiError Error(DatabaseTargetContext target) =>
        SqlToAiError.SafetyCheckFailed($"Database '{target.QualifiedName}' is blocked by security policies (AccessLevel: None).");
}
