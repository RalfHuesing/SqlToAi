namespace SqlToAi.Security;

public static class SecurityConstants
{
    public const int DefaultRegexTimeoutMs = 200;

    // ReDoS protection: a timed-out match aborts and is treated as "not safe" (fail-closed).
    public static readonly TimeSpan DefaultRegexTimeout = TimeSpan.FromMilliseconds(DefaultRegexTimeoutMs);
}
