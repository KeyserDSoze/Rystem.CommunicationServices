using System.Text.Json;
using Rystem.CommunicationServices.Domains.Templates;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Turns caller JSON into the engine's own value tree; nothing else of it reaches a template.</summary>
internal static class TemplateVariablesJson
{
    /// <summary>Null unless the element is an object within every bound.</summary>
    public static TemplateVariables? Read(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        try
        {
            return Value(element, 1) is { } root ? TemplateVariables.TryCreate(root) : null;
        }
        catch (InvalidOperationException) { return null; } // unpaired surrogate escape
    }

    private static TemplateValue? Value(JsonElement element, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null: return TemplateValue.Null;
            case JsonValueKind.True: return TemplateValue.Boolean(true);
            case JsonValueKind.False: return TemplateValue.Boolean(false);
            case JsonValueKind.String: return TemplateValue.String(element.GetString()!);
            case JsonValueKind.Number:
                return element.TryGetInt64(out var number) ? TemplateValue.Integer(number) : null;
            case JsonValueKind.Array:
                if (depth > TemplateLimits.MaximumVariableDepth ||
                    element.GetArrayLength() > TemplateLimits.MaximumContainerSize) return null;
                var items = new List<TemplateValue>();
                foreach (var item in element.EnumerateArray())
                {
                    if (Value(item, depth + 1) is not { } value) return null;
                    items.Add(value);
                }
                return TemplateValue.List(items);
            case JsonValueKind.Object:
                if (depth > TemplateLimits.MaximumVariableDepth) return null;
                var members = new List<KeyValuePair<string, TemplateValue>>();
                foreach (var property in element.EnumerateObject())
                {
                    if (members.Count == TemplateLimits.MaximumContainerSize ||
                        Value(property.Value, depth + 1) is not { } value) return null;
                    members.Add(new(property.Name, value));
                }
                return TemplateValue.Object(members);
            default: return null;
        }
    }
}
