namespace BeagleTerm.Plugins;

public record PluginManifest
{
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string Author { get; init; } = "";
    public string Description { get; init; } = "";
    public string License { get; init; } = "";
    public string MinBeagleTermVersion { get; init; } = "";
    public required string Directory { get; init; }
    public Dictionary<string, PluginWidgetEntry> Widgets { get; init; } = new();
    public bool Enabled { get; set; } = true;
}

public record PluginWidgetEntry
{
    public required string Component { get; init; }
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
}
