using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SqlToAi.Configuration;

internal sealed record RemovedGrant(string Level, string Entry);

internal sealed record SettingsMigration(
    byte[] Bytes,
    IReadOnlyList<string> RemovedKeys,
    IReadOnlyList<RemovedGrant> RemovedGrants,
    IReadOnlyList<string> ConvertedKeys,
    int AddedOptionCount);

internal sealed record SettingsMigrationReport(string SettingsPath, string BackupPath, SettingsMigration Migration)
{
    // Lists key names and grant entries only; values such as passwords are never read into the report.
    internal string Format()
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Settings migrated: '{SettingsPath}'.");
        text.AppendLine(CultureInfo.InvariantCulture, $"Backup of the previous file (comments are kept only there): '{BackupPath}'.");
        text.AppendLine("The backup contains the previous credentials in plain text; delete it once the level logins are configured.");
        if (Migration.RemovedKeys.Count > 0)
            text.AppendLine(CultureInfo.InvariantCulture, $"Removed settings: {string.Join(", ", Migration.RemovedKeys)}.");
        if (Migration.ConvertedKeys.Count > 0)
            text.AppendLine(CultureInfo.InvariantCulture,
                $"Reset to an empty list because 'ExcludeSystemDatabases' now excludes master, model, msdb and tempdb: {string.Join(", ", Migration.ConvertedKeys)}.");
        if (Migration.RemovedGrants.Count > 0)
        {
            string grants = string.Join("; ", Migration.RemovedGrants
                .GroupBy(grant => grant.Level)
                .Select(group => $"{group.Key}: {string.Join(", ", group.Select(grant => grant.Entry))}"));
            text.AppendLine(CultureInfo.InvariantCulture, $"Removed database grants (alias/database per level, not converted into logins): {grants}.");
        }
        if (Migration.AddedOptionCount > 0)
            text.AppendLine(CultureInfo.InvariantCulture, $"Added {Migration.AddedOptionCount} missing options with their defaults.");
        text.Append("Database access is now managed in SQL Server: create one SQL login per access level, map it to the databases it may access " +
            "and configure it under 'SqlToAi:Logins' or 'SqlToAi:Servers:<alias>:Logins'.");
        return text.ToString();
    }
}

// Brings the base settings file to the current model. The shipped template is the single source of
// structure and defaults; Plan is pure so it can be tested without a file system.
internal static class SettingsMigrator
{
    private const string TemplateResourceName = "SqlToAi.appsettings.json";
    private const string SectionName = "SqlToAi";
    private static readonly string[] GrantLevels = ["ReadWrite", "ReadWriteAnonymized", "ReadOnly", "ReadOnlyAnonymized", "SchemaOnly"];
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(15);
    private const int ReplaceAttempts = 5;

    // Property lookups must match the configuration binder, which ignores case.
    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonDocumentOptions DocumentOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Lazy<JsonObject> TemplateRoot = new(LoadTemplate);

    internal static JsonObject Template => (JsonObject)TemplateRoot.Value.DeepClone();

    internal static SettingsMigration? Plan(ReadOnlySpan<byte> json, string settingsPath)
    {
        try
        {
            return PlanCore(json, settingsPath);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // JsonNode materializes objects lazily, so keys repeated with different case surface while the tree is walked.
            throw new ConfigurationStartupException(
                $"Settings cannot be migrated because the JSON is invalid or repeats a key that differs only in case ({exception.GetType().Name}). " +
                $"Settings file: '{settingsPath}'. Correct this manually using the supplied appsettings.json template, then restart.", exception);
        }
    }

