using System.Numerics;
using ImGuiNET;
using Menhir.Editor.Building;

namespace Menhir.Editor.UI;

/// <summary>The loading screen shown while a project is being set up (see <see cref="ProjectSetup"/>).</summary>
public static class SetupScreen
{
    public static void Draw(ProjectSetup setup)
    {
        ImGuiViewportPtr viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.SetNextWindowViewport(viewport.ID);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove |
                                       ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking |
                                       ImGuiWindowFlags.NoBringToFrontOnFocus;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        bool visible = ImGui.Begin("##setup", flags);
        ImGui.PopStyleVar(2);
        if (visible)
        {
            float width = MathF.Min(420f, viewport.Size.X * 0.7f);
            float lineHeight = ImGui.GetFrameHeight();
            ImGui.SetCursorPos(new Vector2((viewport.Size.X - width) / 2f, viewport.Size.Y / 2f - lineHeight * 2.5f));
            ImGui.BeginGroup();
            ImGui.Text($"Setting up {setup.ProjectName}");
            ImGui.Spacing();

            ImGui.PushStyleColor(ImGuiCol.PlotHistogram, EditorTheme.AccentBright);
            ImGui.PushStyleColor(ImGuiCol.FrameBg, EditorTheme.Field);
            ImGui.ProgressBar(setup.Progress, new Vector2(width, lineHeight * 0.6f), "");
            ImGui.PopStyleColor(2);

            ImGui.TextColored(EditorTheme.TextDim, $"{setup.Step}  ({setup.Done}/{setup.Total})");
            ImGui.TextColored(EditorTheme.TextDim, "Done once per project; the editor opens right after.");
            ImGui.EndGroup();
        }
        ImGui.End();
    }
}
