using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cozmo.Bridge;

internal sealed record Argument(string Name, string Type, string Description, double? Minimum = null,
    double? Maximum = null, JsonElement? Default = null, string[]? Choices = null, int? MaxUtf8Bytes = null, bool AllowEmpty = false, bool Optional = false)
{
    internal static Argument Number(string name, string description, float? defaultValue = null) =>
        new(name, "number", description, -float.MaxValue, float.MaxValue, DefaultOf(defaultValue));

    internal static Argument Integer(string name, string description, long min, long max, long? defaultValue = null) =>
        new(name, "integer", description, min, max, DefaultOf(defaultValue));

    internal static Argument Boolean(string name, string description, bool? defaultValue = null) =>
        new(name, "boolean", description, Default: DefaultOf(defaultValue));

    internal static Argument Text(string name, string description, int? maxUtf8Bytes = null, string[]? choices = null,
        bool allowEmpty = false) =>
        new(name, "string", description, Choices: choices, MaxUtf8Bytes: maxUtf8Bytes, AllowEmpty: allowEmpty);

    internal static Argument Rgb(string name, string description, bool optional = false) =>
        new(name, "rgb", description, Default: optional ? JsonSerializer.SerializeToElement("") : null, AllowEmpty: optional);

    private static JsonElement? DefaultOf<T>(T? value) where T : struct =>
        value.HasValue ? JsonSerializer.SerializeToElement(value.Value) : null;

    internal JsonObject Describe()
    {
        if (Type == "reaction-selection")
            return new JsonObject
            {
                ["description"] = Description,
                ["oneOf"] = new JsonArray(
                    new JsonObject { ["type"] = "string", ["const"] = "all" },
                    new JsonObject
                    {
                        ["type"] = "array", ["minItems"] = 1, ["uniqueItems"] = true,
                        ["items"] = new JsonObject { ["type"] = "string", ["enum"] = JsonSerializer.SerializeToNode(Choices) },
                    }),
            };
        if(Type=="marker-array")return new JsonObject
        {
            ["type"]="array",["description"]=Description,["minItems"]=1,["maxItems"]=6,["uniqueItems"]=true,
            ["items"]=new JsonObject{["type"]="string",["enum"]=JsonSerializer.SerializeToNode(Choices)}
        };
        if(Type=="surface-points")return new JsonObject
        {
            ["type"]="array",["description"]=Description,["minItems"]=3,["maxItems"]=32,
            ["items"]=new JsonObject{["type"]="object",["required"]=new JsonArray("xMm","yMm"),["additionalProperties"]=false,
                ["properties"]=new JsonObject{["xMm"]=new JsonObject{["type"]="number",["minimum"]=-10000,["maximum"]=10000},
                    ["yMm"]=new JsonObject{["type"]="number",["minimum"]=-10000,["maximum"]=10000}}}
        };
        if(Type=="custom-sizes")
        {
            var fields=new JsonObject();
            foreach(string field in new[]{"sizeMm","depthMm","widthMm","heightMm","markerWidthMm","markerHeightMm"})
                fields[field]=new JsonObject{["type"]="number",["exclusiveMinimum"]=0,["maximum"]=1000};
            return new JsonObject{["type"]="object",["description"]=Description,["properties"]=fields,
                ["required"]=new JsonArray("markerWidthMm","markerHeightMm"),["additionalProperties"]=false};
        }
        var schema = new JsonObject { ["type"] = Type == "rgb" ? "string" : Type, ["description"] = Description };
        if (Type == "rgb") schema["pattern"] = AllowEmpty ? "^(#?[0-9a-fA-F]{6})?$" : "^#?[0-9a-fA-F]{6}$";
        if (Minimum is { } min) schema["minimum"] = min;
        if (Maximum is { } max) schema["maximum"] = max;
        if (Default is { } fallback) schema["default"] = JsonNode.Parse(fallback.GetRawText());
        if (Choices is not null) schema["enum"] = JsonSerializer.SerializeToNode(Choices);
        if (Type == "string" && !AllowEmpty) schema["minLength"] = 1;
        if (MaxUtf8Bytes is { } length) schema["maxLength"] = length;
        return schema;
    }

    internal static Argument ReactionSelection(string[] choices) => new("triggers", "reaction-selection",
        "Use 'all' or an array of engine reaction trigger names.", Choices: choices);

    internal bool Accepts(JsonElement value) => Type switch
    {
        "number" => value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out float number) && float.IsFinite(number)
            && value.TryGetDouble(out double precise) && precise >= Minimum && precise <= Maximum,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal integer)
            && integer == decimal.Truncate(integer) && integer >= (decimal)Minimum!.Value && integer <= (decimal)Maximum!.Value,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "reaction-selection" => value.ValueKind == JsonValueKind.String && value.GetString() == "all" ||
            value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 &&
            value.GetArrayLength() <= Choices!.Length && value.EnumerateArray().All(item =>
                item.ValueKind == JsonValueKind.String && Choices.Contains(item.GetString(), StringComparer.Ordinal)) &&
            value.EnumerateArray().Select(item => item.GetString()).Distinct(StringComparer.Ordinal).Count() == value.GetArrayLength(),
        "marker-array" => value.ValueKind==JsonValueKind.Array&&value.GetArrayLength() is >=1 and <=6&&
            value.EnumerateArray().All(e=>e.ValueKind==JsonValueKind.String&&Choices!.Contains(e.GetString()))&&
            value.EnumerateArray().Select(e=>e.GetString()).Distinct().Count()==value.GetArrayLength(),
        "surface-points" => value.ValueKind==JsonValueKind.Array&&value.GetArrayLength() is >=3 and <=32&&
            value.EnumerateArray().All(p=>p.ValueKind==JsonValueKind.Object&&p.EnumerateObject().Count()==2&&
                p.TryGetProperty("xMm",out var x)&&p.TryGetProperty("yMm",out var y)&&
                x.ValueKind==JsonValueKind.Number&&y.ValueKind==JsonValueKind.Number&&
                x.TryGetDouble(out double xx)&&y.TryGetDouble(out double yy)&&Math.Abs(xx)<=10000&&Math.Abs(yy)<=10000),
        "custom-sizes" => value.ValueKind==JsonValueKind.Object&&
            value.EnumerateObject().All(e=>new[]{"sizeMm","depthMm","widthMm","heightMm","markerWidthMm","markerHeightMm"}.Contains(e.Name)&&
                e.Value.ValueKind==JsonValueKind.Number&&e.Value.TryGetSingle(out float f)&&float.IsFinite(f)&&f>0&&f<=1000),
        "rgb" => value.ValueKind == JsonValueKind.String && value.GetString() is { } rgb &&
            (AllowEmpty && rgb.Length == 0 ||
             rgb.Length == 6 && rgb.All(char.IsAsciiHexDigit) ||
             rgb.Length == 7 && rgb[0] == '#' && rgb.Skip(1).All(char.IsAsciiHexDigit)),
        "string" => value.ValueKind == JsonValueKind.String && value.GetString() is { } text
            && (AllowEmpty || text.Length > 0)
            && (Choices is null || Array.IndexOf(Choices, text) >= 0)
            && (MaxUtf8Bytes is null || Encoding.UTF8.GetByteCount(text) <= MaxUtf8Bytes),
        _ => false,
    };
}

