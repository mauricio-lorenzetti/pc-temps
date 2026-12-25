using System.Text.Json.Nodes;

/// <summary>First-run helpers. Platform-specific parts are in Windows/Setup.cs and Linux/Setup.cs.</summary>
static partial class Setup
{
    /// <summary>Creates appsettings.json from the example, with a random private ntfy topic.
    /// Returns true on that first run.</summary>
    public static bool EnsureSettings(string root)
    {
        var target = Path.Combine(root, "appsettings.json");
        var example = Path.Combine(root, "appsettings.example.json");
        if (File.Exists(target) || !File.Exists(example)) return false;

        var node = JsonNode.Parse(File.ReadAllText(example))!;
        node["Alerts"]!["Ntfy"]!["Topic"] = SettingsApi.NewTopic();
        File.WriteAllText(target, node.ToJsonString(new() { WriteIndented = true }));
        return true;
    }
}