    private static SettingsMigration? PlanCore(ReadOnlySpan<byte> json, string settingsPath)
    {
        if (JsonNode.Parse(Utf8Bom.Strip(json), NodeOptions, DocumentOptions) is not JsonObject root) return null;

        JsonObject? section;
        if (root.TryGetPropertyValue(SectionName, out JsonNode? existingSection))
        {
            if (existingSection is not JsonObject existingObject) return null;
            section = existingObject;
        }
        else
        {
            section = new JsonObject();
            root.Add(SectionName, section);
        }

        var removedKeys = new List<string>();
        var removedGrants = new List<RemovedGrant>();
        var convertedKeys = new List<string>();
        int added = 0;
        var schema = (JsonObject)TemplateRoot.Value[SectionName]!;

        RemoveDatabases(section, removedKeys, removedGrants);
        if (section["Servers"] is JsonObject servers)
        {
            var serverSchema = (JsonObject)schema["Servers"]!["primary"]!;
            foreach ((string alias, JsonNode? value) in servers.ToArray())
            {
                if (value is not JsonObject server) continue;
                foreach (string key in RemovedSettings.ServerKeys)
                {
                    if (server.Remove(key)) removedKeys.Add($"{SectionName}:Servers:{alias}:{key}");
                }
                ResetPreviousSystemDatabaseList(server, alias, convertedKeys);
                AddMissing(server, serverSchema, skip: null, ref added);
            }
        }

        AddMissing(section, schema, skip: "Servers", ref added);
        if (removedKeys.Count == 0 && convertedKeys.Count == 0 && added == 0) return null;

        // The migration appends keys, which a flattened ':' key of the same path would be merged with unpredictably.
        RejectFlattenedKeys(root, settingsPath);
        return new SettingsMigration(Encoding.UTF8.GetBytes(root.ToJsonString(WriteOptions)), removedKeys, removedGrants, convertedKeys, added);
    }

    // Files written by the previous migration list the four system databases explicitly. Arrays merge by index
    // across configuration sources, so the list is reset and ExcludeSystemDatabases takes over.
    private static void ResetPreviousSystemDatabaseList(JsonObject server, string alias, List<string> convertedKeys)
    {
        if (server.ContainsKey(nameof(NamedServerOptions.ExcludeSystemDatabases))
            || server[nameof(NamedServerOptions.ExcludedDatabases)] is not JsonArray list
            || list.Count != NamedServerOptions.SystemDatabases.Count)
        {
            return;
        }

        string?[] names = [.. list.Select(item => item is JsonValue value && value.TryGetValue(out string? text) ? text : null)];
        bool previousDefault = names.All(name => name is not null)
            && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length
            && NamedServerOptions.SystemDatabases.All(system => names.Contains(system, StringComparer.OrdinalIgnoreCase));
        if (!previousDefault) return;

        list.Clear();
        convertedKeys.Add($"{SectionName}:Servers:{alias}:{nameof(NamedServerOptions.ExcludedDatabases)}");
    }

