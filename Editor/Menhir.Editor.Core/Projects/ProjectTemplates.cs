namespace Menhir.Editor.Projects;

/// <param name="Id">Saved in ProjectSettings.json as the project type.</param>
/// <param name="Pipeline">The renderer of projects made from it.</param>
public sealed record ProjectTemplate(string Id, string DisplayName, string Description,
    RenderPipeline Pipeline = RenderPipeline.Universal);

/// <summary>The kinds of project the New Project page offers.</summary>
public static class ProjectTemplates
{
    public static readonly ProjectTemplate UniversalPipeline = new(
        "MenhirUniversalPipeline",
        "Menhir Universal Pipeline",
        "The default renderer, for 3D games on every platform.");

    public static readonly ProjectTemplate SuperDefinitionPipeline = new(
        "MenhirSuperDefinitionPipeline",
        "Menhir Super Definition Pipeline",
        "The Universal renderer plus the Nishita physical sky and volumetric clouds, for high-end looks. Heavier on the GPU.",
        RenderPipeline.SuperDefinition);

    public static IReadOnlyList<ProjectTemplate> All { get; } = [UniversalPipeline, SuperDefinitionPipeline];

    public static ProjectTemplate? Find(string id) => All.FirstOrDefault(t => t.Id == id);
}
