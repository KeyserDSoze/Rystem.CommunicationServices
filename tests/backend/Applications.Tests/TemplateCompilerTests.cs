using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains.Templates;
using Rystem.CommunicationServices.Infrastructures.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class TemplateCompilerTests
{
    private static readonly TemplateCompiler Compiler = new(new MimeKitTemplateHtmlInspector());

    private static CompiledTemplate Compiled(string? html, string subject = "s", string? text = null)
    {
        var result = Compiler.Compile(new(subject, html, text));
        Assert.Null(result.Error);
        Assert.NotNull(result.Template);
        return result.Template!;
    }

    private static TemplateCompileError Refused(string? html, string subject = "s", string? text = null)
    {
        var result = Compiler.Compile(new(subject, html, text));
        Assert.Null(result.Template);
        Assert.NotNull(result.Error);
        return result.Error!;
    }

    [Fact]
    public void The_unsubscribe_link_takes_link_and_text_positions_and_is_kept_in_the_derived_text()
    {
        const string html = "<p><a href=\"{{@unsubscribeUrl}}\">Leave</a> {{#if @unsubscribeUrl}}{{@unsubscribeUrl}}{{/if}} {{name}}</p>";
        var template = Compiled(html);
        Assert.Equal(["name"], template.Variables);
        Assert.Empty(template.Flags);
        Assert.Equal([TemplateEscape.UrlStart, TemplateEscape.Html, TemplateEscape.Html], template.Html!.Escapes);
        var derived = Compiler.DeriveText(html);
        Assert.Null(derived.Error);
        Assert.Contains("{{@unsubscribeUrl}}", derived.Text);
        Assert.DoesNotContain("@root", derived.Text);
        var rendered = TemplateRendering.Render(Compiled(html, "s", derived.Text),
            TemplateVariables.TryCreate(TemplateValue.Object([KeyValuePair.Create("name", TemplateValue.String("Ada"))]))!,
            "https://mail.test/u");
        Assert.Contains("href=\"https://mail.test/u\"", rendered.Html);
        Assert.Contains("https://mail.test/u", rendered.Text);
    }

    [Theory]
    [InlineData("<p>{{a}}</p>", "Html")]
    [InlineData("a < b {{a}} > c", "Html")]
    [InlineData("<p class=\"x {{a}}\">y</p>", "Html")]
    [InlineData("<p title='{{a}}'>y</p>", "Html")]
    [InlineData("<br/><td width=600 bgcolor=\"{{a}}\">y</td>", "Html")]
    [InlineData("<a href=\"{{a}}\">x</a>", "UrlStart")]
    [InlineData("<A HREF='{{a}}'>x</A>", "UrlStart")]
    [InlineData("<a xlink:href=\"{{a}}\">x</a>", "UrlStart")]
    [InlineData("<form action=\"{{a}}\"><button formaction=\"{{a}}\">x</button></form>", "UrlStart,UrlStart")]
    [InlineData("<table background=\"{{a}}\"></table><video poster=\"{{a}}\"></video><blockquote cite=\"{{a}}\"></blockquote>",
        "UrlStart,UrlStart,UrlStart")]
    [InlineData("<img src=\"{{a}}\" alt=\"{{b}}\">", "UrlStart,Html")]
    [InlineData("<a href=\"https://example.org/{{a}}?q={{b}}\">x</a>", "UrlPart,UrlPart")]
    [InlineData("<a href=\"HTTP://example.org/{{a}}\">x</a>", "UrlPart")]
    [InlineData("<a href=\"MailTo:{{a}}?subject={{b}}\">x</a>", "UrlPartMailto,UrlPartMailto")]
    [InlineData("<a href=\"{{a}}/orders/{{b}}\">x</a>", "UrlStart,UrlPart")]
    [InlineData("<!-- note --><p>{{a}}</p>", "Html")]
    [InlineData("<!--[if mso]><table width=600><tr><td><![endif]--><p>{{a}}</p><!--[if mso]></td></tr></table><![endif]-->", "Html")]
    [InlineData("<!--[if !mso]><!--><p>{{a}}</p><!--<![endif]-->", "Html")]
    [InlineData("<style><!-- p { color: red } --></style><title>Order</title><p>{{a}}</p>", "Html")]
    [InlineData("<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Transitional//EN\" \"http://www.w3.org/TR/x.dtd\"><p>{{a}}</p>", "Html")]
    // A malformed DOCTYPE still ends at its first greater-than sign, so this is element text.
    [InlineData("<!DOCTYPE html \">{{a}}", "Html")]
    [InlineData("<svg><style>p{}</style></svg><p>no placeholder</p>", "")]
    public void Allowed_positions_choose_the_escape(string html, string escapes) =>
        Assert.Equal(escapes, string.Join(',', Compiled(html).Html!.Escapes));

    [Theory]
    [InlineData("<{{a}}>", "placeholder_in_tag")]
    [InlineData("<p{{a}}>", "placeholder_in_tag")]
    [InlineData("</{{a}}>", "placeholder_in_tag")]
    [InlineData("<p {{a}}>", "placeholder_in_tag")]
    [InlineData("<p {{a}}=\"1\">", "placeholder_in_tag")]
    [InlineData("<p title={{a}}>", "placeholder_unquoted_value")]
    [InlineData("<p title=x{{a}}>", "placeholder_unquoted_value")]
    [InlineData("<p title= {{a}} >", "placeholder_unquoted_value")]
    [InlineData("<p title=\"x\"{{a}}>", "placeholder_in_tag")]
    [InlineData("<a/{{a}}>", "placeholder_in_tag")]
    [InlineData("<p title=\"{{a}}", "placeholder_in_tag")]
    [InlineData("<!-- {{a}} -->", "placeholder_in_comment")]
    [InlineData("<!--[if mso]>{{a}}<![endif]-->", "placeholder_in_comment")]
    [InlineData("<!--{{a}}", "placeholder_in_comment")]
    [InlineData("<!-->--><!--x--!><!--{{a}}-->", "placeholder_in_comment")]
    [InlineData("<!{{a}}>", "placeholder_in_comment")]
    [InlineData("<?x {{a}}>", "placeholder_in_comment")]
    [InlineData("<!DOCTYPE html {{a}}>", "placeholder_in_comment")]
    [InlineData("<script>var x = '{{a}}';</script>", "placeholder_in_raw_text")]
    [InlineData("<STYLE>p { color: {{a}} }</STYLE>", "placeholder_in_raw_text")]
    [InlineData("<style></stylex>{{a}}</style>", "placeholder_in_raw_text")]
    [InlineData("<textarea>{{a}}</textarea>", "placeholder_in_raw_text")]
    [InlineData("<title>{{a}}</title>", "placeholder_in_raw_text")]
    [InlineData("<xmp>{{a}}</xmp>", "placeholder_in_raw_text")]
    [InlineData("<iframe>{{a}}</iframe>", "placeholder_in_raw_text")]
    [InlineData("<noscript>{{a}}</noscript>", "placeholder_in_raw_text")]
    [InlineData("<noembed>{{a}}</noembed>", "placeholder_in_raw_text")]
    [InlineData("<noframes>{{a}}</noframes>", "placeholder_in_raw_text")]
    [InlineData("<p onclick=\"{{a}}\">", "placeholder_in_forbidden_attribute")]
    [InlineData("<p ONLOAD=\"x('{{a}}')\">", "placeholder_in_forbidden_attribute")]
    [InlineData("<p style=\"color:{{a}}\">", "placeholder_in_forbidden_attribute")]
    [InlineData("<iframe srcdoc=\"{{a}}\"></iframe>", "placeholder_in_forbidden_attribute")]
    [InlineData("<img srcset=\"{{a}}\">", "placeholder_in_forbidden_attribute")]
    [InlineData("<img usemap=\"{{a}}\">", "placeholder_in_forbidden_attribute")]
    [InlineData("<meta content=\"{{a}}\">", "placeholder_in_forbidden_element")]
    [InlineData("<meta http-equiv=\"refresh\" content=\"0;url={{a}}\">", "placeholder_in_forbidden_element")]
    [InlineData("<script src=\"{{a}}\"></script>", "placeholder_in_forbidden_element")]
    [InlineData("<style media=\"{{a}}\"></style>", "placeholder_in_forbidden_element")]
    [InlineData("<link rel=stylesheet href=\"{{a}}\">", "placeholder_in_forbidden_element")]
    [InlineData("<base href=\"{{a}}\">", "placeholder_in_forbidden_element")]
    [InlineData("<embed src=\"{{a}}\">", "placeholder_in_forbidden_element")]
    [InlineData("<object data=\"{{a}}\"></object>", "placeholder_in_forbidden_element")]
    [InlineData("<param name=\"movie\" value=\"{{a}}\">", "placeholder_in_forbidden_element")]
    [InlineData("<a href=\"x{{a}}\">x</a>", "url_prefix_required")]
    [InlineData("<a href=\"/{{a}}\">x</a>", "url_prefix_required")]
    [InlineData("<a href=\" {{a}}\">x</a>", "url_prefix_required")]
    [InlineData("<a href=\"//{{a}}\">x</a>", "url_prefix_required")]
    [InlineData("<a href=\"https:{{a}}\">x</a>", "url_prefix_required")]
    [InlineData("<a href=\"javascript:{{a}}\">x</a>", "url_prefix_required")]
    [InlineData("<a href=\"data:text/html,{{a}}\">x</a>", "url_prefix_required")]
    [InlineData("<a href=\"&#104;ttps://{{a}}\">x</a>", "url_prefix_required")]
    [InlineData("<a href=\"{{#if a}}x{{/if}}\">x</a>", "block_in_url")]
    [InlineData("<a href=\"https://example{{#if a}}.org{{/if}}/\">x</a>", "block_in_url")]
    [InlineData("<img src=\"{{#if a}}{{b}}{{/if}}\">", "block_in_url")]
    [InlineData("<p {{#if a}}title=\"y\"{{/if}}>", "block_crosses_position")]
    [InlineData("<p title=\"{{#if a}}x\">y{{/if}}</p>", "block_crosses_position")]
    [InlineData("<p title=\"{{#if a}}\" class=\"{{/if}}\">", "block_crosses_position")]
    [InlineData("<p title=\"{{#if a}}\"></p><p title=\"{{/if}}\">", "block_crosses_position")]
    [InlineData("{{#if a}}<!--{{/if}}-->", "block_crosses_position")]
    [InlineData("{{#if a}}<style>{{/if}}</style>", "block_crosses_position")]
    [InlineData("<style>{{#if a}}</style><p>{{/if}}</p>", "block_crosses_position")]
    [InlineData("{{#if a}}x{{else}}<p {{/if}}>", "block_crosses_position")]
    [InlineData("<{{#if a}}b{{/if}}>", "block_crosses_position")]
    [InlineData("{{#each a}}<{{/each}}p>", "block_crosses_position")]
    [InlineData("<{{#if a}}{{/if}}script>", "block_crosses_position")]
    [InlineData("<!-- {{#if a}}x{{/if}} -->", "placeholder_in_comment")]
    [InlineData("<style>{{#if a}}p{}{{/if}}</style>", "placeholder_in_raw_text")]
    public void Forbidden_positions_are_refused(string html, string reason)
    {
        var error = Refused(html);
        Assert.Equal(("html", reason), (error.Part, error.Reason));
    }

    // Text that an empty value or a dropped block would join into markup.
    [Theory]
    [InlineData("<{{a}}script>")]
    [InlineData("<!{{a}}--")]
    [InlineData("<!-{{a}}-x")]
    [InlineData("</{{a}}p>")]
    [InlineData("a <{{! c }}{{a}}")]
    [InlineData("<{{#if a}}{{/if}}img src=x onerror=alert(1)>")]
    public void A_placeholder_never_completes_markup(string html) => Assert.Equal("html", Refused(html).Part);

    [Theory]
    [InlineData("<svg></svg><p>{{a}}</p>")]
    [InlineData("<math></math><p>{{a}}</p>")]
    [InlineData("<p>{{a}}</p><plaintext>")]
    [InlineData("<![CDATA[x]]><p>{{a}}</p>")]
    [InlineData("<style><a></style><p>{{a}}</p>")]
    [InlineData("<select><style><a onclick=\"</style><p>{{a}}</p>\">")]
    [InlineData("<noscript><a title=\"</noscript>\"></a></noscript><p>{{a}}</p>")]
    [InlineData("<style><!-- <a --></style><p>{{a}}</p>")]
    [InlineData("<title></p></title><p>{{a}}</p>")]
    public void Markup_that_clients_may_read_differently_refuses_placeholders(string html)
    {
        var error = Refused(html);
        Assert.Equal(("html", "unsupported_markup"), (error.Part, error.Reason));
    }

    [Fact]
    public void Errors_locate_the_tag_in_its_part()
    {
        Assert.Equal(new TemplateCompileError("html", "placeholder_in_raw_text", 2, 11),
            Refused("<p>\n  <script>{{a}}</script>"));
        Assert.Equal(new TemplateCompileError("html", "placeholder_in_tag", 2, 7), Refused("<p>{{! x\n }}<p {{a}}>"));
        Assert.Equal(new TemplateCompileError("html", "unsupported_markup", 2, 3), Refused("{{a}}\n  <svg></svg>"));
        Assert.Equal(new TemplateCompileError("subject", "unclosed_tag", 1, 3), Refused("<p>x</p>", "a {{b"));
        Assert.Equal(new TemplateCompileError("text", "unclosed_block", 2, 1), Refused(null, text: "a\n{{#if b}}"));
        Assert.Equal(new TemplateCompileError("html", "unexpected_end", 1, 4), Refused("<p>{{/if}}</p>"));
    }

    [Fact]
    public void A_version_needs_a_subject_and_a_body_within_their_source_limits()
    {
        Assert.Equal(("subject", "empty_part"), Reason(Refused("<p>x</p>", " ")));
        Assert.Equal(("text", "body_required"), Reason(Refused(null)));
        Assert.Equal(("text", "body_required"), Reason(Refused("", text: "")));
        Assert.Equal(("subject", "invalid_characters"), Reason(Refused("<p>x</p>", "a\nb")));
        Assert.Equal(("subject", "source_too_large"), Reason(Refused("<p>x</p>", new string('a', 501))));
        Assert.Equal(("html", "source_too_large"), Reason(Refused(new string('a', 49_153))));
        Assert.Equal(("text", "source_too_large"), Reason(Refused(null, text: new string('a', 32_769))));
        Compiled(new string('a', 49_152), new string('a', 500), new string('a', 32_768));
        static (string, string) Reason(TemplateCompileError error) => (error.Part, error.Reason);
    }

    [Fact]
    public void Each_part_gets_its_own_escaping_and_the_variables_are_listed_once()
    {
        var template = Compiled("<p>{{name}} {{#each items}}{{price}}{{/each}}</p>", "Order {{order}}", "{{name}} {{order}}");
        Assert.Equal([TemplateEscape.Subject], template.Subject.Escapes);
        Assert.Equal([TemplateEscape.Html, TemplateEscape.Html], template.Html!.Escapes);
        Assert.Equal([TemplateEscape.Text, TemplateEscape.Text], template.Text!.Escapes);
        Assert.Equal(new[] { "order", "name", "items", "items.price" }, template.Variables);
        Assert.Null(Compiled(null, text: "x").Html);
    }

    [Fact]
    public void Blocks_may_wrap_elements_or_stay_inside_one_attribute_value()
    {
        var template = Compiled("""
            {{#if a}}<p>x</p>{{else}}<p>y</p>{{/if}}<ul>{{#each items}}<li class="{{#if @root.a}}on {{name}}{{else}}off{{/if}}">{{this}}</li>{{/each}}</ul>
            """);
        Assert.Equal([TemplateEscape.Html, TemplateEscape.Html], template.Html!.Escapes);
    }

    [Fact]
    public void Markup_from_a_value_stays_text_in_every_allowed_position()
    {
        var template = Compiled("<p title=\"{{v}}\" data-x='{{v}}'>{{v}}</p><a href=\"https://example.org/?q={{v}}\">x</a>");
        var variables = TemplateVariables.TryCreate(TemplateValue.Object([new("v",
            TemplateValue.String("\"'><script>alert(1)</script><a href=\"javascript:x"))]))!;
        var rendered = TemplateRenderer.Render(template.Html!.Document, template.Html.Escapes, variables, 32_768);
        Assert.Equal(TemplateRenderStatus.Rendered, rendered.Status);
        // Read the result independently: the only tags are the author's.
        var tags = new List<string>();
        using var reader = new StringReader(rendered.Output!);
        var tokenizer = new MimeKit.Text.HtmlTokenizer(reader);
        while (tokenizer.ReadNextToken(out var token))
            if (token is MimeKit.Text.HtmlTagToken tag && !tag.IsEndTag)
                tags.Add(tag.Name + ":" + string.Join(',', tag.Attributes.Select(x => x.Name)));
        Assert.Equal(new[] { "p:title,data-x", "a:href" }, tags);
    }

    [Theory]
    [InlineData("<script></script>", "script")]
    [InlineData("<form></form>", "form")]
    [InlineData("<iframe></iframe>", "frame")]
    [InlineData("<object></object>", "object")]
    [InlineData("<a href=\"http://example.org\">x</a>", "http_link")]
    [InlineData("<img src=\"HTTP://example.org/a.png\">", "http_link")]
    public void Deliverability_warnings_do_not_block(string html, string warning) =>
        Assert.Equal([warning], Compiled(html).Warnings);

    [Fact]
    public void A_part_close_to_the_rendered_limit_is_warned()
    {
        Assert.Empty(Compiled("<p>x</p>", text: new string('a', 29_000)).Warnings);
        Assert.Equal(["near_limit"], Compiled(new string('a', 30_000)).Warnings);
    }

    [Fact]
    public void Random_markup_never_throws_and_accepted_templates_keep_values_inert()
    {
        var random = new Random(23);
        var pieces = new[] { "<", ">", "/", "!", "-", "?", "=", "\"", "'", " ", "\n", "a", "p", "style", "script", "href",
            "title", "https://", "&", "{{v}}", "{{#if v}}", "{{/if}}", "<!--", "-->", "<a ", "</p>", "svg", "[CDATA[" };
        var variables = TemplateVariables.TryCreate(TemplateValue.Object([new("v", TemplateValue.String("https://x/#\"'<b>"))]))!;
        var accepted = 0;
        for (var round = 0; round < 20_000; round++)
        {
            var html = string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => pieces[random.Next(pieces.Length)]));
            var result = Compiler.Compile(new("s", html, null));
            Assert.True(result.Template is null ^ result.Error is null);
            if (result.Template?.Html is not { Document.Outputs: > 0 } part) continue;
            var rendered = TemplateRenderer.Render(part.Document, part.Escapes, variables, 32_768);
            if (rendered.Status != TemplateRenderStatus.Rendered) continue;
            accepted++;
            // Writing values changes no tag: names and attribute names match those of the same source with plain words.
            var plain = TemplateRenderer.Render(part.Document, part.Escapes, TemplateVariables.TryCreate(
                TemplateValue.Object([new("v", TemplateValue.String("https://x/w"))]))!, 32_768);
            Assert.Equal(Shape(plain.Output!), Shape(rendered.Output!));
        }
        Assert.True(accepted > 100, $"only {accepted} accepted");

        static string Shape(string html)
        {
            using var reader = new StringReader(html);
            var tokenizer = new MimeKit.Text.HtmlTokenizer(reader) { IgnoreTruncatedTags = false };
            var shape = new System.Text.StringBuilder();
            while (tokenizer.ReadNextToken(out var token))
                if (token is MimeKit.Text.HtmlTagToken tag)
                    shape.Append(tag.IsEndTag ? "</" : "<").Append(tag.Name).Append(' ')
                        .AppendJoin(' ', tag.Attributes.Select(x => x.Name)).Append('>');
                else if (token.Kind is MimeKit.Text.HtmlTokenKind.Comment or MimeKit.Text.HtmlTokenKind.DocType)
                    shape.Append("<!>");
            return shape.ToString();
        }
    }
}
