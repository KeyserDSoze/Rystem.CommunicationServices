using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains.Templates;
using Rystem.CommunicationServices.Infrastructures.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class TemplateTextFallbackTests
{
    private static readonly TemplateCompiler Compiler = new(new MimeKitTemplateHtmlInspector());

    /// <summary>The derived source, which must itself be a valid text template for the same HTML.</summary>
    private static string Derived(string html)
    {
        var derived = Compiler.DeriveText(html);
        Assert.Null(derived.Error);
        Assert.NotNull(derived.Text);
        Assert.Null(Compiler.Compile(new("s", html, derived.Text)).Error);
        return derived.Text!;
    }

    private static string Rendered(string html, params KeyValuePair<string, TemplateValue>[] variables)
    {
        var part = Compiler.Compile(new("s", html, Derived(html))).Template!.Text!;
        var result = TemplateRenderer.Render(part.Document, part.Escapes,
            TemplateVariables.TryCreate(TemplateValue.Object(variables))!, 32_768);
        Assert.Equal(TemplateRenderStatus.Rendered, result.Status);
        return result.Output!;
    }

    [Theory]
    [InlineData("<p>Hello  {{name}},</p>\n<p>Bye</p>", "Hello {{name}},\n\nBye")]
    [InlineData("<h1>Title</h1><div>one<br>two<br><br>four</div>", "Title\n\none\ntwo\n\nfour")]
    [InlineData("<p><a href=\"https://example.org/a?b=1&amp;c=2\">docs</a></p>", "docs (https://example.org/a?b=1&c=2)")]
    [InlineData("<a href=\"https://example.org\">https://example.org</a>", "https://example.org")]
    [InlineData("<a href=\"#top\">top</a> <a name=x>here</a>", "top here")]
    [InlineData("<a href=\"{{url}}\"><img src=\"https://example.org/i.png\" alt=\"Open {{name}}\"></a>", "Open {{name}} ({{url}})")]
    [InlineData("<a href=\"https://example.org/{{id}}\">{{label}}</a>", "{{label}} (https://example.org/{{id}})")]
    [InlineData("<head><title>T</title><style>p{}</style></head><body><!-- c --><script>x()</script><p>x</p></body>", "x")]
    [InlineData("<p>a&nbsp;&amp;&lt;b&gt; &#8364;</p>", "a &<b> €")]
    [InlineData("<p>\\{{x}} &#123;&#123;y}}</p>", "\\{{x}} \\{{y}}")]
    [InlineData("<b>{</b>{{x}} <b>\\</b>{{y}}", "{ {{x}} \\ {{y}}")]
    [InlineData("<table><tr><td>a</td><td>b</td></tr>\n <tr><td>c</td></tr></table>", "a b\nc")]
    [InlineData("<p>{{#if vip}}<b>VIP</b>{{else}}standard{{/if}}</p>", "{{#if vip}}VIP{{else}}standard{{/if}}")]
    [InlineData("<p class=\"{{#if a}}x{{/if}}\" title=\"{{t}}\">y</p>", "y")]
    [InlineData("<ul>{{#each items}}\n  <li>{{name}}</li>\n{{/each}}</ul><p>end</p>", "{{#each items}}\n- {{name}}{{/each}}\n\nend")]
    [InlineData("<pre>a\n  b</pre>", "a\n  b")]
    [InlineData("<p>x</p><hr><p>y</p>", "x\n\n---\n\ny")]
    // Links do not nest, and one left open ends with the document.
    [InlineData("<a href=\"https://example.org/1\">one <a href=\"https://example.org/2\">two</a>", "one (https://example.org/1) two (https://example.org/2)")]
    [InlineData("<p><a href=\"https://example.org\">docs</p>", "docs (https://example.org)")]
    public void Html_becomes_readable_text(string html, string expected) => Assert.Equal(expected, Derived(html));

    [Fact]
    public void Lists_render_one_line_per_item()
    {
        static TemplateValue Item(string name) => TemplateValue.Object([new("name", TemplateValue.String(name))]);
        Assert.Equal("Items:\n\n- a\n- b\n\nbye", Rendered("Items:<ul>{{#each items}}<li>{{name}}</li>{{/each}}</ul>bye",
            new KeyValuePair<string, TemplateValue>("items", TemplateValue.List([Item("a"), Item("b")]))));
    }

    [Fact]
    public void Html_without_text_cannot_derive_a_part()
    {
        var derived = Compiler.DeriveText("<img src=\"https://example.org/a.png\">");
        Assert.Null(derived.Text);
        Assert.Equal(("text", "text_part_required"), (derived.Error!.Part, derived.Error.Reason));
    }

    [Fact]
    public void Text_is_derived_only_from_valid_html()
    {
        var derived = Compiler.DeriveText("<p title={{a}}>x</p>");
        Assert.Null(derived.Text);
        Assert.Equal(("html", "placeholder_unquoted_value"), (derived.Error!.Part, derived.Error.Reason));
    }
}
