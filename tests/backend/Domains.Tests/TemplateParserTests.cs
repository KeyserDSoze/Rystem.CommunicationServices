using Rystem.CommunicationServices.Domains.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Domains.Tests;

public sealed class TemplateParserTests
{
    private static TemplateDocument Parsed(string source)
    {
        var result = TemplateParser.Parse(source, TemplateLimits.MaximumHtmlSourceBytes);
        Assert.Null(result.Error);
        Assert.NotNull(result.Document);
        return result.Document!;
    }

    private static TemplateSyntaxError Refused(string source, int maximum = TemplateLimits.MaximumHtmlSourceBytes,
        bool singleLine = false)
    {
        var result = TemplateParser.Parse(source, maximum, singleLine);
        Assert.Null(result.Document);
        Assert.NotNull(result.Error);
        return result.Error!;
    }

    private static string Literal(TemplateNode node) => Assert.IsType<TemplateLiteral>(node).Text;

    [Fact]
    public void Every_syntax_form_becomes_a_node()
    {
        var document = Parsed("""
            {{ name }}{{customer.name}}{{#if vip}}yes{{else}}no{{/if}}{{#if vip}}x{{/if}}{{#each items}}{{this}}{{this.price}}{{price}}{{@root.currency}}{{/each}}{{! note }}
            """.Trim());
        var nodes = document.Nodes;
        Assert.Equal(5, nodes.Count);
        Assert.Equal(new[] { "name" }, Assert.IsType<TemplateOutput>(nodes[0]).Path.Segments);
        Assert.Equal(new[] { "customer", "name" }, Assert.IsType<TemplateOutput>(nodes[1]).Path.Segments);
        var condition = Assert.IsType<TemplateIf>(nodes[2]);
        Assert.Equal("yes", Literal(Assert.Single(condition.Then)));
        Assert.Equal("no", Literal(Assert.Single(condition.Else!)));
        Assert.Null(Assert.IsType<TemplateIf>(nodes[3]).Else);
        var each = Assert.IsType<TemplateEach>(nodes[4]);
        var outputs = each.Body.Cast<TemplateOutput>().ToArray();
        Assert.Equal((false, true, 0), (outputs[0].Path.FromRoot, outputs[0].Path.FromItem, outputs[0].Path.Segments.Count));
        Assert.Equal((false, true, "price"), (outputs[1].Path.FromRoot, outputs[1].Path.FromItem, outputs[1].Path.Segments[0]));
        // Inside each a plain name belongs to the item; the root is reached only with @root.
        Assert.Equal((false, true, "price"), (outputs[2].Path.FromRoot, outputs[2].Path.FromItem, outputs[2].Path.Segments[0]));
        Assert.Equal((true, false, "currency"), (outputs[3].Path.FromRoot, outputs[3].Path.FromItem, outputs[3].Path.Segments[0]));
        Assert.Equal(6, document.Outputs);
        Assert.Equal(Enumerable.Range(0, 6), new[] { (TemplateOutput)nodes[0], (TemplateOutput)nodes[1] }
            .Concat(outputs).Select(x => x.Slot));
        Assert.Equal(new[] { "name", "customer.name", "vip", "items", "items.price", "currency" }, document.Variables);
        // Which of them are written and which are repeated over tells an editor what to ask a value for.
        Assert.Equal(new[] { "name", "customer.name", "items", "items.price", "currency" }, document.Values);
        Assert.Equal(new[] { "items" }, document.Lists);
    }

    [Fact]
    public void An_escaped_opening_is_literal_text_and_a_comment_disappears()
    {
        var document = Parsed("a \\{{name}} {{! {{ hidden }} b }} c");
        Assert.Equal(0, document.Outputs);
        Assert.Equal("a {{name}}  b }} c", string.Concat(document.Nodes.Select(Literal)));
    }

    [Fact]
    public void Single_braces_and_closing_braces_are_text() =>
        Assert.Equal("@media x { a { b:c } }}", string.Concat(Parsed("@media x { a { b:c } }}").Nodes.Select(Literal)));

    [Fact]
    public void Carriage_return_line_feed_becomes_line_feed() =>
        Assert.Equal("a\nb", string.Concat(Parsed("a\r\nb").Nodes.Select(Literal)));