internal sealed record BridgeCommand(string Name, string Description, Argument[] Parameters,
    Func<CozmoBridge, BridgeArguments, CancellationToken, Task<CommandResult>> Execute, bool PlainSchema = false)
{
    internal object Describe()
    {
        var properties = new JsonObject();
        foreach (var parameter in Parameters)
        {
            var property=parameter.Describe();
            // The session 10 client did not expose optional say-text fields
            // despite receiving them from the configured server. Use only
            // primitive type + description for this command's advertised
            // schema. Parsing, defaults, range and choice checks stay here.
            if(PlainSchema)
            {
                property=new JsonObject { ["type"]=parameter.Type,["description"]=parameter.Description };
            }
            properties.Add(parameter.Name,property);
        }
        var schema=new JsonObject();
        if(!PlainSchema)schema["$schema"]="https://json-schema.org/draft/2020-12/schema";
        schema["type"]="object";
        schema["properties"]=properties;
        schema["required"]=JsonSerializer.SerializeToNode(Parameters.Where(p => p.Default is null && !p.Optional).Select(p => p.Name));
        schema["additionalProperties"]=false;
        return new { Name, Description, ArgumentsSchema=schema };
    }

    internal BridgeArguments Parse(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("Arguments must be a JSON object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
        {
            var parameter = Array.Find(Parameters, p => p.Name == property.Name);
            if (parameter is null) throw new ArgumentException($"Unknown argument '{property.Name}'.");
            if (!values.TryAdd(property.Name, property.Value.Clone())) throw new ArgumentException($"Duplicate argument '{property.Name}'.");
            if (!parameter.Accepts(property.Value))
                throw new ArgumentException($"Invalid argument '{property.Name}'. {parameter.Description}");
        }
        if(Name=="approach-image-point")
        {
            if(!values.ContainsKey("distanceMm")&&!values.ContainsKey("stopShortMm"))
                throw new ArgumentException("Specify distanceMm or stopShortMm.");
            if(values.ContainsKey("stopShortMm")&&!values.ContainsKey("y"))
                throw new ArgumentException("stopShortMm requires the vertical floor pixel y.");
        }
        foreach (var parameter in Parameters)
        {
            if (values.ContainsKey(parameter.Name)) continue;
            if (parameter.Optional) continue;
            if (parameter.Default is not { } fallback) throw new ArgumentException($"Missing argument '{parameter.Name}'.");
            values.Add(parameter.Name, fallback);
        }
        return new(values);
    }
}

internal sealed class BridgeArguments(Dictionary<string, JsonElement> values)
{
    internal JsonElement Value(string name) => values[name];
    internal float Number(string name) => values[name].GetSingle();
    internal float? OptionalNumber(string name) => values.ContainsKey(name) ? Number(name) : null;
    internal int Int(string name) => (int)values[name].GetDecimal();
    internal int? OptionalInt(string name) => values.ContainsKey(name) ? Int(name) : null;
    internal uint UInt(string name) => (uint)values[name].GetDecimal();
    internal uint? OptionalUInt(string name) => values.ContainsKey(name) ? UInt(name) : null;
    internal string Text(string name) => values[name].GetString()!;
    internal string? OptionalText(string name) => values.TryGetValue(name, out var value) ? value.GetString() : null;
    internal bool Flag(string name) => values[name].GetBoolean();
    internal bool? OptionalFlag(string name) => values.ContainsKey(name) ? Flag(name) : null;
}
