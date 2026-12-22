using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Farol.Engine.Legacy;

/// <summary>
/// The text of a settings file as a diff may show it: a diff carries the lines around a change, and those hold values
/// that Farol did not write and cannot tell from secrets. Lines stay where they are.
/// </summary>
internal static partial class ShownText
{
    private const string Mask = "***";

    /// <summary>A valid appsettings file with its string values, its comments and the numbers under a secret's name hidden.</summary>
    public static string OfJson(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
        var shown = new MemoryStream();
        var at = 0;
        var name = string.Empty;
        while (reader.Read())
        {
            string? hidden = null;
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    name = reader.GetString() ?? string.Empty;
                    break;
                case JsonTokenType.String when reader.ValueSpan.Length > 0:
                case JsonTokenType.Number when ConfigInspector.IsSecretName(name):
                    hidden = $"\"{Mask}\"";
                    break;
                case JsonTokenType.Comment:
                    var comment = Encoding.UTF8.GetString(bytes, (int)reader.TokenStartIndex, (int)(reader.BytesConsumed - reader.TokenStartIndex));
                    var end = comment.Length - comment.TrimEnd('\r', '\n').Length;
                    hidden = comment.StartsWith("//", StringComparison.Ordinal)
                        ? $"// {Mask}{comment[^end..]}"
                        : $"/* {Mask}{Lines(comment)} */";
                    break;
            }

            if (hidden is not null)
            {
                shown.Write(bytes, at, (int)reader.TokenStartIndex - at);
                shown.Write(Encoding.UTF8.GetBytes(hidden));
                at = (int)reader.BytesConsumed;
            }
        }

        shown.Write(bytes, at, bytes.Length - at);
        return Encoding.UTF8.GetString(shown.ToArray());
    }

    /// <summary>A config file with every value hidden but those of its assembly bindings.</summary>
    public static string OfConfig(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Hidden().Replace(text, m =>
            m.Groups["binding"].Success ? m.Value
            : m.Groups["comment"].Success ? $"<!-- {Mask}{Lines(m.Value)} -->"
            : m.Groups["value"].Success ? $"=\"{Mask}{Lines(m.Value)}\""
            : $"{Mask}{Lines(m.Value)}");
    }

    private static string Lines(string text) => string.Concat(LineBreak().Matches(text).Select(m => m.Value));

    [GeneratedRegex(@"(?<binding><assemblyBinding\b[^>]*(?<!/)>.*?</assemblyBinding\s*>)|(?<comment><!--.*?-->)|(?<data><!\[CDATA\[.*?\]\]>)|(?<value>=\s*(?:""[^""]+""|'[^']+'))|(?<=>)(?<text>[^<]*[^<\s][^<]*)(?=<)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"\r?\n", RegexOptions.CultureInvariant)]
    private static partial Regex LineBreak();
}
