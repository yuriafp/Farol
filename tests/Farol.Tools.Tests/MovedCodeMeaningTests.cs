using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>
/// Spec 006, AC-132 and AC-134: changes Roslyn writes, that compile, and that would do something else. Each was seen in
/// a review of slice 5; each must be refused, and the ordinary code next to them must not be.
/// </summary>
public sealed class MovedCodeMeaningTests
{
    private const string Path = "src/Modern.Core/Moves.cs";

    private const string Code = """
        using System.Diagnostics;
        using System.Runtime.CompilerServices;
        namespace Modern.Core;

        public struct Pt { public int X; }
        public abstract class Shape { public abstract int Area(); public virtual int Sides() => 0; }
        public record Money(int Cents);

        public partial class Moves : Shape
        {
            private int count, total, left = 3; private static int rate = 1; private Pt spot;
            private int Next() => ++count;

            private bool Big(int x) => x > 0 && x < 9;
            public bool AndBig(bool flag) => flag && Big(Next());
            public void LoopBig() { while (Big(Next())) { total++; } }
            private static int One(int x) => 1;
            public int CallOne() => One(Next());
            private static int Bump(int x) => ++x;
            public int CallBump() => Bump(total);
            private static int Put(Pt p) => p.X = 1;
            public int CallPut() { Put(spot); return spot.X; }
            private int Add(int x) => count++ + x;
            public int CallAdd() => Add(count);
            private static string Who([CallerMemberName] string c = "") => c;
            public string Log() => Who();
            private static string Relay() => Who();
            public string CallRelay() => Relay();
            private static string Label(int value) => nameof(value);
            public string CallLabel() => Label(total);
            private static string Digits(int c) => "" + c;
            public string CallDigits() => Digits('a');
            private static int Swap(int a, int b) => b - a;
            public int CallSwap() => Swap(Next(), Next());
            private static int Perhaps(bool b, int x) => b ? x : 0;
            public int CallPerhaps(bool b) => Perhaps(b, Next());

            public override int Area() => 4;
            private partial int Part();
            private partial int Part() => 5;
            public int CallPart() => Part() + Area();
            [Conditional("TRACE")] private static void Trace(string s) => Debug.WriteLine(s);
            public void CallTrace() => Trace("x");
            private static extern int Native();
            public int CallNative() => Native();

            private static int Len(IReadOnlyList<int> xs) => xs.Count;
            public int CallLen(List<int> list) => Len(list);
            private static string? Text(object o) => o.ToString();
            public string? CallText(Money money) => Text(money);
        #pragma warning disable CS0168
            private static int Lonely(int n) => n + 1;
        #pragma warning restore CS0168
            public int CallLonely() => Lonely(2);
            [Obsolete]
            int Bare(int x) => x + 2;
            [Obsolete] public int CallBare() => Bare(3) + Bare(4);

            public void Drain() { while (left > 0) left--; }
            public void DrainQueue(Queue<int> q) { while (q.Count > 1) q.Dequeue(); }
            public void DrainByCall() { while (total > 2) Lower(); }
            private void Lower() => total -= 1;
            public int Stale() { var a = left * 2; left++; return a + (left * 2); }
            public int Built(System.Text.StringBuilder sb) { var a = sb.Length + 100; sb.Append('x'); return a + (sb.Length + 100); }
            public int Struck(Pt p) { var a = p.X + 10; p.X = 5; return a + (p.X + 10); }
            public int Setter { get { return 1; } set { var a = value - 7; value++; total = a + (value - 7); } }
            public bool Guarded(string? s) => s != null && s.Length > 6;
            public int ElseIf(string? s) { if (s == null) { return 0; } else if (s.Length > 11) { return 1; } return 2; }
            public int Two(int n) { return Next() * n + Next() * n; }

            public int Twice(int n) => n * 5;
            public int CallTwice() => Twice(Next());
            public static int Fresh() { rate = 5; return rate * 2; }
            public void Each(List<int> l) => l.ForEach(x => Console.WriteLine(x * 23));
            public int Early(string? s) { if (s is null) return 0; return s.Length + 40; }
            public int Size(IReadOnlyList<int> xs) => xs.Count + 1;
            public int CallSize(List<int> list) => Size(list);
            public int Same(int k) { var a = k + 31; return a + (k + 31) * (k + 31); }
            public int Lines(string text) { foreach (var part in text.Split(',')) { total += part.Length * 2; } return total; }
        }

        public class Entry([CallerMemberName] string who = "") { public string Who => who; }

        public class Order2(System.Random rng, List<string> log)
        {
            private int n; private readonly List<int> items = [];
            private int Next() => ++n;
            private int Peek() => items.Count;
            private static int Twice2(int a, int b) => b + b + a;
            public int CallTwice2() => Twice2(Next(), Next());
            private int Plus(int x) => n + x;
            public int CallPlus() => Plus(Next());
            private static int Rev(int a, int b) => b - a;
            public int CallRev(int i) => Rev(i, i++);
            private static int Sq(int x) => x * x;
            public int CallSq() { return n++ + Sq(Math.Abs(n)); }
            private static int Zero(in int x) => 1;
            public int CallZero() => Zero(Next());
            private static List<Guid> Both(Guid id, List<int> xs) => xs.Select(_ => id).ToList();
            public List<Guid> CallBoth() => Both(Guid.NewGuid(), items);
            private static Entry Make() => new Entry();
            public Entry CallMake() => Make();
            private static int Sum2(int a, int b) => (a + b);
            public int CallSum2() => Sum2(1, 2);
            private static string Sure(string? s) => s!;
            public string CallSure() => Sure("k");
            private static string Tuple((int, int) t) => t.ToString();
            public string CallTuple((int, int) u) => Tuple(u);
            private static int First(int a, int b) => a - b;
            public int CallFirst() => First(Next(), Peek());

            public bool Ids() { var first = Guid.NewGuid(); var second = Guid.NewGuid(); return first == second; }
            public int Counts() { var a = items.Count() + 100; items.Add(2); return a + (items.Count() + 100); }
            public int Inner(int i) { var a = i * 13; Inc(); return a + (i * 13); void Inc() => i++; }
            public int Shown() => n + Next() * 3;
            public int Bumped(int k) => Rev(k, ++k);
            public int Dice() { return rng.Next(10) - rng.Next(10); }
            public decimal Safe(decimal amount) => amount > 0 ? amount / 2 : 0;
            public decimal Rounded(bool round, decimal price) => round ? Math.Round(price * 1.2m, 2) : price;
            public void Note(string text) { log.Add(text.Trim()); log.Add("done"); }
            public int Known() { return Peek() * 7 + Next(); }
        }

        public class Seen
        {
            public static int Issued; private int _done, _pos; private bool _dirty; private string _name = ""; private List<int>? _lazy;
            private readonly int[] _scores = [1]; private readonly List<int> _items = []; private readonly System.IO.StringWriter _out = new();
            public Seen() { Issued++; }
            private int Total => _done * 10;
            public string Name { get => _name; set { _name = value; _dirty = true; } }
            public string Label { get; set; } = "";
            private List<int> Lazy => _lazy ??= [];
            private int Next() => ++_done;
            private int Look() => _pos * 3;
            private int Advance() => _pos++;
            private static void Clear(int[] v) { v[0] = 0; }
            private void Save() { var items = new List<int>(); items.Add(1); }
            private int Logged(int n) { _out.WriteLine(n); return n; }

            private int Sum(int x) => Total + x;
            public int CallSum() => Sum(Next());
            private int Bump(int x) => _done++ + x;
            public int CallBump() => Bump(Total);
            private static string Show(string s) => s;
            private string Tag(string s) => Show(s);
            public string CallTag() => Tag(Label);

            public int Totals() { var a = Total + 1; _done++; return a + (Total + 1); }
            public int Dirty() { var a = 1 + (_dirty ? 1 : 2); Name = "x"; return a + (_dirty ? 1 : 2); }
            public int Order() { return Advance() + Look(); }
            public int Scores() { var a = 1 + _scores[0] * 2; Clear(_scores); return a + _scores[0] * 2; }
            public int Tickets() { var a = 1 + (Issued + 0); _ = new Seen(); return a + (Issued + 0); }
            public int Kept() { var items = _items; var a = 1 + items.Count * 2; Save(); return a + items.Count * 2; }
            public int Lazily() { return (Lazy.Count + 6) * (Lazy.Count + 6); }
            public string Fields(string csv) { return csv.Split(',')[0] + csv.Split(',')[1]; }
            public int Logs() { return Logged(0) + Logged(1); }
        }

        public interface IGauge { int Read(int n) => n * 7; }
        public class Gauge : IGauge { public int Read(int n) => 0; }

        public class Scaled(int factor)
        {
            private int By(int n) => factor * n;
            public int Hidden(int factor) => By(factor);
            public int Plain(int n) => By(n);
            public int Raised(int n) => n + factor;
            public int CallRaised(int factor) => Raised(factor);
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<string>> ProblemsAsync(McpHarness harness, string tool, IEnumerable<(Dictionary<string, object?> Arguments, string? Refusal, string? Diff)> cases)
    {
        // Every case is tried, so one run shows all that is wrong.
        var problems = new List<string>();
        foreach (var (arguments, refusal, diff) in cases)
        {
            var (isError, text) = await harness.CallAsync(tool, arguments, Ct);
            if (isError != refusal is not null || !text.Contains(refusal ?? diff!, StringComparison.Ordinal))
            {
                problems.Add($"{string.Join(", ", arguments.Values)}: expected {(refusal is null ? "a diff" : "a refusal")} with '{refusal ?? diff}', got\n{text}\n");
            }
        }

        return problems;
    }

    private static async Task<(FixtureCopy Copy, McpHarness Harness)> LoadAsync()
    {
        var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Moves.cs"), Code, Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        return (copy, harness);
    }

    [Fact]
    public async Task AC132_an_inline_that_would_run_other_code_or_run_it_at_another_time_is_refused()
    {
        var (copy, harness) = await LoadAsync();
        using var _ = copy;
        await using var __ = harness;
        static (Dictionary<string, object?>, string?, string?) Refused(string method, string reason, string? callSite = null) =>
            (new() { ["symbol"] = $"Moves.{method}", ["callSite"] = callSite is null ? null : $"{Path}:{callSite}" }, reason, null);
        static (Dictionary<string, object?>, string?, string?) Done(string method, string diff, string? callSite = null) =>
            (new() { ["symbol"] = $"Moves.{method}", ["callSite"] = callSite is null ? null : $"{Path}:{callSite}" }, null, diff);

        static (Dictionary<string, object?>, string?, string?) In(string method, string reason, string? callSite = null) =>
            (new() { ["symbol"] = $"Order2.{method}", ["callSite"] = callSite is null ? null : $"{Path}:{callSite}" }, reason, null);
        static (Dictionary<string, object?>, string?, string?) Out(string method, string diff) => (new() { ["symbol"] = $"Order2.{method}" }, null, diff);

        var problems = await ProblemsAsync(harness, "dotnet_inline_method", [
            Refused("Big", "uses it more than once", "Big(Next());\n    public void"),
            Refused("Big", "uses it more than once", "Big(Next())) {"),
            Refused("One", "never uses it"),
            Refused("Bump", "changes its parameter x"),
            Refused("Put", "changes its parameter p"),
            Refused("Add", "changes something the argument `count`"),
            Refused("Who", "is told its caller", "Who();\n    private"),
            Refused("Relay", "is told its caller"),
            Refused("Label", "takes the name of its parameter"),
            Refused("Digits", "converted from Char to Int32"),
            Refused("Swap", "in the other order"),
            Refused("Perhaps", "only sometimes"),
            Refused("Area", "overrides"),
            Refused("Part", "is partial"),
            Refused("Trace", "[Conditional]"),
            Refused("Native", "is extern"),
            (new() { ["symbol"] = "Shape.Area" }, "is abstract", null),
            In("Twice2", "in the other order"),
            In("Plus", "changes `n`"),
            In("Rev", "in the other order", "Rev(i, i++)"),
            In("Sq", "changes something an argument reads before the call"),
            In("Zero", "never uses it"),
            In("Both", "a new value each time"),
            (new() { ["symbol"] = "Seen.Sum" }, "changes `Total`", null),
            (new() { ["symbol"] = "Seen.Bump" }, "changes something the argument `Total`", null),
            (new() { ["symbol"] = "Seen.Tag" }, null, "=> Show(Label);"),
            In("Make", "is told its caller"),
            Out("Sum2", "CallSum2() => (1 + 2);"),
            Out("Sure", "CallSure() => \"k\""),
            Out("Tuple", "u.ToString();"),
            Out("First", "CallFirst() => Next() - Peek();"),
            (new() { ["symbol"] = "Scaled.By", ["callSite"] = $"{Path}:By(factor)" }, "mean something else", null),
            (new() { ["symbol"] = "Scaled.By", ["callSite"] = $"{Path}:By(n);" }, null, "Plain(int n) => factor * n;"),

            Done("Len", "CallLen(List<int> list) => list.Count;"),
            Done("Text", "money.ToString();"),
            Done("Lonely", "CallLonely() => 2 + 1;"),
            Done("Bare", "=> 3 + 2 + Bare(4);", "Bare(3)"),
        ]);
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        // AC-68, here because no method of the legacy fixture is one Roslyn inlines.
        var listed = (await harness.Client.ListToolsAsync(cancellationToken: Ct)).Single(t => t.Name == "dotnet_inline_method");
        var result = await harness.Client.CallToolAsync("dotnet_inline_method", new Dictionary<string, object?> { ["symbol"] = "Moves.Lonely" }, cancellationToken: Ct);
        Assert.NotNull(result.StructuredContent);
        Assert.Empty(SchemaCheck.Validate(listed.ProtocolTool.OutputSchema!.Value, result.StructuredContent!.Value));

        // Neither side of a #pragma goes with the method, and a kept method is not touched.
        var (_, lonely) = await harness.CallAsync("dotnet_inline_method", new() { ["symbol"] = "Moves.Lonely" }, Ct);
        Assert.DoesNotContain("-#pragma", lonely, StringComparison.Ordinal);
        var (_, bare) = await harness.CallAsync("dotnet_inline_method", new() { ["symbol"] = "Moves.Bare", ["callSite"] = $"{Path}:Bare(3)" }, Ct);
        Assert.DoesNotContain("int Bare(int x)\n+", bare.Replace("\r", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("+int Bare", bare, StringComparison.Ordinal);
        Assert.DoesNotContain("-    int Bare", bare, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC134_an_introduction_that_would_keep_an_old_value_or_run_what_did_not_run_is_refused()
    {
        var (copy, harness) = await LoadAsync();
        using var _ = copy;
        await using var __ = harness;
        static Dictionary<string, object?> Of(string kind, string text, bool all = false, bool overload = false, int? line = null) =>
            new() { ["kind"] = kind, ["path"] = Path, ["text"] = text, ["name"] = "taken", ["allOccurrences"] = all, ["overload"] = overload, ["startLine"] = line };
        static int Line(string text) => Code[..Code.IndexOf(text, StringComparison.Ordinal)].Count(c => c == '\n') + 1;

        var problems = await ProblemsAsync(harness, "dotnet_introduce", [
            (Of("variable", "left > 0"), "changes before the value is used", null),
            (Of("variable", "q.Count > 1"), "changes before the value is used", null),
            (Of("variable", "total > 2"), "(`Lower()`)", null),
            (Of("variable", "left * 2", all: true), "changes before the value is used", null),
            (Of("variable", "sb.Length + 100", all: true), "changes before the value is used", null),
            (Of("variable", "p.X + 10", all: true), "changes before the value is used", null),
            (Of("variable", "value - 7", all: true), "changes before the value is used", null),
            (Of("variable", "s.Length > 6"), "only when the code before it lets it", null),
            (Of("variable", "s.Length > 11"), "only when the code before it lets it", null),

            (Of("parameter", "n * 5"), "it would run twice", null),
            (Of("parameter", "rate * 2", overload: true), "changes before the value is used", null),
            (Of("parameter", "x * 23"), "uses x, which exists only inside", null),
            (Of("parameter", "s.Length + 40"), "only when the code before it lets it", null),
            (Of("parameter", "n * 7"), "is an interface member", null),
            (Of("parameter", "n + factor"), "would mean something else", null),

            // Every occurrence is wanted, so it does not matter that several are on one line.
            (Of("variable", "k + 31", all: true), null, "return a + taken * taken;"),
            (Of("variable", "part.Length * 2"), null, "int taken = part.Length * 2;"),
            (Of("parameter", "xs.Count + 1"), null, "Size(list, list.Count + 1)"),
            (Of("variable", "Next() * n", all: true, line: Line("public int Two")), "changes something each time it runs", null),

            (Of("variable", "Guid.NewGuid()", all: true, line: Line("public bool Ids")), "another value each time", null),
            (Of("variable", "items.Count() + 100", all: true), "changes before the value is used", null),
            (Of("variable", "i * 13", all: true), "changes before the value is used", null),
            (Of("variable", "Next() * 3"), "which is read before it", null),
            (Of("variable", "++k"), "which is read before it", null),
            (Of("variable", "rng.Next(10)", all: true), "another value each time", null),

            // What accessors, constructors and called methods read and write, and not their locals.
            (Of("variable", "Total + 1", all: true), "(`_done++`)", null),
            (Of("variable", "_dirty ? 1 : 2", all: true), "changes before the value is used", null),
            (Of("variable", "Look()", line: Line("public int Order()")), "(`Advance()`)", null),
            (Of("variable", "_scores[0] * 2", all: true), "(`Clear(_scores)`)", null),
            (Of("variable", "Issued + 0", all: true), "(`new Seen()`)", null),
            (Of("variable", "items.Count * 2", all: true, line: Line("public int Kept")), null, "return a + taken;"),
            (Of("variable", "Lazy.Count + 6", all: true), null, "int taken = Lazy.Count + 6;"),
            (Of("variable", "csv.Split(',')", all: true), null, "2 separate copies; taken is one, shared"),
            (Of("variable", "Logged(1)"), null, "taken"),
            (Of("variable", "amount / 2"), null, "taken"),
            (Of("variable", "Math.Round(price * 1.2m, 2)"), null, "taken"),
            (Of("variable", "text.Trim()"), null, "log.Add(taken);"),
            (Of("variable", "Peek() * 7"), null, "int taken = Peek() * 7;"),
        ]);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
