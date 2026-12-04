using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace SqlToAi.Configuration;

internal sealed class UserConfiguration : IDisposable
{
    private static readonly string[] ObsoleteSectionNames = ["SqlServer", "MetadataProvider", "AnonymizationRules"];

    private enum SettingsSource { Base, Environment }

    private enum PathIssueKind { RemovedKey, UnknownLevel }

    private readonly record struct PathIssue(PathIssueKind Kind, string Display, string? Parent = null);

    private UserConfiguration(string rootDirectory, IConfigurationRoot configuration, SqlToAiOptions options, SettingsMigrationReport? migration)
    {
        RootDirectory = rootDirectory;
        Configuration = configuration;
        Options = options;
        Migration = migration;
    }

    internal string RootDirectory { get; }
    internal IConfigurationRoot Configuration { get; }
    internal SqlToAiOptions Options { get; }
    internal SettingsMigrationReport? Migration { get; }

    internal static UserConfiguration? LoadOrReport(string? rootDirectory = null)
    {
        try
        {
            UserConfiguration loaded = Load(rootDirectory);
            if (loaded.Migration is not null) Console.Error.WriteLine(loaded.Migration.Format());
            return loaded;
        }
        catch (Exception exception) when (exception is ConfigurationStartupException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Configuration startup failed: {exception.Message}");
            return null;
        }
    }

