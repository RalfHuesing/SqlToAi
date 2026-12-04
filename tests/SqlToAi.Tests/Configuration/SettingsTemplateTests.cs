using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using SqlToAi.Configuration;
using SqlToAi.Domain;
using SqlToAi.Tests.TestSupport;

namespace SqlToAi.Tests.Configuration;

public sealed class SettingsTemplateTests
{
    private const string ServerLoginsPrefix = "Servers.primary.Logins";

    [Fact]
    public void ShippedTemplate_BoundValuesEqualCodeDefaults()
    {
        SqlToAiOptions bound = BindTemplate();
        var differences = new List<string>();

        Compare(bound, new SqlToAiOptions(), "", differences);

        Assert.Empty(differences);
    }

    [Fact]
    public void ShippedTemplate_ContainsEveryBindableOption()
    {
        JsonObject section = (JsonObject)SettingsMigrator.Template["SqlToAi"]!;

        string[] missing = CollectOptionPaths(typeof(SqlToAiOptions)).Where(path => !Exists(section, path)).ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void ShippedTemplate_ContainsNoUnknownOptions()
    {
        JsonObject section = (JsonObject)SettingsMigrator.Template["SqlToAi"]!;
        HashSet<string> known = CollectOptionPaths(typeof(SqlToAiOptions)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        string[] unknown = TemplatePaths(section, "").Where(path => !known.Contains(path)).ToArray();

        Assert.Empty(unknown);
    }

    [Fact]
    public void ShippedTemplate_ServerLoginEntriesOnlyCarryAllowServerAdminAndInherit()
    {
        JsonObject logins = (JsonObject)SettingsMigrator.Template["SqlToAi"]!["Servers"]!["primary"]!["Logins"]!;

        Assert.Equal(LevelLogins.Levels.Count, logins.Count);
        Assert.All(logins, entry =>
        {
            var login = Assert.IsType<JsonObject>(entry.Value);
            var property = Assert.Single(login);
            Assert.Equal(nameof(LevelLoginOptions.AllowServerAdmin), property.Key);
            Assert.False(property.Value!.GetValue<bool>());
        });

        SqlToAiOptions options = BindTemplate();
        foreach (AccessLevel level in LevelLogins.Levels)
        {
            var entry = options.Servers["primary"].Logins.Get(level)!;
            Assert.False(entry.IsConfigured);
            Assert.True(entry.Enabled);
        }
    }

    [Fact]
    public void ShippedTemplate_AllowsNoServerAdminByDefault()
    {
        SqlToAiOptions options = BindTemplate();

        Assert.All(LevelLogins.Levels, level => Assert.False(options.Logins.Get(level)!.AllowServerAdmin));
        Assert.Equal(30, options.Discovery.CommandTimeoutSeconds);
    }

    [Fact]
    public void ExplicitDefaultExcludedDatabases_BehaveLikeAbsentList()
    {
        SqlToAiOptions explicitList = BindJson("""{"SqlToAi":{"Servers":{"a":{"Server":"x","ExcludedDatabases":["master","model","msdb","tempdb"]}}}}""");
        SqlToAiOptions absent = BindJson("""{"SqlToAi":{"Servers":{"a":{"Server":"x"}}}}""");

        Assert.Equal(absent.Servers["a"].EffectiveExcludedDatabases, explicitList.Servers["a"].EffectiveExcludedDatabases);
        Assert.Equal(NamedServerOptions.DefaultExcludedDatabases, explicitList.Servers["a"].EffectiveExcludedDatabases);
    }

    private static SqlToAiOptions BindTemplate() => BindJson(SettingsMigrator.Template.ToJsonString());

    private static SqlToAiOptions BindJson(string json)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        IConfigurationRoot configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        return configuration.GetSection("SqlToAi").Get<SqlToAiOptions>()!;
    }

    private static bool Exists(JsonObject root, string path)
    {
        JsonNode? node = root;
        foreach (string segment in path.Split('.'))
        {
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(segment, out node)) return false;
        }
        return true;
    }

    private static IEnumerable<string> TemplatePaths(JsonObject node, string prefix)
    {
        foreach ((string name, JsonNode? value) in node)
        {
            string path = prefix.Length == 0 ? name : $"{prefix}.{name}";
            yield return path;
            if (value is JsonObject child)
            {
                foreach (string nested in TemplatePaths(child, path)) yield return nested;
            }
        }
    }

    private static bool IsOption(PropertyInfo property) =>
        property.GetMethod is { IsPublic: true } && property.SetMethod is { IsPublic: true };

    private static IEnumerable<string> CollectOptionPaths(Type type, string prefix = "")
    {
        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(IsOption))
        {
            string path = prefix.Length == 0 ? property.Name : $"{prefix}.{property.Name}";
            yield return path;

            Type propertyType = property.PropertyType;
            if (propertyType.IsGenericType && propertyType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                // The template shows one example alias; its Servers.<alias> object is the schema for every alias.
                string alias = $"{path}.primary";
                yield return alias;
                foreach (string nested in CollectOptionPaths(propertyType.GetGenericArguments()[1], alias)) yield return nested;
            }
            else if (IsSection(propertyType))
            {
                foreach (string nested in CollectOptionPaths(propertyType, path))
                {
                    // Server login entries only carry AllowServerAdmin, so that they inherit the rest of the global login.
                    if (IsBelowServerLoginEntry(nested) && !nested.EndsWith("." + nameof(LevelLoginOptions.AllowServerAdmin), StringComparison.Ordinal)) continue;
                    yield return nested;
                }
            }
        }
    }

    private static bool IsBelowServerLoginEntry(string path) =>
        path.StartsWith(ServerLoginsPrefix + ".", StringComparison.Ordinal) && path.Count(c => c == '.') > ServerLoginsPrefix.Count(c => c == '.') + 1;

    private static bool IsSection(Type type) => type.IsClass && type != typeof(string) && !type.IsGenericType;

    private static void Compare(object actual, object expected, string path, List<string> differences)
    {
        foreach (PropertyInfo property in actual.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(IsOption))
        {
            string propertyPath = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
            object? actualValue = property.GetValue(actual);
            object? expectedValue = property.GetValue(expected);
            Type propertyType = property.PropertyType;

            if (propertyType.IsGenericType && propertyType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                var servers = (System.Collections.IDictionary)actualValue!;
                Assert.True(servers.Contains("primary"), $"{propertyPath} must contain the example alias 'primary'.");
                Compare(servers["primary"]!, Activator.CreateInstance(propertyType.GetGenericArguments()[1])!, $"{propertyPath}.primary", differences);
            }
            else if (IsSection(propertyType))
            {
                Compare(actualValue!, expectedValue!, propertyPath, differences);
            }
            else if (actual is NamedServerOptions server && property.Name == nameof(NamedServerOptions.ExcludedDatabases))
            {
                // Absent and empty both mean the defaults; compare what is effective.
                if (!server.EffectiveExcludedDatabases.SequenceEqual(((NamedServerOptions)expected).EffectiveExcludedDatabases))
                    differences.Add(propertyPath);
            }
            else if (!Equals(Normalize(actualValue), Normalize(expectedValue)))
            {
                differences.Add($"{propertyPath}: template '{actualValue}', default '{expectedValue}'");
            }
        }
    }

    // Optional text options default to null in code and to an empty string in the template.
    private static object? Normalize(object? value) => value is string { Length: 0 } ? null : value;
}