    [Theory]
    [InlineData("a {{name", "unclosed_tag", 1, 3)]
    [InlineData("a\nbb {{", "unclosed_tag", 2, 4)]
    [InlineData("{{}}", "empty_name", 1, 1)]
    [InlineData("{{   }}", "empty_name", 1, 1)]
    [InlineData("{{#if}}x{{/if}}", "empty_name", 1, 1)]
    [InlineData("{{{name}}}", "unknown_tag", 1, 1)]
    [InlineData("{{& name}}", "unknown_tag", 1, 1)]
    [InlineData("{{> partial}}", "unknown_tag", 1, 1)]
    [InlineData("{{#unless a}}{{/unless}}", "unknown_tag", 1, 1)]
    [InlineData("{{^a}}{{/a}}", "unknown_tag", 1, 1)]
    [InlineData("{{a b}}", "invalid_name", 1, 1)]
    [InlineData("{{a..b}}", "invalid_name", 1, 1)]
    [InlineData("{{1a}}", "invalid_name", 1, 1)]
    [InlineData("{{a.this}}{{a-b}}", "invalid_name", 1, 11)]
    [InlineData("{{a.b.c.d.e.f.g.h.i}}", "invalid_name", 1, 1)]
    [InlineData("{{@root}}", "invalid_name", 1, 1)]
    [InlineData("{{@unsubscribe}}", "unknown_system_value", 1, 1)]
    [InlineData("{{@unsubscribeUrl.host}}", "unknown_system_value", 1, 1)]
    [InlineData("{{@root.@unsubscribeUrl}}", "invalid_name", 1, 1)]
    [InlineData("{{#each @unsubscribeUrl}}{{/each}}", "unknown_system_value", 1, 1)]
    [InlineData("{{#if @index}}{{/if}}", "unknown_system_value", 1, 1)]
    [InlineData("{{this}}", "this_outside_each", 1, 1)]
    [InlineData("{{#if this.a}}{{/if}}", "this_outside_each", 1, 1)]
    [InlineData("x {{#if a}}y", "unclosed_block", 1, 3)]
    [InlineData("{{#each a}}{{#if b}}{{/each}}{{/if}}", "mismatched_end", 1, 21)]
    [InlineData("{{/if}}", "unexpected_end", 1, 1)]
    [InlineData("{{else}}", "unexpected_else", 1, 1)]
    [InlineData("{{#each a}}{{else}}{{/each}}", "unexpected_else", 1, 12)]
    [InlineData("{{#if a}}{{else}}{{else}}{{/if}}", "unexpected_else", 1, 18)]
    [InlineData("a\u0000b", "invalid_characters", 1, 2)]
    [InlineData("a\n\rb", "invalid_characters", 2, 1)]
    public void Errors_name_the_reason_line_and_column(string source, string reason, int line, int column) =>
        Assert.Equal(new TemplateSyntaxError(reason, line, column), Refused(source));

    [Fact]
    public void The_unsubscribe_link_is_a_system_value_and_not_a_variable_of_the_caller()
    {
        var parsed = TemplateParser.Parse(
            "{{#each items}}{{@unsubscribeUrl}}{{/each}}{{#if @unsubscribeUrl}}x{{/if}}", 1000);
        Assert.Null(parsed.Error);
        Assert.Equal(["items"], parsed.Document!.Variables);
        // A subject is a header: it takes no link.
        Assert.Equal(new TemplateSyntaxError("unknown_system_value", 1, 1),
            TemplateParser.Parse("{{@unsubscribeUrl}}", 1000, singleLine: true).Error);
    }

    // Not InlineData: the runner replaces a lone surrogate before the test sees it.
    [Fact]
    public void A_lone_surrogate_is_refused()
    {
        Assert.Equal(new TemplateSyntaxError("invalid_characters", 1, 3), Refused("ab\ud800"));
        Assert.Equal(new TemplateSyntaxError("invalid_characters", 1, 1), Refused("\udc00a"));
    }

    [Fact]
    public void A_single_line_part_refuses_line_breaks_and_separators()
    {
        foreach (var source in new[] { "a\nb", "a\r\nb", "a\tb", "a\u2028b", "a\u2029b" })
            Assert.Equal("invalid_characters", Refused(source, singleLine: true).Reason);
    }

    [Fact]
    public void Source_size_is_counted_in_utf8_bytes()
    {
        Assert.NotNull(TemplateParser.Parse(new string('è', 250), 500).Document);
        Assert.Equal("source_too_large", Refused(new string('è', 250) + "a", 500).Reason);
    }

    [Fact]
    public void Nodes_are_bounded()
    {
        var atLimit = string.Concat(Enumerable.Repeat("{{a}}", TemplateLimits.MaximumNodes));
        Assert.Equal(TemplateLimits.MaximumNodes, Parsed(atLimit).Outputs);
        Assert.Equal("too_many_nodes", Refused(atLimit + "{{a}}").Reason);
    }

    [Fact]
    public void Blocks_nest_at_most_four_deep()
    {
        static string Nested(int depth) => string.Concat(Enumerable.Repeat("{{#if a}}", depth)) + "x" +
            string.Concat(Enumerable.Repeat("{{/if}}", depth));
        Parsed(Nested(TemplateLimits.MaximumBlockDepth));
        Assert.Equal("block_too_deep", Refused(Nested(TemplateLimits.MaximumBlockDepth + 1)).Reason);
    }

    [Fact]
    public void Random_input_never_throws()
    {
        var random = new Random(11);
        var pieces = new[] { "{{", "}}", "{", "}", "#if ", "#each ", "/if", "/each", "else", "this", "@root.", "a", ".", " ",
            "!", "\\", "\n", "\r", "<", "\u0001", "\ud800", "è" };
        for (var round = 0; round < 3000; round++)
        {
            var source = string.Concat(Enumerable.Range(0, random.Next(20)).Select(_ => pieces[random.Next(pieces.Length)]));
            var result = TemplateParser.Parse(source, 1000);
            Assert.True(result.Document is null ^ result.Error is null, "exactly one of document and error");
        }
    }
}
