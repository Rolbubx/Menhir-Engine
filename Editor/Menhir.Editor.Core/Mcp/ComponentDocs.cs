using System.Reflection;
using System.Text;
using System.Text.Json;
using Menhir.Editor.Inspection;
using Menhir.Editor.Scenes;

namespace Menhir.Editor.Mcp;

/// <summary>
/// A reference of the components scenes can contain (Camera, Light, the post-processing effects...), written from the
/// component classes themselves, so it always matches the editor: each property's saved name, type, default and limits.
/// </summary>
public static class ComponentDocs
{
    public const string PostProcessingCategory = "Post-processing";

    /// <summary>Every registered component, by category. <paramref name="category"/> keeps only that category.</summary>
    public static string Generate(string? category = null)
    {
        var text = new StringBuilder();
        IEnumerable<IGrouping<string, Type>> groups = ComponentTypes.All
            .GroupBy(CategoryOf)
            .Where(g => category == null || g.Key == category)
            .OrderBy(g => g.Key == "Other" ? 1 : 0).ThenBy(g => g.Key, StringComparer.Ordinal);
        foreach (IGrouping<string, Type> group in groups)
        {
            text.AppendLine($"## {group.Key}\n");
            foreach (Type type in group.OrderBy(t => t.Name, StringComparer.Ordinal))
                Describe(text, type);
        }
        return text.ToString().TrimEnd();
    }

    private static string CategoryOf(Type type) => type.GetCustomAttribute<ComponentCategoryAttribute>(inherit: true)?.Name ?? "Other";

    private static void Describe(StringBuilder text, Type type)
    {
        text.AppendLine($"### {type.Name}");
        var instance = (Component)Activator.CreateInstance(type)!;
        foreach (PropertyInfo property in InspectableProperties.Get(type))
        {
            string key = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            var notes = new List<string> { TypeName(property) };
            object? value = property.GetValue(instance);
            notes.Add($"default {Format(value)}");
            if (property.GetCustomAttribute<RangeAttribute>() is { } range)
                notes.Add($"{Format(range.Min)} to {Format(range.Max)}");
            else if (property.GetCustomAttribute<MinAttribute>() is { } min)
                notes.Add($"at least {Format(min.Value)}");
            if (property.PropertyType.IsEnum)
                notes.Add("one of " + string.Join(", ", Enum.GetNames(property.PropertyType)));
            if (property.GetCustomAttribute<ColorAttribute>() != null)
                notes.Add("linear color [r, g, b, a]");
            string tooltip = property.GetCustomAttribute<TooltipAttribute>() is { } tip ? " - " + tip.Text : "";
            text.AppendLine($"- `{key}` ({string.Join("; ", notes)}){tooltip}");
        }
        text.AppendLine();
    }

    private static string TypeName(PropertyInfo property)
    {
        Type type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        if (property.GetCustomAttribute<TextureAssetAttribute>() != null)
            return "texture asset GUID or null";
        if (property.GetCustomAttribute<ModelAssetAttribute>() != null)
            return "model asset GUID or null";
        if (property.GetCustomAttribute<ShaderAssetAttribute>() != null)
            return "shader (.mshader) asset GUID or null";
        return type.IsEnum ? "enum" : type.Name switch
        {
            "Single" => "float",
            "Int32" => "int",
            "Boolean" => "bool",
            "String" => "string",
            "Vector2" => "[x, y]",
            "Vector3" => "[x, y, z]",
            "Vector4" => "[x, y, z, w]",
            _ => type.Name,
        };
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        float f => f.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        string s => $"\"{s}\"",
        System.Numerics.Vector2 v => $"[{Format(v.X)}, {Format(v.Y)}]",
        System.Numerics.Vector3 v => $"[{Format(v.X)}, {Format(v.Y)}, {Format(v.Z)}]",
        System.Numerics.Vector4 v => $"[{Format(v.X)}, {Format(v.Y)}, {Format(v.Z)}, {Format(v.W)}]",
        Enum e => e.ToString(),
        System.Collections.IDictionary => "{}",
        IFormattable fmt => fmt.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };
}
