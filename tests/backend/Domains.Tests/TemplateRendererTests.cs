using Rystem.CommunicationServices.Domains.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Domains.Tests;

public sealed class TemplateRendererTests
{
    private static TemplateValue S(string value) => TemplateValue.String(value);
    private static TemplateValue I(long value) => TemplateValue.Integer(value);
    private static TemplateValue B(bool value) => TemplateValue.Boolean(value);
    private static TemplateValue L(params TemplateValue[] items) => TemplateValue.List(items);
    private static TemplateValue O(params (string Key, TemplateValue Value)[] members) =>
        TemplateValue.Object(members.Select(x => new KeyValuePair<string, TemplateValue>(x.Key, x.Value)).ToArray());

    private static TemplateRenderResult Render(string source, TemplateValue variables,
        TemplateEscape escape = TemplateEscape.Text, int maximum = 32768)
    {
        var parsed = TemplateParser.Parse(source, TemplateLimits.MaximumHtmlSourceBytes);
        Assert.NotNull(parsed.Document);
        var admitted = TemplateVariables.TryCreate(variables);
        Assert.NotNull(admitted);
        return TemplateRenderer.Render(parsed.Document!, Enumerable.Repeat(escape, parsed.Document!.Outputs).ToArray(),
            admitted!, maximum);
    }

    private static string Text(string source, TemplateValue variables, TemplateEscape escape = TemplateEscape.Text)
    {
        var result = Render(source, variables, escape);
        Assert.Equal(TemplateRenderStatus.Rendered, result.Status);
        return result.Output!;
    }

    private static void Refused(string source, TemplateValue variables, TemplateRenderStatus status, string? variable,
        TemplateEscape escape = TemplateEscape.Text)
    {
        var result = Render(source, variables, escape);
        Assert.Equal((status, variable), (result.Status, result.Variable));
        Assert.Null(result.Output);
    }

