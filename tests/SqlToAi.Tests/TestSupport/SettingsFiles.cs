using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SqlToAi.Configuration;

namespace SqlToAi.Tests.TestSupport;

internal static class SettingsFiles
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // A file that already matches the template needs no migration, so loading leaves its bytes untouched.
    internal static string Complete(string server = "localhost", string alias = "primary", Action<JsonObject>? customize = null)
    {
        JsonObject root = SettingsMigrator.Template;
        var section = (JsonObject)root["SqlToAi"]!;
        var servers = (JsonObject)section["Servers"]!;
        JsonNode primary = servers["primary"]!.DeepClone();
        servers.Clear();
        primary["Server"] = server;
        servers[alias] = primary;
        customize?.Invoke(root);
        return root.ToJsonString(WriteOptions);
    }
}
