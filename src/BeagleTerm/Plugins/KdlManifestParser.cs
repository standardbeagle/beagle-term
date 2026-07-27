using BeagleTerm.Utilities;

namespace BeagleTerm.Plugins;

/// <summary>
/// Purpose-built parser for BeagleTerm plugin manifest.kdl files.
/// Handles the specific KDL subset used by plugin manifests.
/// </summary>
public static class KdlManifestParser
{
    public static PluginManifest Parse(string content, string pluginDirectory)
    {
        var reader = new KdlReader(content);
        string? name = null;
        string? version = null;
        string author = "";
        string description = "";
        string license = "";
        string minVersion = "";
        var widgets = new Dictionary<string, PluginWidgetEntry>();

        if (!reader.TryEnterBlock("plugin"))
        {
            throw new FormatException("manifest.kdl must contain a top-level 'plugin' block");
        }

        while (reader.TryReadNode(out var nodeName, out var nodeValue))
        {
            switch (nodeName)
            {
                case "name":
                    name = nodeValue ?? throw new FormatException("'name' requires a string value");
                    break;
                case "version":
                    version = nodeValue ?? throw new FormatException("'version' requires a string value");
                    break;
                case "author":
                    author = nodeValue ?? "";
                    break;
                case "description":
                    description = nodeValue ?? "";
                    break;
                case "license":
                    license = nodeValue ?? "";
                    break;
                case "widgets":
                    widgets = ParseWidgets(reader);
                    break;
                case "beagleterm":
                    minVersion = ParseBeagleTermBlock(reader);
                    break;
                default:
                    reader.SkipBlock();
                    break;
            }
        }

        if (name is null)
            throw new FormatException("manifest.kdl: missing required 'name' in plugin block");
        if (version is null)
            throw new FormatException("manifest.kdl: missing required 'version' in plugin block");

        return new PluginManifest
        {
            Name = name,
            Version = version,
            Author = author,
            Description = description,
            License = license,
            MinBeagleTermVersion = minVersion,
            Directory = pluginDirectory,
            Widgets = widgets
        };
    }

    private static Dictionary<string, PluginWidgetEntry> ParseWidgets(KdlReader reader)
    {
        var widgets = new Dictionary<string, PluginWidgetEntry>();

        if (!reader.TryEnterCurrentBlock())
            return widgets;

        while (reader.TryReadNode(out var nodeName, out var nodeValue))
        {
            if (nodeName != "widget")
            {
                reader.SkipBlock();
                continue;
            }

            var kind = nodeValue ?? throw new FormatException("'widget' requires a kind string argument");

            if (!reader.TryEnterCurrentBlock())
                throw new FormatException($"widget \"{kind}\" must have a block body");

            string component = "";
            string title = "";
            string description = "";

            while (reader.TryReadNode(out var propName, out var propValue))
            {
                switch (propName)
                {
                    case "component":
                        component = propValue ?? "";
                        break;
                    case "title":
                        title = propValue ?? "";
                        break;
                    case "description":
                        description = propValue ?? "";
                        break;
                    default:
                        reader.SkipBlock();
                        break;
                }
            }

            if (string.IsNullOrEmpty(component))
                throw new FormatException($"widget \"{kind}\" is missing required 'component' property");

            widgets[kind] = new PluginWidgetEntry
            {
                Component = component,
                Title = title,
                Description = description
            };
        }

        return widgets;
    }

    private static string ParseBeagleTermBlock(KdlReader reader)
    {
        string minVersion = "";

        if (!reader.TryEnterCurrentBlock())
            return minVersion;

        while (reader.TryReadNode(out var propName, out var propValue))
        {
            if (propName == "min-version")
                minVersion = propValue ?? "";
            else
                reader.SkipBlock();
        }

        return minVersion;
    }
}

