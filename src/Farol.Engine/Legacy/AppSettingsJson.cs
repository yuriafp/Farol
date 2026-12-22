using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Farol.Core;

namespace Farol.Engine.Legacy;

/// <summary>A configuration key as IConfiguration names it ("Reports:PageSize"), with the text to write.</summary>
public sealed record AppSettingsValue(string Key, string Value);

/// <summary>An appsettings file with the missing keys added, and the keys it already set, which keep their value.</summary>
public sealed record AppSettingsMerge(string Text, IReadOnlyList<string> Kept, IReadOnlyList<string> Conflicts);

/// <summary>
/// Adds keys to an appsettings file by editing its text, so its comments, order and layout stay. Keys compare without
/// case, as IConfiguration reads them; a key with ':' goes into the section it names.
/// </summary>
public static class AppSettingsJson
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static AppSettingsMerge Merge(string? existing, IReadOnlyList<AppSettingsValue> values, string fileName, string lineBreak)
    {
        ArgumentNullException.ThrowIfNull(values);
        var empty = string.IsNullOrWhiteSpace(existing);
        var bytes = Encoding.UTF8.GetBytes(empty ? "{}" + lineBreak : existing!);
        var file = Read(bytes, fileName);
        var newLine = empty ? lineBreak : existing!.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        // The last one wins, as in a config file.
        var wanted = new List<AppSettingsValue>();
        foreach (var value in values)
        {
            wanted.RemoveAll(w => Same(w.Key, value.Key));
            wanted.Add(value);
        }

        var kept = new List<string>();
        var conflicts = new List<string>();
        var missing = new List<AppSettingsValue>();
        foreach (var value in wanted)
        {
            if (file.Leaves.TryGetValue(value.Key, out var now))
            {
                if (now != value.Value)
                {
                    kept.Add(value.Key);
                }
            }
            else if (file.Objects.ContainsKey(value.Key) || file.Arrays.Contains(value.Key))
            {
                conflicts.Add(value.Key);
            }
            else
            {
                missing.Add(value);
            }
        }

        var additions = new Dictionary<JsonSpan, Section>();
        foreach (var value in missing)
        {
            var (into, path) = Place(value.Key, file, missing);
            if (!additions.TryGetValue(into, out var section))
            {
                additions[into] = section = new Section();
            }

            section.Add(path, value.Value);
        }

        var edits = additions.SelectMany(a => a.Key.Insert(bytes, a.Value, file.Unit, newLine)).OrderByDescending(e => e.Position).ToList();
        var result = bytes.ToList();
        foreach (var (position, text) in edits)
        {
            result.InsertRange(position, Encoding.UTF8.GetBytes(text));
        }

        return new AppSettingsMerge(missing.Count == 0 && !empty ? existing! : Encoding.UTF8.GetString([.. result]), kept, conflicts);
    }

    // The deepest section the file has for the key; the whole key at the top when part of it is a value, which cannot
    // hold others ("A" and "A:B" are both valid keys, and JSON writes them side by side).
    private static (JsonSpan Into, string[] Path) Place(string key, Parsed file, List<AppSettingsValue> missing)
    {
        var root = file.Objects[string.Empty];
        var parts = key.Split(':');
        if (parts.Any(p => p.Length == 0))
        {
            return (root, [key]);
        }

        for (var length = parts.Length - 1; length > 0; length--)
        {
            var prefix = string.Join(':', parts.Take(length));
            if (file.Leaves.ContainsKey(prefix) || file.Arrays.Contains(prefix) || missing.Exists(m => Same(m.Key, prefix)))
            {
                return (root, [key]);
            }

            if (file.Objects.TryGetValue(prefix, out var section))
            {
                return (section, parts[length..]);
            }
        }

        return (root, parts);
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private static Parsed Read(byte[] bytes, string fileName)
    {
        var file = new Parsed();
        var stack = new Stack<(JsonSpan? Object, string Path, int[] Index)>();
        var name = string.Empty;
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    name = reader.GetString()!;
                    var owner = stack.Peek().Object!;
                    owner.FirstName = owner.FirstName < 0 ? (int)reader.TokenStartIndex : owner.FirstName;
                    continue;
                }

                if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                {
                    var (ended, _, _) = stack.Pop();
                    if (ended is not null)
                    {
                        ended.Close = (int)reader.TokenStartIndex;
                    }

                    if (stack.TryPeek(out var outer) && outer.Object is not null)
                    {
                        outer.Object.LastValueEnd = (int)reader.BytesConsumed;
                    }

                    continue;
                }

                var path = string.Empty;
                if (stack.TryPeek(out var parent))
                {
                    var step = parent.Object is null ? (parent.Index[0]++).ToString(System.Globalization.CultureInfo.InvariantCulture) : name;
                    path = parent.Path.Length == 0 ? step : $"{parent.Path}:{step}";
                }

                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        var span = new JsonSpan { Open = (int)reader.TokenStartIndex };
                        file.Objects.TryAdd(path, span);
                        stack.Push((span, path, [0]));
                        break;
                    case JsonTokenType.StartArray:
                        file.Arrays.Add(path);
                        stack.Push((null, path, [0]));
                        break;
                    default:
                        file.Leaves[path] = reader.TokenType switch
                        {
                            JsonTokenType.String => reader.GetString()!,
                            JsonTokenType.Null => string.Empty,
                            _ => Encoding.UTF8.GetString(reader.ValueSpan),
                        };
                        if (parent.Object is not null)
                        {
                            parent.Object.LastValueEnd = (int)reader.BytesConsumed;
                        }

                        break;
                }
            }
        }
        catch (JsonException ex)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"{fileName} is not valid JSON: {ex.Message} Nothing was written.", "Fix the file, then call again.");
        }

        if (!file.Objects.TryGetValue(string.Empty, out var root))
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"{fileName} does not hold a JSON object. Nothing was written.", "Fix the file, then call again.");
        }

        file.Unit = root.FirstName >= 0 && IndentAt(bytes, root.FirstName) is { Length: > 0 } unit ? unit : "  ";
        return file;
    }

    // The whitespace the line starts with.
    private static string IndentAt(byte[] bytes, int position)
    {
        var start = position;
        while (start > 0 && bytes[start - 1] != (byte)'\n')
        {
            start--;
        }

        var end = start;
        while (end < bytes.Length && bytes[end] is (byte)' ' or (byte)'\t')
        {
            end++;
        }

        return Encoding.UTF8.GetString(bytes, start, end - start);
    }

    private sealed class Parsed
    {
        public Dictionary<string, JsonSpan> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Leaves { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Arrays { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Unit { get; set; } = "  ";
    }

    /// <summary>Keys to add to one object: values, and sections of their own.</summary>
    private sealed class Section
    {
        private readonly List<(string Name, string? Value, Section? Child)> _items = [];

        public void Add(string[] path, string value)
        {
            if (path.Length == 1)
            {
                _items.Add((path[0], value, null));
                return;
            }

            var child = _items.Find(i => i.Child is not null && Same(i.Name, path[0])).Child;
            if (child is null)
            {
                child = new Section();
                _items.Add((path[0], null, child));
            }

            child.Add(path[1..], value);
        }

        public string Write(string indent, string unit, string newLine) =>
            string.Join("," + newLine, _items.Select(i => $"{indent}{Quote(i.Name)}: {(i.Child is null ? Quote(i.Value!) : $"{{{newLine}{i.Child.Write(indent + unit, unit, newLine)}{newLine}{indent}}}")}"));

        private static string Quote(string text) => JsonSerializer.Serialize(text, Options);
    }

    /// <summary>Where an object of the file is, in bytes.</summary>
    private sealed class JsonSpan
    {
        public int Open { get; init; }

        public int Close { get; set; }

        public int FirstName { get; set; } = -1;

        public int LastValueEnd { get; set; } = -1;

        public IEnumerable<(int Position, string Text)> Insert(byte[] bytes, Section section, string unit, string newLine)
        {
            var outer = IndentAt(bytes, Open);
            var (end, comma) = Tail(bytes);
            var indent = FirstName >= 0 && bytes.AsSpan(Open, FirstName - Open).Contains((byte)'\n') ? IndentAt(bytes, FirstName) : outer + unit;
            var body = newLine + section.Write(indent, unit, newLine);
            if (!bytes.AsSpan(end, Close - end).Contains((byte)'\n'))
            {
                body += newLine + outer;
            }

            if (LastValueEnd < 0 || comma)
            {
                return [(end, body)];
            }

            return end == LastValueEnd ? [(end, "," + body)] : [(LastValueEnd, ","), (end, body)];
        }

        // Where the object's content ends, comments after its last value included, and whether that value has a comma.
        private (int End, bool Comma) Tail(byte[] bytes)
        {
            var at = LastValueEnd < 0 ? Open + 1 : LastValueEnd;
            var end = at;
            var comma = false;
            while (at < Close)
            {
                if (bytes[at] == (byte)'/' && bytes[at + 1] == (byte)'/')
                {
                    while (at < Close && bytes[at] is not ((byte)'\n' or (byte)'\r'))
                    {
                        at++;
                    }

                    end = at;
                }
                else if (bytes[at] == (byte)'/')
                {
                    at = at + 2 + bytes.AsSpan(at + 2).IndexOf("*/"u8) + 2;
                    end = at;
                }
                else
                {
                    if (bytes[at] == (byte)',')
                    {
                        comma = true;
                        end = at + 1;
                    }

                    at++;
                }
            }

            return (end, comma);
        }
    }
}
