using System.Xml;
using System.Xml.Linq;
using Farol.Core;

namespace Farol.Engine.Conversion;

/// <summary>Changes values of an XML file in its text, so everything else stays byte for byte.</summary>
internal sealed class XmlTextEdit
{
    private static readonly char[] LineEnds = ['\r', '\n'];
    private readonly SortedDictionary<int, (int Length, string Text)> _edits = [];
    private readonly List<int> _lines = [0];

    public XmlTextEdit(string path, string text)
    {
        Path = path;
        Text = text;
        try
        {
            Root = XDocument.Parse(text, LoadOptions.SetLineInfo).Root!;
        }
        catch (XmlException ex)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"{System.IO.Path.GetFileName(path)} is not valid XML (line {ex.LineNumber}, position {ex.LinePosition}).");
        }

        // The lines as XML counts them: \r\n, \n or \r alone.
        for (var at = text.IndexOfAny(LineEnds); at >= 0; at = text.IndexOfAny(LineEnds, at))
        {
            at += text[at] == '\r' && at + 1 < text.Length && text[at + 1] == '\n' ? 2 : 1;
            _lines.Add(at);
        }
    }

    public string Path { get; }

    public string Text { get; }

    public XElement Root { get; }

    public bool Changed => _edits.Count > 0;

    public string Result
    {
        get
        {
            var result = Text;
            foreach (var (start, (length, text)) in _edits.Reverse())
            {
                result = string.Concat(result.AsSpan(0, start), text, result.AsSpan(start + length));
            }

            try
            {
                _ = XDocument.Parse(result);
            }
            catch (XmlException ex)
            {
                throw new FarolException(ErrorCodes.Unexpected, $"The change would leave {System.IO.Path.GetFileName(Path)} invalid at line {ex.LineNumber}. Nothing was written.", "Change it by hand, then run dotnet_check.");
            }

            return result;
        }
    }

    /// <summary>Gives an attribute a value. The same value again is no change.</summary>
    public void Set(XAttribute attribute, string value)
    {
        if (attribute.Value == value)
        {
            return;
        }

        var quote = Text.IndexOfAny(['"', '\''], Offset(attribute));
        var end = Text.IndexOf(Text[quote], quote + 1);
        _edits[quote + 1] = (end - quote - 1, Escape(value).Replace(Text[quote].ToString(), Text[quote] == '"' ? "&quot;" : "&apos;", StringComparison.Ordinal));
    }

    /// <summary>Gives an element that holds only text a value; one with a comment or CDATA beside it is refused.</summary>
    public void Set(XElement element, string value)
    {
        if (element.Value.Trim() == value)
        {
            return;
        }

        if (element.Nodes().ToList() is not [XText { NodeType: XmlNodeType.Text } text])
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"{System.IO.Path.GetFileName(Path)} has more than text in <{element.Name.LocalName}> (line {((IXmlLineInfo)element).LineNumber}), so Farol does not change it. Nothing was written.",
                "Change it by hand, then run dotnet_check.");
        }

        var start = Offset(text);
        _edits[start] = (Text.IndexOf('<', start) - start, Escape(value));
    }

    private static string Escape(string value) => value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);

    private int Offset(IXmlLineInfo at) => _lines[at.LineNumber - 1] + at.LinePosition - 1;
}
