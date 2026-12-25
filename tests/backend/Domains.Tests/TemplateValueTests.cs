using Rystem.CommunicationServices.Domains.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Domains.Tests;

public sealed class TemplateValueTests
{
    private static KeyValuePair<string, TemplateValue> Member(string name, TemplateValue value) => new(name, value);
    private static TemplateValue Object(params KeyValuePair<string, TemplateValue>[] members) => TemplateValue.Object(members);
    private static TemplateValue One(TemplateValue value) => Object(Member("a", value));
    private static TemplateValue Text(int bytes) => TemplateValue.String(new string('x', bytes));
    private static bool Accepted(TemplateValue root) => TemplateVariables.TryCreate(root) is not null;

    [Fact]
    public void Every_allowed_type_is_kept()
    {
        var variables = TemplateVariables.TryCreate(Object(
            Member("n", TemplateValue.Null), Member("b", TemplateValue.Boolean(true)),
            Member("i", TemplateValue.Integer(-TemplateLimits.MaximumInteger)), Member("s", TemplateValue.String("è 😀")),
            Member("l", TemplateValue.List([TemplateValue.Integer(TemplateLimits.MaximumInteger)])),
            Member("o", Object())));
        Assert.NotNull(variables);
        Assert.True(Accepted(Object()));
        Assert.Equal(TemplateValueKind.Object, TemplateVariables.Empty.Root.Kind);
    }

    [Fact]
    public void The_variables_are_an_object()
    {
        foreach (var root in new[] { TemplateValue.Null, TemplateValue.List([]), TemplateValue.String("a") })
            Assert.False(Accepted(root));
        Assert.True(Accepted(Object()));
    }

    [Fact]
    public void Integers_stay_within_the_exactly_representable_range()
    {
        Assert.True(Accepted(One(TemplateValue.Integer(TemplateLimits.MaximumInteger))));
        Assert.False(Accepted(One(TemplateValue.Integer(TemplateLimits.MaximumInteger + 1))));
        Assert.False(Accepted(One(TemplateValue.Integer(-TemplateLimits.MaximumInteger - 1))));
    }

    [Fact]
    public void Containers_nest_at_most_four_deep_counting_the_root()
    {
        var third = TemplateValue.List([TemplateValue.List([TemplateValue.List([])])]);
        Assert.True(Accepted(One(third)));
        Assert.False(Accepted(One(TemplateValue.List([third]))));
    }

    [Fact]
    public void Lists_objects_and_the_total_number_of_values_are_bounded()
    {
        static TemplateValue List(int count) =>
            TemplateValue.List(Enumerable.Range(0, count).Select(_ => TemplateValue.Integer(1)).ToArray());
        Assert.True(Accepted(One(List(100))));
        Assert.False(Accepted(One(List(101))));
        Assert.False(Accepted(Object(Enumerable.Range(0, 101).Select(i => Member("k" + i, TemplateValue.Null)).ToArray())));
        // 5 lists and 495 items are 500 values.
        var members = Enumerable.Range(0, 5).Select(i => Member("k" + i, List(99))).ToArray();
        Assert.True(Accepted(Object(members)));
        Assert.False(Accepted(Object([.. members, Member("one", TemplateValue.Null)])));
    }

    [Fact]
    public void One_string_and_all_keys_and_strings_are_bounded_in_bytes()
    {
        Assert.True(Accepted(One(Text(TemplateLimits.MaximumStringBytes))));
        Assert.False(Accepted(One(Text(TemplateLimits.MaximumStringBytes + 1))));
        Assert.False(Accepted(One(TemplateValue.String(new string('è', TemplateLimits.MaximumStringBytes / 2 + 1)))));
        // Four keys of one byte and four strings: 32768 bytes in all.
        static TemplateValue Total(int last) => Object(Member("a", Text(8192)), Member("b", Text(8192)),
            Member("c", Text(8192)), Member("d", Text(last)));
        Assert.True(Accepted(Total(8192 - 4)));
        Assert.False(Accepted(Total(8192 - 3)));
    }

    [Fact]
    public void Duplicate_and_reserved_keys_and_invalid_unicode_are_refused()
    {
        Assert.False(Accepted(Object(Member("a", TemplateValue.Null), Member("a", TemplateValue.Null))));
        Assert.False(Accepted(Object(Member("@unsubscribeUrl", TemplateValue.String("https://example.org")))));
        Assert.False(Accepted(One(Object(Member("@root", TemplateValue.Null)))));
        Assert.False(Accepted(One(TemplateValue.String("a\ud800"))));
        Assert.False(Accepted(Object(Member("\udc00", TemplateValue.Null))));
        // Names that no template can use are only ignored.
        Assert.True(Accepted(Object(Member("Order id", TemplateValue.Null), Member("A", TemplateValue.Null),
            Member("a", TemplateValue.Null))));
    }

    [Fact]
    public void No_value_is_printed()
    {
        var variables = TemplateVariables.TryCreate(One(TemplateValue.String("secret")));
        Assert.DoesNotContain("secret", variables!.ToString() + variables.Root);
    }
}
