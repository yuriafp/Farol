using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Farol.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using CSharpKind = Microsoft.CodeAnalysis.CSharp.SyntaxKind;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;
using VisualBasicKind = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;

namespace Farol.Engine.Refactoring;

/// <summary>What to do next when a text selects nothing or too much, in the words of the tool that takes the text.</summary>
public sealed record TextSelectionHints(string Empty, string NoMatch, string Several, string SeveralOnLine)
{
    public static TextSelectionHints Extract { get; } = new(
        "Pass the code to extract as the file writes it, or startLine and endLine.",
        "Copy the code as the file writes it (whitespace may differ), or pass startLine and endLine.",
        "Pass startLine with the line of the occurrence to extract.",
        "Pass a longer text that occurs once on that line, or startLine and endLine.");

    public static TextSelectionHints CodeActions { get; } = new(
        "Pass the code as the file writes it, or line.",
        "Copy the code as the file writes it (whitespace may differ), or pass line.",
        "Pass startLine with the line of the occurrence you mean.",
        "Pass a longer text that occurs once on that line, or line and column.");

    public static TextSelectionHints Introduce { get; } = new(
        "Pass the expression as the file writes it.",
        "Copy the expression as the file writes it (whitespace may differ).",
        "Pass startLine with the line of the occurrence you mean.",
        "Pass a longer expression that occurs once on that line, or change the code by hand.");

    public static TextSelectionHints Symbol { get; } = new(
        "Pass path:text with the code as the file writes it, or path:line.",
        "Copy the code as the file writes it (whitespace may differ), or pass path:line.",
        "Pass a longer text that occurs once, or path:line:column.",
        "Pass a longer text that occurs once, or path:line:column.");
}

