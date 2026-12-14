using System.Diagnostics;
using System.Text;
using Farol.Core;
using Farol.Engine.Refactoring;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 005, AC-103 – AC-106: finding the code to extract by its text, and refusing what is not extractable.</summary>
public sealed class TextSelectionTests
{
    private const string CSharp = """
        class PriceCalculator
        {
            decimal Total(decimal subtotal, decimal discount)
            {
                // the discount applies to the subtotal
                var label = "subtotal * discount";
                var cut = subtotal * discount;
                var other = subtotal * discount;
                return subtotal - cut + 1 + 2;
            }
        }
        """;

    private static string Found(string source, string text, int? startLine = null, string language = LanguageNames.CSharp)
    {
        var sourceText = SourceText.From(source);
        return sourceText.ToString(TextSelection.Find(sourceText, text, startLine, language, "PriceCalculator.cs"));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Refusal(Action action) => Assert.Throws<FarolException>(action).Message;

    private static void Extractable(string source, string text, int? startLine = null)
    {
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: Ct);
        var sourceText = tree.GetText(Ct);
        TextSelection.EnsureExtractable(tree.GetRoot(Ct), TextSelection.Find(sourceText, text, startLine, LanguageNames.CSharp, "PriceCalculator.cs"), "PriceCalculator.cs");
    }

    [Fact]
    public void AC103_whitespace_and_line_breaks_may_differ_from_the_file()
    {
        Assert.Equal("subtotal - cut + 1 + 2", Found(CSharp, "subtotal-cut+1+2"));
        Assert.Equal("subtotal - cut + 1 + 2", Found(CSharp, "  subtotal  -\n   cut + 1 +\t2 "));
        Assert.Equal("var cut = subtotal * discount;\n        var other", Found(CSharp.ReplaceLineEndings("\n"), "var cut = subtotal * discount; var other"));
    }

    [Fact]
    public void AC103_words_stay_apart_and_other_characters_must_be_equal()
    {
        Assert.Contains("matches nothing", Refusal(() => Found(CSharp, "varcut = subtotal * discount;")), StringComparison.Ordinal);
        Assert.Contains("matches nothing", Refusal(() => Found(CSharp, "subtotal + cut")), StringComparison.Ordinal);
    }

    [Fact]
    public void AC104_a_text_that_occurs_more_than_once_names_its_lines_and_startLine_picks_one()
    {
        // In code twice (lines 7 and 8), and once in the string of line 6.
        var refusal = Refusal(() => Found(CSharp, "subtotal * discount"));
        Assert.Contains("3 times", refusal, StringComparison.Ordinal);
        Assert.Contains("lines 6, 7, 8", refusal, StringComparison.Ordinal);

        var tree = CSharpSyntaxTree.ParseText(CSharp, cancellationToken: Ct);
        var span = TextSelection.Find(tree.GetText(Ct), "subtotal * discount", 8, LanguageNames.CSharp, "PriceCalculator.cs");
        Assert.Equal(8, tree.GetText(Ct).Lines.GetLineFromPosition(span.Start).LineNumber + 1);
        Assert.Contains("not on line 3", Refusal(() => Found(CSharp, "subtotal * discount", 3)), StringComparison.Ordinal);
    }

    [Fact]
    public void AC105_a_text_that_matches_nothing_names_the_line_where_its_start_is()
    {
        var refusal = Refusal(() => Found(CSharp, "var cut = subtotal *  discount + 1;"));
        Assert.Contains("matches nothing", refusal, StringComparison.Ordinal);
        Assert.Contains("line 7", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void AC105_whole_expressions_and_whole_statements_are_extractable()
    {
        Extractable(CSharp, "subtotal * discount", 7);
        Extractable(CSharp, "subtotal - cut");
        Extractable(CSharp, "var cut = subtotal * discount; var other = subtotal * discount;");
    }

    [Fact]
    public void AC105_a_comment_a_string_or_part_of_an_expression_or_statement_is_refused()
    {
        Assert.Contains("in a comment", Refusal(() => Extractable(CSharp, "applies to the subtotal")), StringComparison.Ordinal);
        Assert.Contains("inside a string literal", Refusal(() => Extractable(CSharp, "subtotal * discount", 6)), StringComparison.Ordinal);
        Assert.Contains("part of the expression", Refusal(() => Extractable(CSharp, "cut + 1")), StringComparison.Ordinal);
        Assert.Contains("inside the statement", Refusal(() => Extractable(CSharp, "subtotal * discount; var other")), StringComparison.Ordinal);
    }

    [Fact]
    public void AC106_visual_basic_line_continuations_count_as_whitespace()
    {
        const string Vb = """
            Public Class ShippingCalculator
                Public Function Total(subtotal As Decimal, shipping As Decimal) As Decimal
                    Return subtotal + _
                        shipping
                End Function
            End Class
            """;

        Assert.StartsWith("subtotal + _", Found(Vb, "subtotal + shipping", language: LanguageNames.VisualBasic), StringComparison.Ordinal);
        var tree = VisualBasicSyntaxTree.ParseText(Vb, cancellationToken: Ct);
        var span = TextSelection.Find(tree.GetText(Ct), "subtotal + shipping", null, LanguageNames.VisualBasic, "ShippingCalculator.vb");
        TextSelection.EnsureExtractable(tree.GetRoot(Ct), span, "ShippingCalculator.vb");
    }

    [Fact]
    public void AC106_visual_basic_comments_and_partial_expressions_are_refused()
    {
        const string Vb = """
            Public Class ShippingCalculator
                ' subtotal plus shipping
                Public Function Total(subtotal As Decimal, shipping As Decimal) As Decimal
                    Return subtotal + shipping + 1
                End Function
            End Class
            """;

        var tree = VisualBasicSyntaxTree.ParseText(Vb, cancellationToken: Ct);
        void Check(string text) => TextSelection.EnsureExtractable(tree.GetRoot(Ct), TextSelection.Find(tree.GetText(Ct), text, null, LanguageNames.VisualBasic, "ShippingCalculator.vb"), "ShippingCalculator.vb");
        Assert.Contains("in a comment", Refusal(() => Check("subtotal plus shipping")), StringComparison.Ordinal);
        Assert.Contains("part of the expression", Refusal(() => Check("shipping + 1")), StringComparison.Ordinal);
        Check("subtotal + shipping");
    }

    [Fact]
    public void Finding_a_text_in_a_file_of_5000_lines_takes_under_50_ms()
    {
        var file = new StringBuilder("class Big\n{\n    void M()\n    {\n");
        for (var i = 0; i < 5000; i++)
        {
            file.Append("        var value").Append(i).Append(" = Compute(").Append(i).Append(", \"text\") * 2;\n");
        }

        file.Append("    }\n}\n");
        var source = SourceText.From(file.ToString());
        TextSelection.Find(source, "Compute(4999, \"text\") * 2", null, LanguageNames.CSharp, "Big.cs");

        var times = new List<double>();
        for (var run = 0; run < 20; run++)
        {
            var clock = Stopwatch.StartNew();
            TextSelection.Find(source, "var value4999 = Compute(4999, \"text\") * 2;", null, LanguageNames.CSharp, "Big.cs");
            times.Add(clock.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        Assert.True(times[18] < 50, $"p95 {times[18]:0.0} ms");
    }
}
