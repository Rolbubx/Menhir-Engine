namespace Menhir.Editor.Projects;

/// <summary>The renderer a project uses, chosen by its template (<see cref="ProjectTemplate.Pipeline"/>).</summary>
public enum RenderPipeline
{
    /// <summary>Menhir Universal Pipeline: the default renderer, with the Hillaire physical sky.</summary>
    Universal,

    /// <summary>
    /// Menhir Super Definition Pipeline: the Universal renderer plus the Nishita physical sky and the volumetric clouds
    /// of the Solcite engine, for high-end looks (heavier on the GPU).
    /// </summary>
    SuperDefinition,
}