/// <summary>
/// Finds code in a file by its text (spec 005): every run of whitespace in the text matches any run of whitespace in
/// the file, Visual Basic line continuations included, and whitespace next to punctuation may be missing on either
/// side; everything else, comments included, must be equal.
/// </summary>
public static class TextSelection
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The span of <paramref name="text"/> in <paramref name="source"/>: the only occurrence, or the one that starts on <paramref name="startLine"/>. With <paramref name="sameMember"/>, the first of several in one member.</summary>
    public static TextSpan Find(SourceText source, string text, int? startLine, string language, string displayPath, TextSelectionHints? hints = null, Func<int, object?>? sameMember = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        hints ??= TextSelectionHints.Extract;
        var wanted = (text ?? string.Empty).Trim();
        if (wanted.Length == 0)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, "The text is empty.", hints.Empty);
        }

        var whole = source.ToString();
        var pattern = new Regex(Pattern(wanted, language == LanguageNames.VisualBasic), RegexOptions.CultureInvariant, MatchTimeout);
        var matches = pattern.Matches(whole).Where(m => m.Length > 0).ToList();
        if (matches.Count == 0)
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"The text matches nothing in {displayPath}.{Closest(source, wanted)}",
                hints.NoMatch);
        }

        // When every occurrence in a member is meant, the first one stands for them.
        if (sameMember is not null)
        {
            var candidates = matches.Where(m => startLine is not { } at || source.Lines.GetLineFromPosition(m.Index).LineNumber + 1 == at).ToList();
            if (candidates.Count > 0 && candidates.Select(m => sameMember(m.Index)).Distinct().Count() == 1)
            {
                return new TextSpan(candidates[0].Index, candidates[0].Length);
            }
        }

        int LineOf(Match m) => source.Lines.GetLineFromPosition(m.Index).LineNumber + 1;
        if (startLine is { } line)
        {
            var picked = matches.Where(m => LineOf(m) == line).ToList();
            if (picked.Count == 1)
            {
                return new TextSpan(picked[0].Index, picked[0].Length);
            }

            throw new FarolException(
                ErrorCodes.InvalidArgument,
                picked.Count == 0
                    ? $"The text occurs in {displayPath} on line(s) {Lines(matches.Select(LineOf))}, not on line {line}."
                    : $"The text occurs {picked.Count} times on line {line} of {displayPath}.",
                picked.Count == 0 ? "Pass startLine as one of those lines." : hints.SeveralOnLine);
        }

        if (matches.Count > 1)
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"The text occurs {matches.Count} times in {displayPath}, on lines {Lines(matches.Select(LineOf))}.",
                hints.Several);
        }

        return new TextSpan(matches[0].Index, matches[0].Length);
    }

    /// <summary>
    /// Refuses a span that is in a comment or inside a string literal, or that starts or ends inside an expression or a
    /// statement; whole expressions and whole statements pass, and Roslyn decides the rest.
    /// </summary>
    public static void EnsureExtractable(SyntaxNode root, TextSpan span, string displayPath)
    {
        ArgumentNullException.ThrowIfNull(root);
        var trivia = root.FindTrivia(span.Start, findInsideTrivia: true);
        if (IsComment(trivia) && trivia.Span.Contains(span))
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"The text is in a comment of {displayPath}, not in code.", "Pass code to extract.");
        }

        var first = root.FindToken(span.Start, findInsideTrivia: false);
        if (IsStringContent(first) && first.Span.Contains(span) && first.Span != span)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"The text is inside a string literal of {displayPath}.", "Pass a whole expression or whole statements.");
        }

        var node = root.FindNode(span, getInnermostNodeForTie: true);
        if (node.Span == span || node.FullSpan == span)
        {
            return;
        }

        if (IsExpression(node))
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"The text is part of the expression `{Excerpt(node.ToString())}` in {displayPath}, not a whole expression.",
                "Pass that whole expression, or whole statements.");
        }

        // Whole statements of one block start and end at statement boundaries.
        var startsStatement = StatementAt(root, span.Start) is { } s && s.SpanStart == span.Start;
        var endsStatement = StatementAt(root, span.End - 1) is { } e && e.Span.End == span.End;
        if (!startsStatement || !endsStatement)
        {
            var inside = !startsStatement ? StatementAt(root, span.Start) : StatementAt(root, span.End - 1);
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"The text {(startsStatement ? "ends" : "starts")} inside {(inside is null ? "a declaration" : $"the statement `{Excerpt(inside.ToString())}`")} of {displayPath}.",
                "Pass a whole expression, or whole statements of one block.");
        }
    }

    /// <summary>
    /// Why a span names no symbol, or null when it starts with a whole identifier: it is in a comment, a string or code
    /// this target framework leaves out, something else starts there, or it covers only a part of the identifier.
    /// </summary>
    public static string? NoIdentifierAt(SyntaxNode root, TextSpan span)
    {
        ArgumentNullException.ThrowIfNull(root);
        var position = span.Start;
        var token = root.FindToken(position, findInsideTrivia: false);
        if (!token.Span.Contains(position))
        {
            return IsComment(root.FindTrivia(position, findInsideTrivia: false))
                ? "is in a comment"
                : LeftOut;
        }

        if (IsStringContent(token))
        {
            return "is in a string";
        }

        if (token.RawKind is not ((int)CSharpKind.IdentifierToken or (int)VisualBasicKind.IdentifierToken))
        {
            return $"starts with `{Excerpt(token.Text)}`, which is not an identifier";
        }

        // `@value` and `[Class]` may be given without their escape.
        var start = token.SpanStart + (token.Text[0] is '@' or '[' && position > token.SpanStart ? 1 : 0);
        if (start != position)
        {
            return $"starts inside the identifier `{token.Text}`";
        }

        if (span.End < token.Span.End - (token.Text[0] == '[' ? 1 : 0))
        {
            return $"ends inside the identifier `{token.Text}`";
        }

        return token.Parent is CS.IdentifierNameSyntax { IsVar: true } ? "starts with `var`, which names no variable" : null;
    }

    /// <summary>The reason of <see cref="NoIdentifierAt"/> that another target framework may not have.</summary>
    public const string LeftOut = "is in a directive, or in code that a conditional directive (#if) leaves out";

    /// <summary>The text shortened for a message: its first line, up to 60 characters.</summary>
    public static string Excerpt(string text)
    {
        var line = (text ?? string.Empty).Trim().Split('\n')[0].TrimEnd('\r').Trim();
        return line.Length <= 60 ? line : string.Concat(line.AsSpan(0, 57), "...");
    }

    internal static string Pattern(string text, bool visualBasic)
    {
        var space = visualBasic ? @"(?:\s|(?<=[ \t])_(?=[ \t]*\r?\n))" : @"\s";
        var pattern = new StringBuilder();
        for (var i = 0; i < text.Length;)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                var j = i;
                while (j < text.Length && char.IsWhiteSpace(text[j]))
                {
                    j++;
                }

                pattern.Append(space).Append(IsWord(text[i - 1]) && IsWord(text[j]) ? "+" : "*");
                i = j;
                continue;
            }

            if (i > 0 && !char.IsWhiteSpace(text[i - 1]) && !(IsWord(text[i - 1]) && IsWord(text[i])))
            {
                pattern.Append(space).Append('*');
            }

            pattern.Append(Regex.Escape(text[i].ToString()));
            i++;
        }

        return pattern.ToString();
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static string Lines(IEnumerable<int> lines) => string.Join(", ", lines.Distinct().Select(l => l.ToString(CultureInfo.InvariantCulture)));

    // The line where the text's first line occurs, when it does: the likeliest place the caller meant.
    private static string Closest(SourceText source, string text)
    {
        var first = text.Split('\n')[0].Trim();
        var probe = first.Length > 24 ? first[..24] : first;
        if (probe.Length < 4)
        {
            return string.Empty;
        }

        var squeezed = Squeeze(probe);
        foreach (var line in source.Lines)
        {
            if (Squeeze(line.ToString()).Contains(squeezed, StringComparison.Ordinal))
            {
                return $" Its start, `{probe}`, is on line {(line.LineNumber + 1).ToString(CultureInfo.InvariantCulture)}.";
            }
        }

        return string.Empty;
    }

    private static string Squeeze(string text) => new([.. text.Where(c => !char.IsWhiteSpace(c))]);

    private static bool IsComment(SyntaxTrivia trivia) =>
        trivia.RawKind is (int)CSharpKind.SingleLineCommentTrivia or (int)CSharpKind.MultiLineCommentTrivia
            or (int)CSharpKind.SingleLineDocumentationCommentTrivia or (int)CSharpKind.MultiLineDocumentationCommentTrivia
        || (trivia.Language == LanguageNames.VisualBasic && trivia.RawKind is (int)VisualBasicKind.CommentTrivia or (int)VisualBasicKind.DocumentationCommentTrivia);

    private static bool IsStringContent(SyntaxToken token) =>
        token.Language == LanguageNames.VisualBasic
            ? token.RawKind is (int)VisualBasicKind.StringLiteralToken or (int)VisualBasicKind.InterpolatedStringTextToken
            : token.RawKind is (int)CSharpKind.StringLiteralToken or (int)CSharpKind.InterpolatedStringTextToken
                or (int)CSharpKind.SingleLineRawStringLiteralToken or (int)CSharpKind.MultiLineRawStringLiteralToken
                or (int)CSharpKind.Utf8StringLiteralToken;

    private static bool IsExpression(SyntaxNode node) => node is CS.ExpressionSyntax or VB.ExpressionSyntax;

    private static SyntaxNode? StatementAt(SyntaxNode root, int position) =>
        root.FindToken(position).Parent?.AncestorsAndSelf().FirstOrDefault(n => n is CS.StatementSyntax or VB.StatementSyntax or VB.ExecutableStatementSyntax);
}