    internal static string ResolveRoot(string? localApplicationData = null)
    {
        string localRoot = localApplicationData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localRoot))
            throw new InvalidOperationException("The Windows Local Application Data directory is unavailable.");
        return Path.GetFullPath(Path.Combine(localRoot, "SqlToAi"));
    }

    // The optional root is an internal seam for isolated tests, never a CLI or environment override.
    internal static UserConfiguration Load(string? rootDirectory = null)
    {
        string root = Path.GetFullPath(rootDirectory ?? ResolveRoot());
        string expectedPath = Path.Combine(root, "appsettings.json");
        IConfigurationRoot? configuration = null;
        try
        {
            CheckObsoleteEnvironmentVariables(expectedPath);

            // Open before constructing providers: even a nonexistent root must fail without creation.
            byte[] baseBytes = Utf8Bom.Strip(File.ReadAllBytes(expectedPath));
            InspectJsonSource(baseBytes, expectedPath, expectedPath, SettingsSource.Base);

            string envName = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Production";
            string envFile = Path.Combine(root, $"appsettings.{envName}.json");
            if (File.Exists(envFile))
            {
                byte[] envBytes = Utf8Bom.Strip(File.ReadAllBytes(envFile));
                InspectJsonSource(envBytes, envFile, expectedPath, SettingsSource.Environment);
            }

            // The migrated content is validated in memory first; the file is only rewritten for a configuration that loads.
            SettingsMigration? pendingMigration = SettingsMigrator.Plan(baseBytes, expectedPath);
            using var baseStream = new MemoryStream(pendingMigration?.Bytes ?? baseBytes);
            configuration = new ConfigurationBuilder()
                .SetBasePath(root)
                .AddJsonStream(baseStream)
                .AddJsonFile($"appsettings.{envName}.json",
                    optional: true, reloadOnChange: false)
                .AddEnvironmentVariables()
                .Build();
            var options = configuration.GetSection("SqlToAi").Get<SqlToAiOptions>() ?? new SqlToAiOptions();
            ConfigurationResolver.Resolve(options, root);
            ConfigurationResolver.Validate(options, expectedPath);
            EnsureWritableDirectory(root);
            SettingsMigrationReport? migration = pendingMigration is null ? null : SettingsMigrator.Persist(expectedPath);
            return new UserConfiguration(root, configuration, options, migration);
        }
        catch (Exception exception) when (exception is ConfigurationStartupException or IOException or UnauthorizedAccessException or FormatException or InvalidOperationException or JsonException)
        {
            (configuration as IDisposable)?.Dispose();
            if (exception is ConfigurationStartupException) throw;
            string reason = exception switch
            {
                FileNotFoundException { FileName: { } missingFile } when !string.Equals(missingFile, expectedPath, StringComparison.OrdinalIgnoreCase)
                    => $"A configured SQL file '{missingFile}' is missing",
                FileNotFoundException or DirectoryNotFoundException => "A required settings file is missing",
                UnauthorizedAccessException => "Settings cannot be read because access is denied",
                FormatException or InvalidDataException or JsonException => "Settings JSON is invalid",
                InvalidOperationException => "A settings value is invalid",
                _ => "Settings could not be read"
            };
            throw new ConfigurationStartupException(
                $"{reason} ({exception.GetType().Name}). Expected base settings file: '{expectedPath}'. " +
                "Create and configure this file manually from the supplied appsettings.json template, then restart.", exception);
        }
    }

    private static void CheckObsoleteEnvironmentVariables(string settingsPath)
    {
        var envVars = Environment.GetEnvironmentVariables();
        foreach (object? keyObj in envVars.Keys)
        {
            if (keyObj is string key)
            {
                string normalizedPath = key.Replace("__", ":", StringComparison.Ordinal);
                if (!normalizedPath.StartsWith("SqlToAi:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? obsoleteSection = GetObsoleteSectionPrefix(normalizedPath);
                if (obsoleteSection is not null && obsoleteSection.StartsWith("SqlToAi.", StringComparison.Ordinal))
                {
                    string sectionName = obsoleteSection["SqlToAi.".Length..];
                    throw new ConfigurationStartupException(
                        $"Obsolete configuration environment setting 'SqlToAi:{sectionName}' detected. Obsolete single-server settings ('SqlServer', 'MetadataProvider', 'AnonymizationRules') have been removed in favor of 'SqlToAi.Servers.<alias>'. " +
                        $"Settings file: '{settingsPath}'. Correct this manually using the supplied appsettings.json template, then restart.");
                }

                // Only the base file is migrated; environment variables are never rewritten.
                if (ClassifyPath(normalizedPath) is { } issue)
                {
                    throw new ConfigurationStartupException($"{DescribeIssue(issue, "environment setting")} Settings file: '{settingsPath}'. {ManualFix}");
                }

                // An environment variable is always a scalar, so it can only set fields below a level entry.
                if (IsLoginObjectPath(normalizedPath))
                {
                    throw new ConfigurationStartupException($"{DescribeNonObject(normalizedPath, "a scalar value", "in an environment setting")} Settings file: '{settingsPath}'. {ManualFix}");
                }
            }
        }
    }

    private const string ManualFix = "Correct this manually using the supplied appsettings.json template, then restart.";

    private static PathIssue? ClassifyPath(string? path)
    {
        if (path is null) return null;
        string[] segments = path.Split(':');
        if (!segments[0].Equals("SqlToAi", StringComparison.OrdinalIgnoreCase) || segments.Length < 2) return null;

        bool servers = segments[1].Equals("Servers", StringComparison.OrdinalIgnoreCase);
        if (segments[1].Equals(RemovedSettings.DatabasesSection, StringComparison.OrdinalIgnoreCase))
            return new PathIssue(PathIssueKind.RemovedKey, $"SqlToAi:{RemovedSettings.DatabasesSection}");
        if (servers && segments.Length >= 4)
        {
            string? removed = RemovedSettings.FindServerKey(segments[3]);
            if (removed is not null) return new PathIssue(PathIssueKind.RemovedKey, $"SqlToAi:Servers:<alias>:{removed}");
        }

        if (segments[1].Equals("Logins", StringComparison.OrdinalIgnoreCase) && segments.Length >= 3 && !IsLevelName(segments[2]))
            return new PathIssue(PathIssueKind.UnknownLevel, segments[2], "SqlToAi:Logins");
        if (servers && segments.Length >= 5 && segments[3].Equals("Logins", StringComparison.OrdinalIgnoreCase) && !IsLevelName(segments[4]))
            return new PathIssue(PathIssueKind.UnknownLevel, segments[4], $"SqlToAi:Servers:{segments[2]}:Logins");
        return null;
    }

    private static bool IsLevelName(string name) =>
        LevelLogins.Levels.Any(level => level.ToString().Equals(name, StringComparison.OrdinalIgnoreCase));

    // The binder silently ignores a scalar, null or array in place of a login object, which would leave the level unconfigured.
    private static bool IsLoginObjectPath(string? path)
    {
        if (path is null) return false;
        string[] segments = path.Split(':');
        if (segments.Length < 2 || !segments[0].Equals("SqlToAi", StringComparison.OrdinalIgnoreCase)) return false;

        int loginsIndex = segments[1].Equals("Logins", StringComparison.OrdinalIgnoreCase) ? 1
            : segments.Length >= 4 && segments[1].Equals("Servers", StringComparison.OrdinalIgnoreCase) && segments[3].Equals("Logins", StringComparison.OrdinalIgnoreCase) ? 3
            : -1;
        return loginsIndex >= 0 && segments.Length <= loginsIndex + 2;
    }

    private static string DescribeNonObject(string path, string found, string location) =>
        $"Login setting '{path}' {location} must be an object but is {found}. Configure one object per access level ({string.Join(", ", LevelLogins.Levels)}) " +
        "with the fields Enabled, UserId, Password, IntegratedSecurity and AllowServerAdmin.";

    private static string DescribeIssue(PathIssue issue, string subject) => issue.Kind == PathIssueKind.RemovedKey
        ? $"Removed configuration {subject} '{issue.Display}' detected. Per-server credentials and the 'Databases' grant lists were replaced by per-level SQL logins ('SqlToAi:Logins:<Level>', 'SqlToAi:Servers:<alias>:Logins:<Level>')."
        : $"Unknown access level '{issue.Display}' under '{issue.Parent}' in a configuration {subject}. Allowed levels: {string.Join(", ", LevelLogins.Levels)}.";

    private static void InspectJsonSource(byte[] jsonBytes, string filePath, string settingsPath, SettingsSource source)
    {
        using var document = JsonDocument.Parse(jsonBytes, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        InspectJsonElement(document.RootElement, null, filePath, settingsPath, source, flattened: false);
    }

    private static void InspectJsonElement(JsonElement element, string? path, string filePath, string settingsPath, SettingsSource source, bool flattened)
    {
        string? obsoleteSection = GetObsoleteSectionPrefix(path);
        if (obsoleteSection is not null)
        {
            throw new ConfigurationStartupException(
                $"Obsolete configuration section '{obsoleteSection}' detected in '{filePath}'. Obsolete single-server settings ('SqlServer', 'MetadataProvider', 'AnonymizationRules') have been removed in favor of 'SqlToAi.Servers.<alias>'. " +
                $"Settings file: '{settingsPath}'. Correct this manually using the supplied appsettings.json template, then restart.");
        }

        // The base file migrates nested removed keys; the environment file and flattened keys must be corrected by hand.
        if (ClassifyPath(path) is { } issue && (issue.Kind == PathIssueKind.UnknownLevel || source == SettingsSource.Environment || flattened))
        {
            throw new ConfigurationStartupException($"{DescribeIssue(issue, "section")} Found in '{filePath}'. Settings file: '{settingsPath}'. {ManualFix}");
        }

        if (element.ValueKind != JsonValueKind.Object && IsLoginObjectPath(path))
        {
            string found = element.ValueKind switch
            {
                JsonValueKind.Array => "an array",
                JsonValueKind.Null => "null",
                _ => "a scalar value"
            };
            throw new ConfigurationStartupException($"{DescribeNonObject(path!, found, $"in '{filePath}'")} Settings file: '{settingsPath}'. {ManualFix}");
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            bool isServersObject = string.Equals(path, "SqlToAi:Servers", StringComparison.OrdinalIgnoreCase);
            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var propertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Duplicates are reported before any child is inspected, so removed keys inside an alias cannot mask them.
            foreach (var property in element.EnumerateObject())
            {
                if (isServersObject)
                {
                    int separator = property.Name.IndexOf(':');
                    string alias = separator < 0 ? property.Name : property.Name[..separator];
                    // Same-spelling flattened fields can configure one alias. A repeated
                    // declaration or another spelling must not be hidden by provider merging.
                    if (!propertyNames.Add(property.Name)
                        || aliases.TryGetValue(alias, out string? firstAlias)
                            && !string.Equals(firstAlias, alias, StringComparison.Ordinal))
                    {
                        throw new ConfigurationStartupException(
                            $"Duplicate server alias detected in '{filePath}' under 'SqlToAi.Servers'. Server aliases must be unique (case-insensitive). " +
                            $"Settings file: '{settingsPath}'. Correct this manually using the supplied appsettings.json template, then restart.");
                    }
                    aliases.TryAdd(alias, alias);
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                // JsonConfigurationProvider treats ':' within a property name as a path delimiter.
                string propertyPath = path is null ? property.Name : $"{path}:{property.Name}";
                InspectJsonElement(property.Value, propertyPath, filePath, settingsPath, source, flattened || property.Name.Contains(':', StringComparison.Ordinal));
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (var item in element.EnumerateArray())
            {
                InspectJsonElement(item, $"{path}:{index.ToString(CultureInfo.InvariantCulture)}", filePath, settingsPath, source, flattened);
                index++;
            }
        }
    }

    private static string? GetObsoleteSectionPrefix(string? path)
    {
        if (path is null) return null;
        foreach (string section in ObsoleteSectionNames)
        {
            if (IsPathPrefix(path, section)) return section;
            if (IsPathPrefix(path, $"SqlToAi:{section}")) return $"SqlToAi.{section}";
        }
        return null;
    }

    private static bool IsPathPrefix(string path, string prefix) =>
        string.Equals(path, prefix, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith($"{prefix}:", StringComparison.OrdinalIgnoreCase);

    internal static void EnsureWritableDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var probe = new FileStream(Path.Combine(directory, $".sqltoai-write-probe-{Guid.NewGuid():N}"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationStartupException(
                $"User data/log directory '{directory}' is not writable ({exception.GetType().Name}). " +
                "Check the configured path and write permissions, then restart.", exception);
        }
    }

    public void Dispose() => (Configuration as IDisposable)?.Dispose();
}

internal sealed class ConfigurationStartupException(string message, Exception? innerException = null) : Exception(message, innerException);
