namespace SqlToAi.Configuration;

// Settings of the previous access model. The migration removes them from the base file; every other source is rejected.
internal static class RemovedSettings
{
    internal const string DatabasesSection = "Databases";

    internal static readonly IReadOnlyList<string> ServerKeys = ["UserId", "Password", "IntegratedSecurity", "_CredentialsHint"];

    internal static string? FindServerKey(string name) =>
        ServerKeys.FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));
}

// Editors such as Notepad and Windows PowerShell 5.1 prefix UTF-8 files with a byte order mark that the JSON parsers reject.
internal static class Utf8Bom
{
    private static ReadOnlySpan<byte> Mark => [0xEF, 0xBB, 0xBF];

    internal static byte[] Strip(byte[] content) => content.AsSpan().StartsWith(Mark) ? content[Mark.Length..] : content;

    internal static ReadOnlySpan<byte> Strip(ReadOnlySpan<byte> content) => content.StartsWith(Mark) ? content[Mark.Length..] : content;
}