    [Fact]
    public void Values_are_written_with_invariant_digits()
    {
        var culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("Ada -1234567 ", Text("{{a.name}} {{n}} {{empty}}",
                O(("a", O(("name", S("Ada")))), ("n", I(-1234567)), ("empty", S("")))));
        }
        finally { Thread.CurrentThread.CurrentCulture = culture; }
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("null", false)]
    [InlineData("missing", false)]
    [InlineData("emptyString", false)]
    [InlineData("emptyList", false)]
    [InlineData("zero", true)]
    [InlineData("text", true)]
    [InlineData("list", true)]
    [InlineData("object", true)]
    [InlineData("true", true)]
    public void Truthiness(string name, bool truthy)
    {
        var variables = O(("false", B(false)), ("null", TemplateValue.Null), ("emptyString", S("")), ("emptyList", L()),
            ("zero", I(0)), ("text", S("a")), ("list", L(I(1))), ("object", O()), ("true", B(true)));
        Assert.Equal(truthy ? "yes" : "no", Text("{{#if " + name + "}}yes{{else}}no{{/if}}", variables));
    }

    [Fact]
    public void Each_repeats_over_the_item_and_reaches_the_root_only_explicitly()
    {
        var variables = O(("currency", S("EUR")), ("items", L(
            O(("name", S("a")), ("price", I(1))), O(("name", S("b")), ("price", I(2))))), ("tags", L(S("x"), S("y"))));
        Assert.Equal("a 1 EUR;b 2 EUR;", Text("{{#each items}}{{name}} {{this.price}} {{@root.currency}};{{/each}}", variables));
        Assert.Equal("xy", Text("{{#each tags}}{{this}}{{/each}}", variables));
        Assert.Equal("", Text("{{#each empty}}x{{/each}}", O(("empty", L()))));
        // The root value is not found implicitly.
        Refused("{{#each items}}{{currency}}{{/each}}", variables, TemplateRenderStatus.MissingVariable, "items.currency");
    }

    [Theory]
    [InlineData("{{name}}", TemplateRenderStatus.MissingVariable, "name")]
    [InlineData("{{nothing}}", TemplateRenderStatus.MissingVariable, "nothing")]
    [InlineData("{{o.name}}", TemplateRenderStatus.MissingVariable, "o.name")]
    [InlineData("{{@root.name}}", TemplateRenderStatus.MissingVariable, "name")]
    [InlineData("{{#each absent}}x{{/each}}", TemplateRenderStatus.MissingVariable, "absent")]
    [InlineData("{{#each nothing}}x{{/each}}", TemplateRenderStatus.MissingVariable, "nothing")]
    [InlineData("{{flag}}", TemplateRenderStatus.InvalidVariable, "flag")]
    [InlineData("{{list}}", TemplateRenderStatus.InvalidVariable, "list")]
    [InlineData("{{o}}", TemplateRenderStatus.InvalidVariable, "o")]
    [InlineData("{{flag.a}}", TemplateRenderStatus.InvalidVariable, "flag.a")]
    [InlineData("{{#each flag}}x{{/each}}", TemplateRenderStatus.InvalidVariable, "flag")]
    [InlineData("{{#each list}}{{this}}{{a}}{{/each}}", TemplateRenderStatus.InvalidVariable, "list.a")]
    public void Missing_and_wrongly_typed_values_name_the_variable_only(string source, TemplateRenderStatus status, string variable)
    {
        var variables = O(("nothing", TemplateValue.Null), ("flag", B(true)), ("list", L(S("secret"))),
            ("o", O(("other", S("secret")))));
        Refused(source, variables, status, variable);
    }

    [Fact]
    public void Optional_content_is_written_with_if() =>
        Assert.Equal("Hello.", Text("Hello{{#if name}} {{name}}{{/if}}.", O()));

    [Theory]
    [InlineData("a\r\nb")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a\tb")]
    [InlineData("a\u0000b")]
    [InlineData("a\u007fb")]
    [InlineData("a\u0085b")]
    [InlineData("a\u2028b")]
    [InlineData("a\u2029b")]
    [InlineData("a\u061cb")]
    [InlineData("a\u200eb")]
    [InlineData("a\u200fb")]
    [InlineData("a\u202ab")]
    [InlineData("a\u202eb")]
    [InlineData("a\u2066b")]
    [InlineData("a\u2069b")]
    public void A_subject_value_refuses_control_separator_and_bidirectional_characters(string value) =>
        Refused("Order {{v}}", O(("v", S(value))), TemplateRenderStatus.InvalidVariable, "v", TemplateEscape.Subject);

    [Fact]
    public void A_subject_value_is_otherwise_unchanged() =>
        Assert.Equal("Order <b> & \"è\" 😀", Text("Order {{v}}", O(("v", S("<b> & \"è\" 😀"))), TemplateEscape.Subject));

    [Fact]
    public void Text_keeps_markup_newlines_and_tabs_and_refuses_other_controls()
    {
        Assert.Equal("<b>\n\t'", Text("{{v}}", O(("v", S("<b>\r\n\t'")))));
        foreach (var value in new[] { "a\rb", "a\u0000b", "a\u001bb" })
            Refused("{{v}}", O(("v", S(value))), TemplateRenderStatus.InvalidVariable, "v");
    }

    [Fact]
    public void Html_values_are_escaped()
    {
        Assert.Equal("<p>&lt;script&gt;alert(&quot;a&quot;) &amp; &#39;b&#39;&lt;/script&gt;\n</p>",
            Text("<p>{{v}}</p>", O(("v", S("<script>alert(\"a\") & 'b'</script>\r\n"))), TemplateEscape.Html));
        Refused("{{v}}", O(("v", S("a\u0000"))), TemplateRenderStatus.InvalidVariable, "v", TemplateEscape.Html);
    }

    [Theory]
    [InlineData("https://example.org/a?b=1&c=2", "https://example.org/a?b=1&amp;c=2")]
    [InlineData("HTTP://example.org/'x'", "HTTP://example.org/&#39;x&#39;")]
    [InlineData("mailto:person@example.org", "mailto:person@example.org")]
    public void A_whole_url_value_is_accepted_and_escaped(string value, string expected) =>
        Assert.Equal(expected, Text("{{v}}", O(("v", S(value))), TemplateEscape.UrlStart));

    [Theory]
    [InlineData("")]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("vbscript:x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("//example.org/a")]
    [InlineData("/relative")]
    [InlineData("example.org")]
    [InlineData("https:example.org")]
    [InlineData("https://")]
    [InlineData("mailto:")]
    [InlineData(" https://example.org")]
    [InlineData("https://example.org/a b")]
    [InlineData("https://example.org/\n")]
    [InlineData("https://example.org/\u00a0")]
    [InlineData("https://example.org/\u202e")]
    [InlineData("https://example.org/\u0000")]
    public void Any_other_url_value_is_refused(string value) =>
        Refused("{{v}}", O(("v", S(value))), TemplateRenderStatus.InvalidVariable, "v", TemplateEscape.UrlStart);

    [Fact]
    public void A_value_after_a_literal_scheme_is_a_url_component()
    {
        var variables = O(("v", S("a b/?#&=%\"<>@è\r\n")));
        Assert.Equal("a%20b%2F%3F%23%26%3D%25%22%3C%3E%40%C3%A8%0A", Text("{{v}}", variables, TemplateEscape.UrlPart));
        Assert.Equal("a%20b%2F%3F%23%26%3D%25%22%3C%3E@%C3%A8%0A", Text("{{v}}", variables, TemplateEscape.UrlPartMailto));
        Assert.Equal("7", Text("{{v}}", O(("v", I(7))), TemplateEscape.UrlPart));
        Refused("{{v}}", O(("v", S("a\u0000"))), TemplateRenderStatus.InvalidVariable, "v", TemplateEscape.UrlPart);
    }

    [Fact]
    public void Loop_iterations_are_bounded_across_the_whole_part()
    {
        var hundred = L(Enumerable.Range(0, 100).Select(_ => I(1)).ToArray());
        var variables = O(("a", hundred), ("b", L(Enumerable.Range(0, 9).Select(_ => I(1)).ToArray())));
        // 9 outer iterations and 100 inner ones in each of them are 909.
        const string source = "{{#each b}}{{#each @root.a}}{{/each}}{{/each}}";
        Assert.Equal(TemplateRenderStatus.Rendered, Render(source, variables).Status);
        Refused(source + "{{#each a}}{{/each}}", variables, TemplateRenderStatus.TooLarge, null);
    }

    [Fact]
    public void Output_is_bounded_in_utf8_bytes_and_stops_at_once()
    {
        Assert.Equal(TemplateRenderStatus.Rendered, Render("{{v}}a", O(("v", S("è"))), maximum: 3).Status);
        Assert.Equal(TemplateRenderStatus.TooLarge, Render("{{v}}a", O(("v", S("è"))), maximum: 2).Status);
        Assert.Equal(TemplateRenderStatus.TooLarge, Render("{{v}}", O(("v", S("<<"))), TemplateEscape.Html, maximum: 7).Status);
        // A small template that would expand far past the limit is stopped.
        var variables = O(("a", L(Enumerable.Range(0, 100).Select(_ => I(1)).ToArray())), ("big", S(new string('x', 8192))));
        Assert.Equal(TemplateRenderStatus.TooLarge, Render("{{#each a}}{{@root.big}}{{/each}}", variables).Status);
    }

    [Fact]
    public void A_value_is_never_read_as_a_template() =>
        Assert.Equal("{{secret}} {{#if a}}", Text("{{a}} {{b}}", O(("a", S("{{secret}}")), ("b", S("{{#if a}}")),
            ("secret", S("x")))));

    [Fact]
    public void The_unsubscribe_link_comes_from_the_server_only()
    {
        const string source = "{{#if @unsubscribeUrl}}out {{@unsubscribeUrl}}{{else}}none{{/if}} {{#each items}}{{@unsubscribeUrl}};{{/each}}";
        var variables = TemplateVariables.TryCreate(O(("items", L(S("a"), S("b"))), ("unsubscribeUrl", S("https://evil.test"))))!;
        var document = TemplateParser.Parse(source, 1000).Document!;
        var escapes = Enumerable.Repeat(TemplateEscape.Html, document.Outputs).ToArray();

        var linked = TemplateRenderer.Render(document, escapes, variables, 1000, "https://mail.test/u?a=1&b=2");
        Assert.Equal("out https://mail.test/u?a=1&amp;b=2 https://mail.test/u?a=1&amp;b=2;https://mail.test/u?a=1&amp;b=2;", linked.Output);

        var none = TemplateRenderer.Render(document, escapes, variables, 1000);
        Assert.Equal((TemplateRenderStatus.MissingVariable, "@unsubscribeUrl"), (none.Status, none.Variable));
    }
}
