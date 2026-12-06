using System.Numerics;
using ImGuiNET;
using Menhir.Editor.Assets;
using Menhir.Editor.Logging;
using Menhir.Editor.Projects;
using Menhir.Editor.UI.Dialogs;
using Menhir.Editor.Mcp;
using Menhir.Editor.Updates;

namespace Menhir.Editor.UI.Hub;

/// <summary>
/// Where projects are opened and created, like Unity Hub. It fills the window when the
/// editor starts without a project, and opens as a large popup from File > New / Open Project.
/// </summary>
public sealed class ProjectHub
{
    public enum Page
    {
        Projects,
        Installs,
        Mcp,
        NewProject,
    }

    private enum SortBy
    {
        Modified,
        Name,
    }

    private sealed record ProjectEntry(string Path, string Name, string Type, bool Exists, bool IsSample, bool IsRemote, DateTime? Modified);

    private const string ModalId = "Menhir Hub";
    private const float LabelWidth = 150f;

    private readonly EditorPreferences _preferences;
    private readonly Action<Project> _openProject;
    private readonly string? _samplePath;
    private readonly Func<Release?> _availableUpdate;
    private readonly EditorMcpService? _mcp;
    private readonly Action<bool>? _setMcpEnabled;
    private bool _showToken;
    private readonly FolderPickerPopup _folderPicker = new();

    private Page _page = Page.Projects;
    private bool _openModalRequested;
    private bool _closeModalRequested;
    private string? _error;

    // Projects page
    private string _search = "";
    private SortBy _sortBy = SortBy.Modified;
    private bool _sortDescending = true;
    private List<ProjectEntry> _entries = [];
    private double _entriesBuiltAt = double.NegativeInfinity;
    private bool _entriesDirty = true;

    // Installs page
    private List<MenhirInstallation> _installs = [];
    private bool _installsDirty = true;

    // New Project page
    private int _templateIndex;
    private string _newName = "My Project";
    private string _newDirectory;
    private string _newRemote = "";
    private OwnerLeavePolicy _ownerLeavePolicy = OwnerLeavePolicy.TerminateAndSave;
    private AssetDelivery _assetDelivery = AssetDelivery.EncryptedCopy;

    public ProjectHub(EditorPreferences preferences, Action<Project> openProject, string? samplePath, Func<Release?>? availableUpdate = null,
        EditorMcpService? mcp = null, Action<bool>? setMcpEnabled = null)
    {
        _mcp = mcp;
        _setMcpEnabled = setMcpEnabled;
        _preferences = preferences;
        _openProject = openProject;
        _samplePath = samplePath;
        _availableUpdate = availableUpdate ?? (() => null);
        _newDirectory = DefaultProjectsDirectory();
    }

    /// <summary>Opens the hub as a popup on <paramref name="page"/> (when a project is already open).</summary>
    public void Show(Page page)
    {
        SetPage(page);
        _openModalRequested = true;
    }

