using System.Text;

namespace Rystem.CommunicationServices.Domains.Templates;

public enum TemplateValueKind { Null, Boolean, Integer, String, List, Object }

/// <summary>One immutable caller value. The application converts JSON to this tree; no object is ever reflected.</summary>
public sealed class TemplateValue
{
    private readonly object? data;
    private readonly Dictionary<string, TemplateValue>? index;

    private TemplateValue(TemplateValueKind kind, object? data, Dictionary<string, TemplateValue>? index = null)
    {
        Kind = kind;
        this.data = data;
        this.index = index;
    }

    public TemplateValueKind Kind { get; }
    public static TemplateValue Null { get; } = new(TemplateValueKind.Null, null);
    public static TemplateValue Boolean(bool value) => new(TemplateValueKind.Boolean, value);
    public static TemplateValue Integer(long value) => new(TemplateValueKind.Integer, value);
    public static TemplateValue String(string value) =>
        new(TemplateValueKind.String, value ?? throw new ArgumentNullException(nameof(value)));
    public static TemplateValue List(IReadOnlyList<TemplateValue> items) => new(TemplateValueKind.List, items.ToArray());

    public static TemplateValue Object(IReadOnlyList<KeyValuePair<string, TemplateValue>> members)
    {
        var copy = members.ToArray();
        var index = new Dictionary<string, TemplateValue>(StringComparer.Ordinal);
        foreach (var (name, value) in copy) index.TryAdd(name, value);
        return new(TemplateValueKind.Object, copy, index);
    }

    public bool AsBoolean => (bool)data!;
    public long AsInteger => (long)data!;
    public string AsString => (string)data!;
    public IReadOnlyList<TemplateValue> Items => (TemplateValue[])data!;
    public IReadOnlyList<KeyValuePair<string, TemplateValue>> Members => (KeyValuePair<string, TemplateValue>[])data!;
    public TemplateValue? Member(string name) => index!.GetValueOrDefault(name);
    public override string ToString() => "TemplateValue [redacted]";
}

/// <summary>The variables of one request: an object within every bound.</summary>
public sealed class TemplateVariables
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private TemplateVariables(TemplateValue root) => Root = root;

    public TemplateValue Root { get; }
    public static TemplateVariables Empty { get; } = new(TemplateValue.Object([]));
    public override string ToString() => "TemplateVariables [redacted]";

    /// <summary>Null when the tree breaks a shape or size bound.</summary>
    public static TemplateVariables? TryCreate(TemplateValue root)
    {
        if (root is not { Kind: TemplateValueKind.Object }) return null;
        var values = 0;
        var bytes = 0;
        return Admit(root, 1, ref values, ref bytes) ? new(root) : null;
    }

    private static bool Admit(TemplateValue value, int depth, ref int values, ref int bytes)
    {
        switch (value.Kind)
        {
            case TemplateValueKind.Integer:
                return value.AsInteger is >= -TemplateLimits.MaximumInteger and <= TemplateLimits.MaximumInteger;
            case TemplateValueKind.String:
                return Count(value.AsString, TemplateLimits.MaximumStringBytes, ref bytes);
            case TemplateValueKind.List:
                if (depth > TemplateLimits.MaximumVariableDepth || value.Items.Count > TemplateLimits.MaximumContainerSize)
                    return false;
                foreach (var item in value.Items)
                    if (++values > TemplateLimits.MaximumValues || !Admit(item, depth + 1, ref values, ref bytes)) return false;
                return true;
            case TemplateValueKind.Object:
                if (depth > TemplateLimits.MaximumVariableDepth || value.Members.Count > TemplateLimits.MaximumContainerSize)
                    return false;
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (name, member) in value.Members)
                {
                    // Names starting with @ are system values, which a caller can never supply.
                    if (name is null || name.StartsWith('@') || !names.Add(name) ||
                        !Count(name, TemplateLimits.MaximumVariableBytes, ref bytes) ||
                        ++values > TemplateLimits.MaximumValues || !Admit(member, depth + 1, ref values, ref bytes))
                        return false;
                }
                return true;
            default:
                return true;
        }
    }

    private static bool Count(string value, int maximum, ref int total)
    {
        if (value.Length > maximum) return false;
        try
        {
            var size = StrictUtf8.GetByteCount(value);
            total += size;
            return size <= maximum && total <= TemplateLimits.MaximumVariableBytes;
        }
        catch (EncoderFallbackException) { return false; }
    }
}
