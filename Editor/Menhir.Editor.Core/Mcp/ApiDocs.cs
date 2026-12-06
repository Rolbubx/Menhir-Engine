namespace Menhir.Editor.Mcp;

/// <summary>The API documentation the MCP tool <c>help</c> returns: the Markdown files of the Docs folder that describe what scripts and clients can use.</summary>
public static class ApiDocs
{
    /// <summary>The topics, in the order <c>help</c> prints them, with their file in Docs/.</summary>
    public static readonly IReadOnlyList<(string Topic, string File, string Title)> Topics =
    [
        ("scripting", "Scripting.md", "Script API (C and C++)"),
        ("input", "Input.md", "Input"),
        ("mcp", "Mcp.md", "MCP server and its tools"),
    ];

    /// <summary>Topics written from the editor's own classes (see <see cref="ComponentDocs"/>), after the files.</summary>
    public static readonly IReadOnlyList<(string Topic, string Title)> GeneratedTopics =
    [
        ("components", "Scene components: properties, defaults and limits (Camera, Light, MeshRenderer, post-processing...)"),
        ("postprocessing", "Post-processing effects (Bloom, Vignette, Tonemapping...)"),
    ];

    private const string PostProcessingIntro =
        "Post-processing effects are components, like URP's Volume overrides: add them to any entity of the scene (the default scene has " +
        "a \"Global Volume\" entity for them). When a kind of effect appears more than once, the first active one is used. Each has an " +
        "Active flag (the checkbox in its header). In scene files a component is {\"type\": \"Bloom\", \"intensity\": 0.5, ...} with the " +
        "properties below in camelCase; colors are linear.";


    /// <summary>The Docs folder: next to the editor's installation, or in the sources above it. Null when there is none.</summary>
    public static string? FindFolder(string start)
    {
        for (DirectoryInfo? directory = new(start); directory != null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "Docs");
            if (File.Exists(Path.Combine(candidate, Topics[0].File)))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// The documentation of <paramref name="topic"/> ("scripting", "input", "mcp"), or of every topic when it is null or "all".
    /// </summary>
    /// <exception cref="ArgumentException">An unknown topic, or a Docs folder that is missing.</exception>
    public static string Read(string? topic, string startFolder)
    {
        topic = string.IsNullOrWhiteSpace(topic) ? "all" : topic.Trim().ToLowerInvariant();
        var wanted = Topics.Where(t => topic == "all" || t.Topic == topic).ToList();
        bool generated = GeneratedTopics.Any(t => t.Topic == topic);
        if (generated)
            return topic == "components"
                ? "# Scene components\n\n" + ComponentDocs.Generate()
                : "# Post-processing\n\n" + PostProcessingIntro + "\n\n" + ComponentDocs.Generate(ComponentDocs.PostProcessingCategory);
        if (wanted.Count == 0)
            throw new ArgumentException($"Unknown topic '{topic}'. Topics: all, {string.Join(", ", Topics.Select(t => t.Topic).Concat(GeneratedTopics.Select(t => t.Topic)))}.");
        string folder = FindFolder(startFolder)
            ?? throw new ArgumentException("The Docs folder was not found next to the editor. The documentation is at https://github.com/Rolbubx/Menhir-Engine/tree/master/Docs.");

        var text = new System.Text.StringBuilder();
        if (topic == "all")
            text.AppendLine($"# Menhir Engine API documentation\n\nTopics (help {{ topic }}): {string.Join(", ", Topics.Select(t => t.Topic).Concat(GeneratedTopics.Select(t => t.Topic)))}.\n");
        foreach ((_, string file, string title) in wanted)
        {
            string path = Path.Combine(folder, file);
            if (!File.Exists(path))
                continue;
            text.AppendLine($"<!-- {title}: Docs/{file} -->");
            text.AppendLine(File.ReadAllText(path).TrimEnd());
            text.AppendLine();
        }
        if (topic == "all")
        {
            text.AppendLine("<!-- Post-processing: generated from the editor -->\n# Post-processing\n\n" + PostProcessingIntro + "\n\n" + ComponentDocs.Generate(ComponentDocs.PostProcessingCategory) + "\n");
            text.AppendLine("<!-- Scene components: generated from the editor -->\n# Scene components\n\n" + ComponentDocs.Generate());
        }
        return text.ToString().TrimEnd();
    }
}