    /// <summary>The hub as the whole window, when no project is open.</summary>
    public void DrawFullscreen()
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
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        bool visible = ImGui.Begin("##hub", flags);
        ImGui.PopStyleVar(3);
        if (visible)
            DrawBody();
        ImGui.End();
        _closeModalRequested = false;
    }

    /// <summary>The hub as a popup; call every frame (it only shows after <see cref="Show"/>).</summary>
    public void DrawModal()
    {
        if (_openModalRequested)
        {
            ImGui.OpenPopup(ModalId);
            _openModalRequested = false;
        }

        ImGuiViewportPtr viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowSize(Vector2.Min(new Vector2(980, 620), viewport.WorkSize * 0.92f), ImGuiCond.Appearing);
        ImGui.SetNextWindowPos(viewport.GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        bool open = true;
        bool visible = ImGui.BeginPopupModal(ModalId, ref open, ImGuiWindowFlags.NoSavedSettings);
        ImGui.PopStyleVar();
        if (!visible)
            return;

        DrawBody();
        if (_closeModalRequested || ImGui.IsKeyPressed(ImGuiKey.Escape) && !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId))
            ImGui.CloseCurrentPopup();
        _closeModalRequested = false;
        ImGui.EndPopup();
    }

    private void DrawBody()
    {
        DrawSidebar();
        ImGui.SameLine(0, 0);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(32, 24));
        bool visible = ImGui.BeginChild("##page", Vector2.Zero, ImGuiChildFlags.AlwaysUseWindowPadding);
        ImGui.PopStyleVar();
        if (visible)
        {
            switch (_page)
            {
                case Page.Projects:
                    DrawProjectsPage();
                    break;
                case Page.Installs:
                    DrawInstallsPage();
                    break;
                case Page.Mcp:
                    DrawMcpPage();
                    break;
                default:
                    DrawNewProjectPage();
                    break;
            }
            // In this child, so it shares the ID stack of the Browse buttons that open it.
            _folderPicker.Draw();
        }
        ImGui.EndChild();
    }

    private void DrawSidebar()
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.TabBar);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(14, 20));
        bool visible = ImGui.BeginChild("##sidebar", new Vector2(240, 0), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
        if (visible)
        {
            // Logo and name.
            Vector2 logo = ImGui.GetCursorScreenPos();
            Tile(ImGui.GetWindowDrawList(), logo, 30, "M", EditorTheme.Accent);
            ImGui.SetCursorScreenPos(logo + new Vector2(40, 0));
            ImGui.PushFont(EditorFonts.Bold);
            ImGui.TextUnformatted("Menhir");
            ImGui.PopFont();
            ImGui.SetCursorScreenPos(logo + new Vector2(40, ImGui.GetTextLineHeight() + 1));
            ImGui.TextDisabled("Hub");
            ImGui.SetCursorScreenPos(logo + new Vector2(0, 52));

            ImGui.PushStyleVar(ImGuiStyleVar.SelectableTextAlign, new Vector2(0, 0.5f));
            Vector2 size = new(0, ImGui.GetFrameHeight() + 10);
            if (ImGui.Selectable($"  {Icons.Project}   Projects", _page is Page.Projects or Page.NewProject, ImGuiSelectableFlags.None, size))
                SetPage(Page.Projects);
            if (ImGui.Selectable($"  {Icons.Layers}   Installs", _page == Page.Installs, ImGuiSelectableFlags.None, size))
                SetPage(Page.Installs);
            if (ImGui.Selectable($"  {Icons.Settings}   MCP", _page == Page.Mcp, ImGuiSelectableFlags.None, size))
                SetPage(Page.Mcp);
            ImGui.PopStyleVar();

            // Version and update, at the bottom.
            Release? update = _availableUpdate();
            float footer = ImGui.GetTextLineHeightWithSpacing() * (update != null ? 3 : 1);
            ImGui.SetCursorPosY(ImGui.GetWindowHeight() - footer - ImGui.GetStyle().WindowPadding.Y);
            if (update != null)
            {
                ImGui.TextColored(EditorTheme.AccentBright, $"{Icons.Info}  Menhir {update.Version} is out");
                ImGui.TextDisabled("See the Installs page");
            }
            ImGui.TextDisabled($"Menhir {UpdateChecker.CurrentVersion}");
        }
        ImGui.EndChild();
    }

    private void SetPage(Page page)
    {
        _page = page;
        _error = null;
        _entriesDirty = true;
        _installsDirty = true;
    }

    /// <summary>A big title, with a smaller dimmed line below it.</summary>
    private static void PageTitle(string title, string? subtitle = null)
    {
        ImGui.PushFont(EditorFonts.Bold);
        ImGui.SetWindowFontScale(1.5f);
        ImGui.TextUnformatted(title);
        ImGui.SetWindowFontScale(1f);
        ImGui.PopFont();
        if (subtitle != null)
            ImGui.TextDisabled(subtitle);
    }

    private static void SectionTitle(string title)
    {
        ImGui.Spacing();
        ImGui.PushFont(EditorFonts.Bold);
        ImGui.SeparatorText(title);
        ImGui.PopFont();
    }

    /// <summary>A rounded square with a letter in it, in <paramref name="color"/> (a project's or an install's icon).</summary>
    private static void Tile(ImDrawListPtr drawList, Vector2 min, float size, string letter, Vector4 color)
    {
        drawList.AddRectFilled(min, min + new Vector2(size), ImGui.GetColorU32(color), 6f);
        ImGui.PushFont(EditorFonts.Bold);
        Vector2 text = ImGui.CalcTextSize(letter);
        drawList.AddText(min + (new Vector2(size) - text) / 2, 0xFFFFFFFF, letter);
        ImGui.PopFont();
    }

    private static readonly Vector4[] TilePalette =
    [
        new(0.17f, 0.36f, 0.53f, 1f), new(0.55f, 0.32f, 0.18f, 1f), new(0.25f, 0.46f, 0.30f, 1f),
        new(0.45f, 0.27f, 0.50f, 1f), new(0.52f, 0.22f, 0.27f, 1f), new(0.20f, 0.45f, 0.48f, 1f),
    ];

    private static Vector4 TileColor(string name)
    {
        int hash = 17;
        foreach (char c in name)
            hash = hash * 31 + c;
        return TilePalette[(hash & 0x7FFFFFFF) % TilePalette.Length];
    }

    private static string Initial(string name) => name.Trim().Length > 0 ? name.Trim()[..1].ToUpperInvariant() : "?";

    // ---- Projects ----------------------------------------------------------------------------

    private void DrawProjectsPage()
    {
        // Title on the left; search, Open and New project on the right.
        ImGuiStylePtr style = ImGui.GetStyle();
        float openWidth = ButtonWidth("Open"), newWidth = ButtonWidth("New project");
        float search = 240f;
        float right = ImGui.GetContentRegionAvail().X;
        Vector2 titlePos = ImGui.GetCursorPos();
        PageTitle("Projects");
        float afterTitle = ImGui.GetCursorPosY();

        ImGui.SetCursorPos(new Vector2(titlePos.X + right - search - openWidth - newWidth - style.ItemSpacing.X * 2, titlePos.Y + 2));
        ImGui.SetNextItemWidth(search);
        ImGui.InputTextWithHint("##search", $"{Icons.Search}  Search", ref _search, 128);
        ImGui.SameLine();
        if (ImGui.Button("Open", new Vector2(openWidth, 0)))
            _folderPicker.Open(DefaultProjectsDirectory(), OpenFromFolder);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Open a project from its folder (the one that contains Assets/)");
        ImGui.SameLine();
        if (EditorTheme.PrimaryButton("New project", new Vector2(newWidth, 0)))
            SetPage(Page.NewProject);

        ImGui.SetCursorPosY(afterTitle + 14);
        ErrorLine();
        RefreshEntries();

        List<ProjectEntry> shown = FilterAndSort();
        if (_entries.Count == 0)
        {
            DrawEmptyProjects();
            return;
        }
        DrawProjectHeader();
        ImGui.Separator();
        if (!ImGui.BeginChild("##projectList", Vector2.Zero))
        {
            ImGui.EndChild();
            return;
        }
        if (shown.Count == 0)
            ImGui.TextDisabled("No project matches your search.");
        string? remove = null;
        foreach (ProjectEntry entry in shown)
            DrawProjectRow(entry, ref remove);
        ImGui.EndChild();

        if (remove != null)
        {
            _preferences.RecentProjects.RemoveAll(p => SamePath(p, remove));
            _preferences.Save(EditorPaths.PreferencesFile);
            _entriesDirty = true;
        }
    }

    private void DrawEmptyProjects()
    {
        ImGui.Dummy(new Vector2(0, 60));
        float width = ImGui.GetContentRegionAvail().X;
        void Centered(string text, bool dim)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (width - ImGui.CalcTextSize(text).X) / 2);
            if (dim)
                ImGui.TextDisabled(text);
            else
                ImGui.TextUnformatted(text);
        }
        Centered("No projects yet", false);
        Centered("Create your first one, or open a folder that contains Assets/.", true);
        ImGui.Spacing();
        ImGui.Spacing();
        float both = ButtonWidth("New project") + ButtonWidth("Open") + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (width - both) / 2);
        if (EditorTheme.PrimaryButton("New project", new Vector2(ButtonWidth("New project"), ImGui.GetFrameHeight() + 6)))
            SetPage(Page.NewProject);
        ImGui.SameLine();
        if (ImGui.Button("Open", new Vector2(ButtonWidth("Open"), ImGui.GetFrameHeight() + 6)))
            _folderPicker.Open(DefaultProjectsDirectory(), OpenFromFolder);
    }

    /// <summary>Where the Type and Modified columns start, from the list's left edge.</summary>
    private static (float Type, float Modified) Columns(float width) => (width * 0.50f, width * 0.72f);

    private void DrawProjectHeader()
    {
        (float type, float modified) = Columns(ImGui.GetContentRegionAvail().X);
        float start = ImGui.GetCursorPosX();
        void Header(string label, float x, SortBy? sort)
        {
            ImGui.SetCursorPosX(start + x + 8);
            string arrow = sort == _sortBy ? (_sortDescending ? "  ↓" : "  ↑") : "";
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
            ImGui.TextUnformatted(label + arrow);
            ImGui.PopStyleColor();
            if (sort is { } by && ImGui.IsItemClicked())
            {
                if (_sortBy == by)
                    _sortDescending = !_sortDescending;
                else
                {
                    _sortBy = by;
                    _sortDescending = by == SortBy.Modified;
                }
            }
            if (sort != null && ImGui.IsItemHovered())
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ImGui.SameLine();
        }
        Header("NAME", 0, SortBy.Name);
        Header("TYPE", type, null);
        Header("MODIFIED", modified, SortBy.Modified);
        ImGui.NewLine();
    }

    private void DrawProjectRow(ProjectEntry entry, ref string? remove)
    {
        const float rowHeight = 62f;
        ImGui.PushID(entry.Path);
        Vector2 min = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        (float typeX, float modifiedX) = Columns(width);

        ImGui.BeginDisabled(!entry.Exists);
        bool clicked = ImGui.Selectable("##row", false, ImGuiSelectableFlags.AllowOverlap, new Vector2(0, rowHeight - 4));
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && !entry.Exists)
            ImGui.SetTooltip("This folder is missing or no longer a project.");

        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        uint dim = ImGui.GetColorU32(EditorTheme.TextDim);
        uint text = ImGui.GetColorU32(entry.Exists ? EditorTheme.Text : EditorTheme.TextDim);
        float y = min.Y + 6;

        Tile(drawList, new Vector2(min.X + 8, min.Y + 6), 42, Initial(entry.Name), entry.Exists ? TileColor(entry.Name) : EditorTheme.Button);
        float nameX = min.X + 8 + 42 + 14;
        drawList.PushClipRect(new Vector2(nameX, min.Y), new Vector2(min.X + typeX - 8, min.Y + rowHeight), true);
        ImGui.PushFont(EditorFonts.Bold);
        drawList.AddText(new Vector2(nameX, y), text, entry.Name);
        float nameWidth = ImGui.CalcTextSize(entry.Name).X;
        ImGui.PopFont();
        string tag = !entry.Exists ? "Missing" : entry.IsSample ? "Sample" : entry.IsRemote ? "Remote" : "";
        if (tag.Length > 0)
            drawList.AddText(new Vector2(nameX + nameWidth + 10, y), ImGui.GetColorU32(entry.Exists ? EditorTheme.AccentBright : EditorTheme.Warning), tag);
        drawList.AddText(new Vector2(nameX, y + ImGui.GetTextLineHeight() + 3), dim, entry.Path);
        drawList.PopClipRect();

        float centerY = min.Y + (rowHeight - 4 - ImGui.GetTextLineHeight()) / 2;
        drawList.AddText(new Vector2(min.X + typeX + 8, centerY), dim, entry.Type);
        string modified = entry.Modified is { } m ? RelativeTime.Format(m, DateTime.Now) : "—";
        drawList.AddText(new Vector2(min.X + modifiedX + 8, centerY), dim, modified);

        // The menu button, over the row's right end.
        ImGui.SetCursorScreenPos(new Vector2(min.X + width - 36, min.Y + (rowHeight - 4 - ImGui.GetFrameHeight()) / 2));
        if (ImGui.Button(Icons.More, new Vector2(30, 0)))
            ImGui.OpenPopup("##rowMenu");
        bool open = false;
        if (ImGui.BeginPopup("##rowMenu"))
        {
            if (ImGui.MenuItem($"{Icons.Play}  Open", null, false, entry.Exists))
                open = true;
            if (ImGui.MenuItem($"{Icons.FolderOpen}  Show in File Explorer", null, false, entry.Exists))
                ShowInExplorer(entry.Path);
            if (ImGui.MenuItem($"{Icons.Copy}  Copy Path"))
                ImGui.SetClipboardText(entry.Path);
            ImGui.Separator();
            if (ImGui.MenuItem($"{Icons.Close}  Remove from List", null, false, !entry.IsSample))
                remove = entry.Path;
            ImGui.EndPopup();
        }
        ImGui.SetCursorScreenPos(new Vector2(min.X, min.Y + rowHeight));
        ImGui.PopID();

        if ((clicked || open) && entry.Exists)
            TryOpen(entry.Path);
    }

    private void RefreshEntries()
    {
        double now = ImGui.GetTime();
        if (!_entriesDirty && now - _entriesBuiltAt < 3)
            return;
        _entriesDirty = false;
        _entriesBuiltAt = now;

        List<string> paths = _preferences.RecentProjects.ToList();
        if (_samplePath != null && !paths.Any(p => SamePath(p, _samplePath)))
            paths.Add(_samplePath);
        _entries = paths.Select(path =>
        {
            bool exists = Project.IsProjectFolder(path);
            ProjectSettings? settings = exists ? Project.ReadSettings(path) : null;
            string name = settings is { Name.Length: > 0 } ? settings.Name : Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            string type = ProjectTemplates.Find(settings?.Type ?? "")?.DisplayName ?? settings?.Type ?? "";
            return new ProjectEntry(path, name, type, exists, _samplePath != null && SamePath(path, _samplePath),
                settings?.Remote != null, exists ? Project.LastModified(path) : null);
        }).ToList();
    }

    private List<ProjectEntry> FilterAndSort()
    {
        string search = _search.Trim();
        IEnumerable<ProjectEntry> shown = _entries.Where(e => search.Length == 0 ||
            e.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || e.Path.Contains(search, StringComparison.OrdinalIgnoreCase));
        IOrderedEnumerable<ProjectEntry> sorted = _sortBy == SortBy.Name
            ? (_sortDescending ? shown.OrderByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase) : shown.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            : (_sortDescending ? shown.OrderByDescending(e => e.Modified ?? DateTime.MinValue) : shown.OrderBy(e => e.Modified ?? DateTime.MinValue));
        return sorted.ToList();
    }

    /// <summary>Open from the folder picker: it has to be a project folder.</summary>
    private void OpenFromFolder(string folder)
    {
        if (!Project.IsProjectFolder(folder.Trim()))
        {
            _error = $"'{folder}' is not a Menhir project (no Assets folder).";
            return;
        }
        TryOpen(folder.Trim());
    }

    private void TryOpen(string path)
    {
        try
        {
            Project project = Project.Open(path);
            _error = null;
            _closeModalRequested = true;
            _openProject(project);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _error = e.Message;
            Log.Error($"Could not open project '{path}': {e.Message}");
        }
    }

    private static void ShowInExplorer(string folder) => Shell(folder);

    private static void OpenUrl(string url) => Shell(url);

    private static void Shell(string target)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            Log.Warning($"Could not open {target}: {e.Message}");
        }
    }

    // ---- Installs ----------------------------------------------------------------------------

    private void DrawInstallsPage()
    {
        float locate = ButtonWidth("Locate");
        float right = ImGui.GetContentRegionAvail().X;
        Vector2 titlePos = ImGui.GetCursorPos();
        PageTitle("Installs", "The Menhir editors on this computer.");
        float afterTitle = ImGui.GetCursorPosY();
        ImGui.SetCursorPos(new Vector2(titlePos.X + right - locate, titlePos.Y + 2));
        if (ImGui.Button("Locate", new Vector2(locate, 0)))
            _folderPicker.Open(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), LocateInstall);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Add an installation from its folder (the one that contains Editor/)");
        ImGui.SetCursorPosY(afterTitle + 14);
        ErrorLine();

        if (_installsDirty)
        {
            _installsDirty = false;
            _installs = InstallationFinder.Find(_preferences.InstallLocations);
        }

        DrawUpdateBanner();

        // The editor running now, when it is not an installation (it was built from the sources).
        if (_installs.All(i => !i.IsCurrent))
            DrawInstallRow(Path.GetFullPath(AppContext.BaseDirectory), UpdateChecker.CurrentVersion, null, isCurrent: true, sources: true, null);

        foreach (MenhirInstallation install in _installs)
            DrawInstallRow(install.Folder, install.Version, install.Compiler, install.IsCurrent, sources: false, install);
        if (_installs.Count == 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("No installation found in the usual folders. Use Locate to add one, or install Menhir from");
            ImGui.TextDisabled($"github.com/{UpdateChecker.Repository}/releases");
            ImGui.Spacing();
            if (ImGui.Button("Open the releases page"))
                OpenUrl($"https://github.com/{UpdateChecker.Repository}/releases/latest");
        }
    }

    private void DrawUpdateBanner()
    {
        if (_availableUpdate() is not { } release)
            return;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.Accent);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(14, 10));
        if (ImGui.BeginChild("##update", new Vector2(0, ImGui.GetTextLineHeight() * 2 + 26), ImGuiChildFlags.AlwaysUseWindowPadding))
        {
            float buttonX = ImGui.GetContentRegionAvail().X - ButtonWidth("Release notes");
            ImGui.PushFont(EditorFonts.Bold);
            ImGui.TextUnformatted($"Menhir {release.Version} is available");
            ImGui.PopFont();
            ImGui.TextUnformatted($"You have {UpdateChecker.CurrentVersion}. Open a project, then File → Update Editor.");
            ImGui.SetCursorPos(new Vector2(ImGui.GetCursorPosX() + buttonX, ImGui.GetWindowHeight() / 2 - ImGui.GetFrameHeight() / 2));
            if (ImGui.Button("Release notes", new Vector2(ButtonWidth("Release notes"), 0)))
                OpenUrl($"https://github.com/{UpdateChecker.Repository}/releases/tag/{release.Tag}");
        }
        ImGui.EndChild();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor();
        ImGui.Spacing();
    }

    private void DrawInstallRow(string folder, Version? version, string? compiler, bool isCurrent, bool sources, MenhirInstallation? install)
    {
        const float rowHeight = 76f;
        ImGui.PushID(folder);
        Vector2 min = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, min + new Vector2(width, rowHeight - 6), ImGui.GetColorU32(EditorTheme.Field), 6f);

        Tile(drawList, new Vector2(min.X + 12, min.Y + 12), 42, "M", isCurrent ? EditorTheme.Accent : EditorTheme.Button);
        float x = min.X + 12 + 42 + 14;
        float y = min.Y + 9;
        string title = sources ? "Built from the sources" : $"Menhir {(version?.ToString() ?? "?")}";
        ImGui.PushFont(EditorFonts.Bold);
        drawList.AddText(new Vector2(x, y), ImGui.GetColorU32(EditorTheme.Text), title);
        float titleWidth = ImGui.CalcTextSize(title).X;
        ImGui.PopFont();
        if (isCurrent)
            drawList.AddText(new Vector2(x + titleWidth + 10, y), ImGui.GetColorU32(EditorTheme.AccentBright), sources ? $"Menhir {version} · running" : "Running");
        uint dim = ImGui.GetColorU32(EditorTheme.TextDim);
        drawList.PushClipRect(new Vector2(x, min.Y), new Vector2(min.X + width - 150, min.Y + rowHeight), true);
        float line = ImGui.GetTextLineHeight() + 3;
        drawList.AddText(new Vector2(x, y + line), dim, folder);
        string compilerText = compiler != null ? $"C compiler: {compiler}" : "C compiler: found on the PATH";
        drawList.AddText(new Vector2(x, y + line * 2), dim, compilerText);
        drawList.PopClipRect();

        float buttonsY = min.Y + (rowHeight - 6 - ImGui.GetFrameHeight()) / 2;
        float more = min.X + width - 42;
        if (install != null && !isCurrent)
        {
            ImGui.SetCursorScreenPos(new Vector2(more - ButtonWidth("Launch") - 6, buttonsY));
            if (ImGui.Button("Launch", new Vector2(ButtonWidth("Launch"), 0)))
                Launch(install);
        }
        ImGui.SetCursorScreenPos(new Vector2(more, buttonsY));
        if (ImGui.Button(Icons.More, new Vector2(30, 0)))
            ImGui.OpenPopup("##installMenu");
        if (ImGui.BeginPopup("##installMenu"))
        {
            if (ImGui.MenuItem($"{Icons.FolderOpen}  Show in File Explorer"))
                ShowInExplorer(folder);
            bool located = install != null && _preferences.InstallLocations.Any(p => SamePath(p, folder));
            if (ImGui.MenuItem($"{Icons.Close}  Remove from List", null, false, located))
            {
                _preferences.InstallLocations.RemoveAll(p => SamePath(p, folder));
                _preferences.Save(EditorPaths.PreferencesFile);
                _installsDirty = true;
            }
            ImGui.EndPopup();
        }
        ImGui.SetCursorScreenPos(new Vector2(min.X, min.Y + rowHeight));
        ImGui.PopID();
    }

    private void LocateInstall(string folder)
    {
        if (InstallationFinder.Inspect(folder.Trim()) == null)
        {
            _error = $"No Menhir editor in '{folder}' (expected Editor/MenhirEditor inside it).";
            return;
        }
        _error = null;
        if (!_preferences.InstallLocations.Any(p => SamePath(p, folder)))
        {
            _preferences.InstallLocations.Add(folder.Trim());
            _preferences.Save(EditorPaths.PreferencesFile);
        }
        _installsDirty = true;
    }

    private void Launch(MenhirInstallation install)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(install.Executable) { WorkingDirectory = install.EditorFolder })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            _error = $"Could not start {install.Executable}: {e.Message}";
        }
    }

    // ---- MCP ---------------------------------------------------------------------------------

    private void DrawMcpPage()
    {
        PageTitle("MCP", "Let an AI agent (Claude Code, Cursor, ...) drive the editor.");
        ImGui.Spacing();
        if (_mcp == null)
        {
            ImGui.TextDisabled("The MCP server is not available here.");
            return;
        }

        bool running = _mcp.IsRunning;
        if (ImGui.Checkbox("MCP server enabled", ref running))
            _setMcpEnabled?.Invoke(running);
        ImGui.SameLine();
        ImGui.TextColored(_mcp.IsRunning ? EditorTheme.AccentBright : EditorTheme.TextDim,
            _mcp.IsRunning ? $"Running on {_mcp.Url}" : "Stopped: start it, then connect your agent");
        ImGui.TextDisabled("Local only (127.0.0.1) and protected by a token. Tools: create_script, read_script, compile, run_script_in_command_bar, play_mode, screenshot, build.");

        string url = _mcp.Url, token;
        try
        {
            token = _mcp.Token;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ImGui.TextColored(EditorTheme.Error, $"Cannot read the token: {e.Message}");
            return;
        }

        if (!ImGui.BeginChild("##mcpBody", Vector2.Zero))
        {
            ImGui.EndChild();
            return;
        }
        SectionTitle("Token");
        string shown = _showToken ? token : new string('•', 24);
        ImGui.TextUnformatted(shown);
        ImGui.SameLine();
        if (ImGui.SmallButton(_showToken ? "Hide" : "Show"))
            _showToken = !_showToken;
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy token"))
            ImGui.SetClipboardText(token);
        ImGui.TextDisabled($"Stored in {EditorMcpService.TokenFile}. Anyone with it can control this editor, so keep it private.");

        CopyBlock("Claude Code: run this in a terminal",
            $"claude mcp add --transport http menhir {url} --header \"Authorization: Bearer {token}\"", token);
        CopyBlock("Other clients (Cursor, VS Code, ...): add this to their MCP config",
            string.Join(Environment.NewLine,
                "{",
                "  \"mcpServers\": {",
                "    \"menhir\": {",
                "      \"type\": \"http\",",
                $"      \"url\": \"{url}\",",
                $"      \"headers\": {{ \"Authorization\": \"Bearer {token}\" }}",
                "    }",
                "  }",
                "}"), token);
        CopyBlock("Or paste this prompt to your agent and let it set things up",
            $"Connect to the Menhir Engine editor through MCP. It is a Streamable HTTP MCP server at {url} " +
            $"that needs the header \"Authorization: Bearer {token}\". Add it to your MCP configuration under the name \"menhir\" " +
            $"(for Claude Code: claude mcp add --transport http menhir {url} --header \"Authorization: Bearer {token}\"), then restart or reload " +
            "so the tools appear. Its tools are: help {topic (optional): \"all\", \"scripting\", \"input\", \"mcp\", \"components\" or \"postprocessing\"} (returns the API documentation: call it first); create_script {name, type: \"c\" or \"cpp\", content}; read_script {name, start (optional, from 1), " +
            "end (optional, a line number or \"MAX\")}; compile {}; run_script_in_command_bar {content: C statements, run at once}; " +
            "play_mode {action: \"start\" or \"stop\"}; screenshot {}; build {}. Once connected, call help to read the API documentation, then compile to check it works.", token);
        ImGui.EndChild();
    }

    /// <summary>A heading, the text in a wrapped box (the token hidden unless shown) and a Copy button for the real text.</summary>
    private void CopyBlock(string title, string text, string token)
    {
        SectionTitle(title);
        ImGui.PushID(title);
        string display = _showToken ? text : text.Replace(token, new string((char)0x2022, 12));
        float width = ImGui.GetContentRegionAvail().X - 24;
        int lines = 0;
        foreach (string line in display.Split((char)10))
            lines += Math.Max(1, (int)Math.Ceiling(ImGui.CalcTextSize(line).X / Math.Max(1, width)));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.Field);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 8));
        if (ImGui.BeginChild("##text", new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * lines + 18), ImGuiChildFlags.AlwaysUseWindowPadding))
            ImGui.TextWrapped(display);
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
        if (ImGui.Button($"{Icons.Copy}  Copy"))
            ImGui.SetClipboardText(text);
        ImGui.PopID();
    }

    // ---- New Project -------------------------------------------------------------------------

    private void DrawNewProjectPage()
    {
        if (ImGui.SmallButton("←  Projects"))
            SetPage(Page.Projects);
        ImGui.Spacing();
        PageTitle("New project", "Pick a template, a name and where to create it.");
        ImGui.Spacing();
        ImGui.Spacing();

        string name = _newName.Trim();
        string remote = _newRemote.Trim();
        string? remoteError = null;
        bool remoteValid = remote.Length == 0 || ProjectRemoteSettings.IsValidUrl(remote, out remoteError);

        float footer = ImGui.GetFrameHeight() + 6 + ImGui.GetStyle().ItemSpacing.Y * 2 + (_error != null ? ImGui.GetTextLineHeightWithSpacing() : 0);
        if (ImGui.BeginChild("##newBody", new Vector2(0, -footer)))
        {
            // Templates on the left, the settings on the right.
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.TabBar);
            bool templates = ImGui.BeginChild("##templates", new Vector2(300, 0), ImGuiChildFlags.AlwaysUseWindowPadding);
            ImGui.PopStyleColor();
            if (templates)
                DrawTemplateList();
            ImGui.EndChild();

            ImGui.SameLine();
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(18, 4));
            bool settings = ImGui.BeginChild("##newSettings", Vector2.Zero, ImGuiChildFlags.AlwaysUseWindowPadding);
            ImGui.PopStyleVar();
            if (settings)
            {
                SectionTitle("Settings");
                if (BeginForm("##newForm"))
                {
                    FormRow("Project name");
                    ImGui.SetNextItemWidth(-float.Epsilon);
                    ImGui.InputText("##name", ref _newName, 128);

                    FormRow("Location");
                    PathField("##dir", ref _newDirectory, "Folder to create the project in", p => _newDirectory = p, null, false);
                    ImGui.TextDisabled(name.Length > 0 ? $"Creates {Path.Combine(_newDirectory.Trim(), name)}" : "Enter a name.");

                    FormRow("Remote");
                    ImGui.SetNextItemWidth(-float.Epsilon);
                    ImGui.InputTextWithHint("##remote", "http://   (optional)", ref _newRemote, 512);
                    if (remoteError != null)
                        ImGui.TextColored(EditorTheme.Error, remoteError);
                    else
                        ImGui.TextDisabled("Optional. Lets collaborators with your token work on the project with you.");
                    EndForm();
                }
                if (remote.Length > 0)
                    DrawRemoteOptions();
            }
            ImGui.EndChild();
        }
        ImGui.EndChild();

        ErrorLine();
        float cancel = ButtonWidth("Cancel"), create = ButtonWidth("Create project");
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - cancel - create - ImGui.GetStyle().ItemSpacing.X);
        if (ImGui.Button("Cancel", new Vector2(cancel, ImGui.GetFrameHeight() + 6)))
            SetPage(Page.Projects);
        ImGui.SameLine();
        bool canCreate = name.Length > 0 && _newDirectory.Trim().Length > 0 && remoteValid;
        ImGui.BeginDisabled(!canCreate);
        bool pressed = EditorTheme.PrimaryButton("Create project", new Vector2(create, ImGui.GetFrameHeight() + 6));
        ImGui.EndDisabled();
        if (pressed && canCreate)
            Create(name, remote);
    }

    private void DrawTemplateList()
    {
        ImGui.PushFont(EditorFonts.Bold);
        ImGui.TextUnformatted("Templates");
        ImGui.PopFont();
        ImGui.Spacing();
        IReadOnlyList<ProjectTemplate> templates = ProjectTemplates.All;
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        for (int i = 0; i < templates.Count; i++)
        {
            ImGui.PushID(i);
            Vector2 min = ImGui.GetCursorScreenPos();
            float width = ImGui.GetContentRegionAvail().X;
            if (ImGui.Selectable("##template", i == _templateIndex, ImGuiSelectableFlags.None, new Vector2(0, 64)))
                _templateIndex = i;
            Tile(drawList, new Vector2(min.X + 8, min.Y + 10), 42, Initial(templates[i].DisplayName), TileColor(templates[i].DisplayName));
            drawList.PushClipRect(min, min + new Vector2(width, 64), true);
            ImGui.PushFont(EditorFonts.Bold);
            drawList.AddText(new Vector2(min.X + 60, min.Y + 10), ImGui.GetColorU32(EditorTheme.Text), templates[i].DisplayName);
            ImGui.PopFont();
            drawList.AddText(new Vector2(min.X + 60, min.Y + 12 + ImGui.GetTextLineHeight()), ImGui.GetColorU32(EditorTheme.TextDim), "3D · all platforms");
            drawList.PopClipRect();
            ImGui.PopID();
        }
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
        ImGui.TextWrapped(templates[_templateIndex].Description);
        ImGui.PopStyleColor();
    }

    private void DrawRemoteOptions()
    {
        SectionTitle("Remote");

        ImGui.TextUnformatted("If you quit while others are working:");
        ImGui.Indent();
        Choice(ref _ownerLeavePolicy, OwnerLeavePolicy.TerminateWithoutSaving,
            "Terminate their sessions (without saving)", "Not recommended", EditorTheme.Warning, null);
        Choice(ref _ownerLeavePolicy, OwnerLeavePolicy.TerminateAndSave,
            "Terminate their sessions and save their work", null, default,
            "The remote keeps their work in a GitHub repository, with a private key.");
        Choice(ref _ownerLeavePolicy, OwnerLeavePolicy.HandOverToCollaborator,
            "Let them continue", "Not recommended", EditorTheme.Warning,
            "One of the collaborators becomes the second admin. When you reconnect while they are connected, you get their version.");
        ImGui.Unindent();

        ImGui.Spacing();
        ImGui.TextUnformatted("Files sent to collaborators:");
        ImGui.Indent();
        Choice(ref _assetDelivery, AssetDelivery.StreamedChunks,
            "Streamed chunks only", "Not recommended: security level 1", EditorTheme.Warning,
            "Collaborators never get whole files; chunks are streamed as needed.");
        Choice(ref _assetDelivery, AssetDelivery.EncryptedCopy,
            "Encrypted copy with a secret key", null, default,
            "Collaborators get a copy of the game they can decrypt. Files uploaded later need a newer key.");
        ImGui.Unindent();

        ImGui.Spacing();
        ImGui.TextColored(EditorTheme.AccentBright, $"{Icons.Info}  Remote collaboration is not implemented yet: " +
                                                     "these options are saved with the project for when it is.");
    }

    /// <summary>A radio button with an optional colored tag after it and a dimmed explanation below.</summary>
    private static void Choice<T>(ref T current, T value, string label, string? tag, Vector4 tagColor, string? description)
        where T : struct, Enum
    {
        if (ImGui.RadioButton($"{label}##{value}", current.Equals(value)))
            current = value;
        if (tag != null)
        {
            ImGui.SameLine();
            ImGui.TextColored(tagColor, $"({tag})");
        }
        if (description != null)
        {
            ImGui.Indent(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
            ImGui.TextWrapped(description);
            ImGui.PopStyleColor();
            ImGui.Unindent(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X);
        }
    }

    private void Create(string name, string remote)
    {
        try
        {
            ProjectRemoteSettings? remoteSettings = remote.Length == 0 ? null : new ProjectRemoteSettings
            {
                Url = remote,
                OnOwnerLeave = _ownerLeavePolicy,
                AssetDelivery = _assetDelivery,
            };
            Project project = Project.Create(_newDirectory.Trim(), name, ProjectTemplates.All[_templateIndex], remoteSettings);
            Log.Info($"Created project {project.RootPath}");
            _error = null;
            _closeModalRequested = true;
            _newName = "My Project";
            _newRemote = "";
            _openProject(project);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _error = e.Message;
        }
    }

    // ---- Form helpers ------------------------------------------------------------------------

    private static bool BeginForm(string id)
    {
        if (!ImGui.BeginTable(id, 2))
            return false;
        ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed, LabelWidth);
        ImGui.TableSetupColumn("Field", ImGuiTableColumnFlags.WidthStretch);
        return true;
    }

    private static void EndForm() => ImGui.EndTable();

    private static void FormRow(string label)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label.ToUpperInvariant());
        ImGui.TableSetColumnIndex(1);
    }

    /// <summary>
    /// A path field with a Browse button (the picked folder goes to <paramref name="onBrowsed"/>), and an action button when <paramref name="action"/> is set.
    /// Returns true when the action button is clicked (or Enter is pressed in the field) while <paramref name="actionEnabled"/>.
    /// </summary>
    private bool PathField(string id, ref string path, string hint, Action<string> onBrowsed, string? action, bool actionEnabled)
    {
        ImGuiStylePtr style = ImGui.GetStyle();
        float buttons = ButtonWidth("Browse...") + (action != null ? ButtonWidth(action) + style.ItemSpacing.X : 0);
        ImGui.SetNextItemWidth(-buttons - style.ItemSpacing.X);
        bool submitted = ImGui.InputTextWithHint(id, hint, ref path, 1024, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if (ImGui.Button($"Browse...{id}", new Vector2(ButtonWidth("Browse..."), 0)))
        {
            string start = Directory.Exists(path.Trim()) ? path.Trim() : DefaultProjectsDirectory();
            _folderPicker.Open(start, onBrowsed);
        }
        if (action == null)
            return false;

        ImGui.SameLine();
        ImGui.BeginDisabled(!actionEnabled);
        bool clicked = EditorTheme.PrimaryButton($"{action}{id}", new Vector2(ButtonWidth(action), 0));
        ImGui.EndDisabled();
        return actionEnabled && (clicked || submitted);
    }

    private static float ButtonWidth(string label) =>
        MathF.Max(ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2, ImGui.GetFontSize() * 5.5f);

    private void ErrorLine()
    {
        if (_error != null)
            ImGui.TextColored(EditorTheme.Error, $"{Icons.Error}  {_error}");
    }

    /// <summary>The folder of the most recent project, or the user's home folder.</summary>
    private string DefaultProjectsDirectory()
    {
        string? recent = _preferences.RecentProjects.FirstOrDefault(Directory.Exists);
        if (recent != null && Directory.GetParent(recent) is { } parent)
            return parent.FullName;
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