    // writeBackup is a seam for tests that need a failing backup write.
    internal static SettingsMigrationReport? Persist(string settingsPath, Action<Stream, byte[]>? writeBackup = null)
    {
        string fullPath = Path.GetFullPath(settingsPath);
        string lockName = @"Local\SqlToAi.SettingsMigration." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())));
        using var mutex = new Mutex(false, lockName);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(LockTimeout);
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }

        if (!acquired) throw WriteFailure(fullPath, "Another process is migrating the file", null);
        try
        {
            // Another instance may have migrated the file since startup read it; plan again from the current content.
            byte[] current = File.ReadAllBytes(fullPath);
            SettingsMigration? migration = Plan(current, fullPath);
            if (migration is null) return null;

            string? backupPath = null;
            string tempPath = $"{fullPath}.tmp-{Guid.NewGuid():N}";
            try
            {
                backupPath = WriteBackup(fullPath, current, writeBackup ?? ((stream, content) => stream.Write(content)));
                File.WriteAllBytes(tempPath, migration.Bytes);
                ReplaceWithRetry(tempPath, fullPath);
                return new SettingsMigrationReport(fullPath, backupPath, migration);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                TryDelete(tempPath);
                if (backupPath is not null) TryDelete(backupPath);
                throw WriteFailure(fullPath, "The file was not changed", exception);
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static ConfigurationStartupException WriteFailure(string settingsPath, string detail, Exception? inner) =>
        new($"Settings migration could not write '{settingsPath}' ({inner?.GetType().Name ?? "Timeout"}). {detail}. " +
            "Check the file permissions or migrate the file manually using the supplied appsettings.json template, then restart.", inner);

    private static string WriteBackup(string settingsPath, byte[] content, Action<Stream, byte[]> write)
    {
        string baseName = $"{settingsPath}.bak-{DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}";
        for (int suffix = 0; ; suffix++)
        {
            string path = suffix == 0 ? baseName : $"{baseName}-{suffix}";
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (File.Exists(path) && suffix < 100)
            {
                continue;
            }

            try
            {
                using (stream) write(stream, content);
                return path;
            }
            catch
            {
                // A truncated backup would look like a valid copy of the credentials-bearing file.
                TryDelete(path);
                throw;
            }
        }
    }

    private static void ReplaceWithRetry(string tempPath, string settingsPath)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Replace(tempPath, settingsPath, destinationBackupFileName: null);
                return;
            }
            catch (IOException) when (attempt < ReplaceAttempts)
            {
                // A concurrent reader can briefly hold the file open without delete sharing.
                Thread.Sleep(50 * attempt);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: the failure being reported matters more than a leftover temporary file.
        }
    }

    private static void RemoveDatabases(JsonObject section, List<string> removedKeys, List<RemovedGrant> removedGrants)
    {
        if (!section.TryGetPropertyValue(RemovedSettings.DatabasesSection, out JsonNode? databases)) return;
        if (databases is JsonObject grants)
        {
            foreach (string level in GrantLevels)
            {
                if (grants[level] is not JsonArray entries) continue;
                foreach (JsonNode? entry in entries)
                {
                    if (entry is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                        removedGrants.Add(new RemovedGrant(level, text));
                }
            }
        }

        section.Remove(RemovedSettings.DatabasesSection);
        removedKeys.Add($"{SectionName}:{RemovedSettings.DatabasesSection}");
    }

    // Existing values, unknown keys and key order stay; only absent keys are appended.
    private static void AddMissing(JsonObject target, JsonObject schema, string? skip, ref int added)
    {
        foreach ((string name, JsonNode? schemaValue) in schema)
        {
            if (skip is not null && string.Equals(name, skip, StringComparison.OrdinalIgnoreCase)) continue;
            if (!target.TryGetPropertyValue(name, out JsonNode? existing))
            {
                target.Add(name, schemaValue?.DeepClone());
                added += CountOptions(schemaValue);
            }
            else if (existing is JsonObject existingObject && schemaValue is JsonObject schemaObject)
            {
                AddMissing(existingObject, schemaObject, skip: null, ref added);
            }
        }
    }

    private static int CountOptions(JsonNode? node) =>
        node is JsonObject { Count: > 0 } obj ? obj.Sum(pair => CountOptions(pair.Value)) : 1;

    // A flattened key such as "SqlToAi:Servers" would collide with the keys the migration adds.
    private static void RejectFlattenedKeys(JsonObject root, string settingsPath)
    {
        foreach ((string name, JsonNode? value) in root)
        {
            if (name.StartsWith($"{SectionName}:", StringComparison.OrdinalIgnoreCase)) throw FlattenedKey(name, settingsPath);
            if (string.Equals(name, SectionName, StringComparison.OrdinalIgnoreCase)) RejectFlattenedKeys(value, settingsPath);
        }
    }

    private static void RejectFlattenedKeys(JsonNode? node, string settingsPath)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach ((string name, JsonNode? value) in obj)
                {
                    if (name.Contains(':', StringComparison.Ordinal)) throw FlattenedKey(name, settingsPath);
                    RejectFlattenedKeys(value, settingsPath);
                }
                break;
            case JsonArray array:
                foreach (JsonNode? item in array) RejectFlattenedKeys(item, settingsPath);
                break;
        }
    }

    private static ConfigurationStartupException FlattenedKey(string name, string settingsPath) =>
        new($"Settings key '{name}' uses ':' as a path delimiter inside the '{SectionName}' section, which the settings migration cannot update. " +
            $"Settings file: '{settingsPath}'. Correct this manually by writing the section as nested objects using the supplied appsettings.json template, then restart.");

    private static JsonObject LoadTemplate()
    {
        using Stream stream = typeof(SettingsMigrator).Assembly.GetManifestResourceStream(TemplateResourceName)
            ?? throw new InvalidOperationException("The settings template resource is missing.");
        return JsonNode.Parse(stream, NodeOptions, DocumentOptions) as JsonObject
            ?? throw new InvalidOperationException("The settings template resource is not a JSON object.");
    }
}
