using System.Text;

namespace Farol.Engine.CodeActions;

/// <summary>Reads a text file's own encoding, so a change writes it back the same way.</summary>
public static class TextFiles
{
    /// <summary>The encoding by the byte order mark: a UTF-16 project file stays UTF-16, as its XML declaration says.</summary>
    public static Encoding EncodingOf(string path)
    {
        var bytes = new byte[3];
        int read;
        using (var stream = File.OpenRead(path))
        {
            read = stream.ReadAtLeast(bytes, 3, throwOnEndOfStream: false);
        }

        return bytes.AsSpan(0, read) switch
        {
            [0xFF, 0xFE, ..] => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            [0xFE, 0xFF, ..] => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            [0xEF, 0xBB, 0xBF] => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
    }
}
