using Farol.Engine.Navigation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Farol.Engine.Refactoring;

/// <summary>How a use of a value sits after the point the value is now computed at.</summary>
[Flags]
internal enum Crossing
{
    None = 0,

    /// <summary>The use may not be reached.</summary>
    Conditional = 1,

    /// <summary>The use may be reached many times.</summary>
    Repeated = 2,

    /// <summary>The use runs later, in a lambda or a local function.</summary>
    Deferred = 4,
}

/// <summary>Whether running some code changes what other code reads.</summary>
internal enum Effect
{
    None = 0,

    /// <summary>It runs code Farol cannot see, and the other reads something such code could change.</summary>
    Maybe = 1,
    Certain = 2,
}

/// <summary>
/// What an expression reads, writes and runs, to decide whether it can be computed at another point than where it was
/// written (spec 006, slice 5). It reads the bodies of the methods, accessors and constructors the expression runs,
/// a few levels down. Aliases are not followed, and a call into code it cannot see is said rather than refused.
/// </summary>
internal sealed class MovedCode
{
    private const int MaxDepth = 4;

    private readonly HashSet<string> _names;
    private readonly HashSet<string> _roots;
    private readonly HashSet<string> _writtenNames = new(StringComparer.Ordinal);
    private readonly Trace _own = new();
    private readonly Dictionary<ISymbol, Trace> _traces = new(SymbolEqualityComparer.Default);

    public MovedCode(IOperation expression)
    {
        var all = expression.DescendantsAndSelf().ToList();
        _names = [.. all.Select(Name).OfType<string>()];
        foreach (var operation in all)
        {
            _own.Add(ReadBy(operation));
            foreach (var target in Targets(operation))
            {
                Record(target, _writtenNames, _own);
            }
        }

        // A call on the same object can change what another call on it answers.
        _roots = [.. _own.Looks, .. all.Where(IsImpure).Select(Root).OfType<string>()];
        Assigns = all.Any(o => o is IAssignmentOperation or IIncrementOrDecrementOperation);
        ChangesState = Assigns || _own.Changes;
        IsImpureCode = ChangesState || all.Any(IsImpure);
        ReadsState = _own.Reads.Count > 0 || _own.Looks.Count > 0 || all.Any(IsImpure);
        IsFresh = all.Any(IsFreshEachTime);
        IsCopy = all.Any(IsCopyEachTime);
        CanFail = all.Any(Fails);
        IsConstant = expression.ConstantValue.HasValue;
        IsCondition = expression.Type?.SpecialType == SpecialType.System_Boolean;
    }

    /// <summary>
    /// What some code reads and writes. A member is known by its key; an object whose inside is read or changed, by
    /// the variable or member that holds it.
    /// </summary>
    private sealed class Trace
    {
        public HashSet<string> Reads { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Writes { get; } = new(StringComparer.Ordinal);

        /// <summary>The holders of objects whose inside is read: <c>items</c> of <c>items.Count</c>.</summary>
        public HashSet<string> Looks { get; } = new(StringComparer.Ordinal);

        /// <summary>The holders of objects whose inside is, or may well be, changed: <c>items</c> of <c>items.Add(1)</c>.</summary>
        public HashSet<string> Mutates { get; } = new(StringComparer.Ordinal);

        public bool Changes { get; set; }

        public bool Unknown { get; set; }

        public void Add(Trace other)
        {
            Reads.UnionWith(other.Reads);
            Writes.UnionWith(other.Writes);
            Looks.UnionWith(other.Looks);
            Mutates.UnionWith(other.Mutates);
            Changes |= other.Changes;
            Unknown |= other.Unknown;
        }

        public bool Disturbs(Trace other) => Writes.Overlaps(other.Reads) || Writes.Overlaps(other.Looks) || Mutates.Overlaps(other.Looks);
    }

    /// <summary>It reads something other code can change: a field, a property, a collection, or what a call returns.</summary>
    public bool ReadsState { get; }

    public bool Assigns { get; }

    /// <summary>Running it can change something: it assigns, awaits, or calls code that is not known to be pure.</summary>
    public bool IsImpureCode { get; }

    /// <summary>Running it changes something for certain, so running it once is not running it twice.</summary>
    public bool ChangesState { get; }

    /// <summary>Each run gives another value: a new object, a new Guid, the time.</summary>
    public bool IsFresh { get; }

    /// <summary>Each run gives an equal copy, which matters only to code that then changes it.</summary>
    public bool IsCopy { get; }

    /// <summary>It can throw: it goes through a reference, an element, a cast, a division or a call.</summary>
    public bool CanFail { get; }

    public bool IsConstant { get; }

    public bool IsCondition { get; }

    /// <summary>The operation of an expression; C# gives none to parentheses, <c>!</c> and <c>checked</c>, but to what they hold.</summary>
    public static IOperation? OperationOf(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken)
    {
        while (model.GetOperation(node, cancellationToken) is null)
        {
            switch (node)
            {
                case CS.ParenthesizedExpressionSyntax held: node = held.Expression; break;
                case CS.CheckedExpressionSyntax held: node = held.Expression; break;
                case CS.PostfixUnaryExpressionSyntax held: node = held.Operand; break;
                default: return null;
            }
        }

        return model.GetOperation(node, cancellationToken);
    }

    /// <summary>What running this expression does to what another one reads.</summary>
    public Effect On(MovedCode other) =>
        _writtenNames.Overlaps(other._names) || _writtenNames.Overlaps(other._own.Looks) || _own.Disturbs(other._own) ? Effect.Certain
        : _own.Unknown && other.ReadsState ? Effect.Maybe
        : Effect.None;

    /// <summary>What running this expression does to what one operation of other code reads itself, its operands aside.</summary>
    public Effect On(IOperation operation)
    {
        var read = ReadBy(operation);
        return (Name(operation) is { } name && _writtenNames.Contains(name)) || _own.Disturbs(read) ? Effect.Certain
            : _own.Unknown && (read.Reads.Count > 0 || read.Looks.Count > 0) ? Effect.Maybe
            : Effect.None;
    }

    /// <summary>What one operation of other code, its operands aside, does to what this expression reads.</summary>
    private Effect Of(IOperation operation, bool captured)
    {
        if (Targets(operation).Any(Touches))
        {
            return Effect.Certain;
        }

        if (!ReadsState && !captured)
        {
            return Effect.None;
        }

        if (IsImpure(operation) && (captured || (Root(operation) is { } root && _roots.Contains(root))))
        {
            return Effect.Certain;
        }

        var ran = RunBy(operation, MaxDepth);
        return ran.Disturbs(_own) ? Effect.Certain : ran.Unknown ? Effect.Maybe : Effect.None;
    }

    /// <summary>
    /// The code, between <paramref name="takenAt"/> and a use, that changes something the expression reads; and the
    /// first call there that might.
    /// </summary>
    public (IOperation? Write, IOperation? Maybe) ChangedBefore(IOperation body, int takenAt, IReadOnlyList<TextSpan> uses)
    {
        var all = body.DescendantsAndSelf().ToList();

        // A local function or a lambda that writes a variable the expression reads writes it whenever it is called.
        var captured = all.Any(o => Targets(o).Any(t => Name(t) is { } name && _names.Contains(name))
            && o.Syntax.Ancestors().Any(a => IsLambda(a) && !a.Span.Contains(takenAt)));
        IOperation? maybe = null;
        foreach (var operation in all.Where(o => o.Syntax.SpanStart >= takenAt))
        {
            var effect = Of(operation, captured);
            if (effect == Effect.None || (effect == Effect.Maybe && maybe is not null) || !uses.Any(u => Precedes(operation, u, takenAt)))
            {
                continue;
            }

            if (effect == Effect.Certain)
            {
                return (operation, null);
            }

            maybe = operation;
        }

        return (null, maybe);
    }

    /// <summary>What one operation reads, its operands aside, with all that the code it runs does.</summary>
    private Trace ReadBy(IOperation operation)
    {
        var trace = new Trace();
        trace.Add(RunBy(operation, MaxDepth));
        Look(operation, trace);
        return trace;
    }

    private static void Look(IOperation operation, Trace trace)
    {
        if (operation.Parent is ISimpleAssignmentOperation assignment && assignment.Target == operation)
        {
            return;
        }

        if (Member(operation) is { } member)
        {
            trace.Reads.Add(member);
        }

        trace.Looks.UnionWith(LooksInto(operation).Select(Root).OfType<string>());
    }

    /// <summary>
    /// What the code an operation runs does: a method, an accessor or a constructor, read in this project's source.
    /// <see cref="Trace.Unknown"/> when it also runs a method that is elsewhere, or that a derived type can replace.
    /// </summary>
    private Trace RunBy(IOperation operation, int depth)
    {
        var trace = new Trace();
        switch (operation)
        {
            case IInvocationOperation invocation when IsImpure(invocation):
                trace.Add(Resolved(TraceOf(invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod, invocation, depth), invocation));
                break;

            case IPropertyReferenceOperation property:
                var isTarget = property.Parent is { } parent && Targets(parent).Contains(property);
                if (property.Property.SetMethod is { } setter && isTarget)
                {
                    trace.Add(Resolved(TraceOf(setter, property, depth), property));
                }

                if (property.Property.GetMethod is { } getter && !(isTarget && property.Parent is ISimpleAssignmentOperation))
                {
                    // A getter is taken to change only what it is seen to assign.
                    var got = Resolved(TraceOf(getter, property, depth), property);
                    trace.Reads.UnionWith(got.Reads);
                    trace.Looks.UnionWith(got.Looks);
                    trace.Writes.UnionWith(got.Writes);
                    trace.Changes |= got.Writes.Count > 0;
                }

                break;

            case IObjectCreationOperation { Constructor: { } constructor } creation:
                var built = Resolved(TraceOf(constructor, creation, depth), creation);

                // Filling the new object changes nothing that was there before it.
                for (var type = constructor.ContainingType; type is not null; type = type.BaseType)
                {
                    foreach (var own in type.GetMembers().Where(m => !m.IsStatic && m is IFieldSymbol or IPropertySymbol).Select(RefactoringGuards.Key))
                    {
                        built.Writes.Remove(own);
                        built.Mutates.Remove(own);
                        built.Reads.Remove(own);
                        built.Looks.Remove(own);
                    }
                }

                built.Changes = built.Writes.Count > 0;
                trace.Add(built);
                break;

            case IAwaitOperation or IDynamicInvocationOperation or IDynamicObjectCreationOperation:
                trace.Unknown = true;
                break;
        }

        return trace;
    }

    // In a method, an object is known by a parameter's name; to its caller, it is the argument. Locals are its own.
    private static Trace Resolved(Trace called, IOperation call)
    {
        var arguments = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var argument in call switch { IInvocationOperation i => i.Arguments, IObjectCreationOperation c => c.Arguments, _ => [] })
        {
            if (argument.Parameter is { } parameter)
            {
                arguments[parameter.Name] = Root(argument.Value);
            }
        }

        if (call is IInvocationOperation { Instance: { } receiver, TargetMethod.ReducedFrom: { } extension })
        {
            arguments[extension.Parameters[0].Name] = Root(receiver);
        }

        var trace = new Trace { Changes = called.Changes, Unknown = called.Unknown };
        trace.Reads.UnionWith(called.Reads);
        trace.Writes.UnionWith(called.Writes);
        trace.Looks.UnionWith(called.Looks.Select(Holding).OfType<string>());
        trace.Mutates.UnionWith(called.Mutates.Select(Holding).OfType<string>());
        return trace;

        string? Holding(string root) => root.Contains(' ', StringComparison.Ordinal) ? root : arguments.GetValueOrDefault(root);
    }

    private Trace TraceOf(IMethodSymbol method, IOperation call, int depth)
    {
        method = method.OriginalDefinition;
        if (_traces.TryGetValue(method, out var known))
        {
            return known;
        }

        var trace = new Trace();
        var isMethod = method.MethodKind is not (MethodKind.PropertyGet or MethodKind.Constructor);
        if (depth == 0 || call.SemanticModel is not { } model)
        {
            trace.Unknown = isMethod;
            return trace;
        }

        // Before its body is read, so a method that calls itself ends.
        _traces[method] = trace;
        trace.Unknown = isMethod && method.MethodKind != MethodKind.PropertySet && (method.IsVirtual || method.IsAbstract || method.IsOverride || method.DeclaringSyntaxReferences.IsEmpty);
        foreach (var declaration in method.DeclaringSyntaxReferences.Select(d => d.GetSyntax()))
        {
            // An automatic accessor only reads or writes its property, and a primary constructor only its parameters.
            if (declaration is CS.AccessorDeclarationSyntax { Body: null, ExpressionBody: null } or CS.TypeDeclarationSyntax)
            {
                continue;
            }

            var syntax = declaration is VB.MethodBaseSyntax ? declaration.Parent! : declaration;
            if (!model.Compilation.ContainsSyntaxTree(syntax.SyntaxTree)
                || (syntax.SyntaxTree == model.SyntaxTree ? model : model.Compilation.GetSemanticModel(syntax.SyntaxTree)).GetOperation(syntax) is not { } body)
            {
                trace.Unknown = true;
                continue;
            }

            foreach (var operation in body.DescendantsAndSelf())
            {
                Look(operation, trace);

                // A value kept the first time it is asked for changes nothing to who asks.
                if (operation is not ICoalesceAssignmentOperation)
                {
                    foreach (var written in Targets(operation))
                    {
                        Record(written, [], trace);
                    }
                }

                // items.Add(x) changes the collection the member holds.
                if (operation is IInvocationOperation { Instance: { } instance } inner && IsImpure(inner) && instance is not IInstanceReferenceOperation
                    && inner.TargetMethod.DeclaringSyntaxReferences.IsEmpty && Root(instance) is { } root)
                {
                    trace.Mutates.Add(root);
                    trace.Changes |= root.Contains(' ', StringComparison.Ordinal) && IsCollection(inner.TargetMethod.ContainingType);
                }

                trace.Add(RunBy(operation, depth - 1));
            }
        }

        trace.Changes |= trace.Writes.Count > 0;
        return trace;
    }

    private static void Record(IOperation target, HashSet<string> names, Trace trace)
    {
        for (var current = target; current is not null; current = Holder(current))
        {
            if (Name(current) is { } name)
            {
                names.Add(name);
            }

            if (Member(current) is { } member)
            {
                trace.Writes.Add(member);
            }

            if (IsElement(current))
            {
                if (Root(current) is { } root)
                {
                    trace.Mutates.Add(root);
                }

                return;
            }
        }
    }

    // Writing to a member of a struct writes to the variable that holds it.
    private static IOperation? Holder(IOperation target) =>
        (target as IMemberReferenceOperation)?.Instance is { Type.IsValueType: true } and not IInstanceReferenceOperation ? ((IMemberReferenceOperation)target).Instance : null;

    // Operands run before what holds them, so a call around the use comes after it.
    private static bool Precedes(IOperation operation, TextSpan use, int takenAt) =>
        operation.Syntax.Span.End <= use.Start
        || operation.Syntax.AncestorsAndSelf().Any(a => IsLoop(a) && a.SpanStart > takenAt && a.Span.Contains(use))
        || (!operation.Syntax.Span.Contains(use) && operation.Syntax.SyntaxTree.GetRoot().FindNode(use).Ancestors().TakeWhile(a => a.SpanStart > takenAt).Any(IsLambda));

    private bool Touches(IOperation target)
    {
        for (var current = target; current is not null;)
        {
            if ((Name(current) is { } name && _names.Contains(name)) || (Member(current) is { } member && _own.Reads.Contains(member)))
            {
                return true;
            }

            if (IsElement(current))
            {
                return Root(current) is { } root && _roots.Contains(root);
            }

            current = Holder(current);
        }

        return false;
    }

    /// <summary>What an operation writes to.</summary>
    public static IEnumerable<IOperation> Targets(IOperation operation) => operation switch
    {
        IDeconstructionAssignmentOperation deconstruction => deconstruction.Target.DescendantsAndSelf(),
        IAssignmentOperation assignment => [assignment.Target],
        IIncrementOrDecrementOperation increment => [increment.Target],
        IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => [Unwrapped(argument.Value)],
        _ => [],
    };

    public static string? Name(IOperation operation) => operation switch
    {
        ILocalReferenceOperation local => local.Local.Name,
        IParameterReferenceOperation parameter => parameter.Parameter.Name,
        _ => null,
    };

    // A member whose value can change: not a constant, a read-only field, or a property of an immutable type.
    private static string? Member(IOperation operation) => operation switch
    {
        IFieldReferenceOperation { Field: { IsConst: false, IsReadOnly: false } } field => RefactoringGuards.Key(field.Field),
        IParameterReferenceOperation parameter when RefactoringGuards.IsPrimary(parameter.Parameter) => Primary(parameter.Parameter),
        IPropertyReferenceOperation { Arguments.IsEmpty: true } property when !IsImmutable(property.Property.ContainingType) => RefactoringGuards.Key(property.Property),
        _ => null,
    };

    private static string Primary(IParameterSymbol parameter) => $"primary {SymbolFormatter.Id(parameter.ContainingType)}({parameter.Name})";

    private static bool IsElement(IOperation operation) =>
        operation is IArrayElementReferenceOperation || (operation is IPropertyReferenceOperation { Arguments.IsEmpty: false } indexer && !IsImmutable(indexer.Property.ContainingType));

    // The objects an operation reads the inside of: the one it takes a member or an element of, and those a pure call
    // is given.
    private static IEnumerable<IOperation> LooksInto(IOperation operation) => operation switch
    {
        _ when IsElement(operation) => [operation],
        IMemberReferenceOperation { Instance: { } instance } when Member(operation) is not null && instance is not IInstanceReferenceOperation => [instance],
        IInvocationOperation invocation when !IsImpure(invocation) =>
            invocation.Arguments.Select(a => a.Value).Concat(invocation.Instance is { } instance ? [instance] : []).Select(Unwrapped)
                .Where(v => v is not (IAnonymousFunctionOperation or IDelegateCreationOperation or IObjectCreationOperation or IArrayCreationOperation) && v.Type is { IsReferenceType: true } type && !IsImmutable(type)),
        IInterpolationOperation { Expression: { Type: { IsReferenceType: true } type } shown } when !IsImmutable(type) => [shown],
        ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation when operation.Type is { IsValueType: true } type && !IsImmutable(type) => [operation],
        _ => [],
    };

    /// <summary>The variable or member an access starts from: <c>q</c> of <c>q.Items[0].Count</c>.</summary>
    private static string? Root(IOperation operation)
    {
        string? root = null;
        for (var current = operation; current is not null;)
        {
            current = Unwrapped(current);
            root = (current is IParameterReferenceOperation parameter && RefactoringGuards.IsPrimary(parameter.Parameter) ? Primary(parameter.Parameter) : Name(current)) ?? (current is IFieldReferenceOperation or IPropertyReferenceOperation ? RefactoringGuards.Key(((IMemberReferenceOperation)current).Member) : root);
            current = current switch
            {
                IInvocationOperation invocation => invocation.Instance,
                IArrayElementReferenceOperation element => element.ArrayReference,
                IMemberReferenceOperation member => member.Instance,
                _ => null,
            };
            if (current is IInstanceReferenceOperation)
            {
                break;
            }
        }

        return root;
    }

    private static IOperation Unwrapped(IOperation operation)
    {
        while (operation is IConversionOperation or IParenthesizedOperation)
        {
            operation = operation is IConversionOperation conversion ? conversion.Operand : ((IParenthesizedOperation)operation).Operand;
        }

        return operation;
    }

    public static bool IsImpure(IOperation operation) => operation switch
    {
        IInvocationOperation invocation => !IsPure(invocation.TargetMethod),
        IAwaitOperation or IDynamicInvocationOperation or IDynamicObjectCreationOperation => true,
        _ => false,
    };

    private static bool IsPure(IMethodSymbol method)
    {
        var type = method.ContainingType?.OriginalDefinition;
        if (method.Name is "GetRandomFileName" or "GetTempFileName")
        {
            return false;
        }

        return IsImmutable(type)
            || (IsCollection(type) && method.Name is "Contains" or "ContainsKey" or "ContainsValue" or "TryGetValue" or "IndexOf" or "LastIndexOf" or "Peek" or "TryPeek" or "ToArray" or "Find" or "FindIndex" or "FindAll" or "Exists" or "GetRange" or "BinarySearch" or "GetEnumerator")
            || (type?.ToDisplayString() is "System.ArgumentException" or "System.ArgumentNullException" or "System.ArgumentOutOfRangeException")
            || (type?.ToDisplayString() is "System.Math" or "System.MathF" or "System.Convert" or "System.Linq.Enumerable" or "System.IO.Path" or "System.Nullable<T>");
    }

    private static bool IsImmutable(ITypeSymbol? type) =>
        type is not null
        && (type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_String or SpecialType.System_DateTime
            || type.TypeKind == TypeKind.Enum
            || type.IsAnonymousType
            || type.ToDisplayString() is "System.TimeSpan" or "System.Guid" or "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly" or "System.Uri" or "System.Version" or "System.Type");

    private static bool IsCollection(ITypeSymbol? type) => type?.ContainingNamespace?.ToDisplayString().StartsWith("System.Collections", StringComparison.Ordinal) == true;

    private static bool IsCopyEachTime(IOperation operation) =>
        operation is IInvocationOperation { TargetMethod: { Name: "ToList" or "ToArray" or "ToHashSet" or "ToDictionary" or "Split" or "ToCharArray" or "GetRange" or "FindAll" } method } && IsPure(method);

    private static bool IsFreshEachTime(IOperation operation) => operation switch
    {
        // The array a call makes for its params arguments is its own.
        IArrayCreationOperation or ICollectionExpressionOperation => !operation.IsImplicit,
        IObjectCreationOperation { Type.IsReferenceType: true } or IAnonymousObjectCreationOperation => true,
        IInvocationOperation { TargetMethod: { Name: "NewGuid" or "CreateVersion7" or "GetTimestamp" } method } when method.DeclaringSyntaxReferences.IsEmpty => true,
        IInvocationOperation { TargetMethod.ContainingType: { Name: "Random" or "RandomNumberGenerator", ContainingNamespace.Name: "System" or "Cryptography" } } => true,
        IPropertyReferenceOperation { Property: { IsStatic: true, Name: "Now" or "UtcNow" or "Today" or "TickCount" or "TickCount64" } } => true,
        _ => false,
    };

    private static bool Fails(IOperation operation) => operation switch
    {
        IInvocationOperation { TargetMethod.ContainingType: { Name: "Math" or "MathF", ContainingNamespace.Name: "System" } } => false,
        IInvocationOperation or IArrayElementReferenceOperation or IThrowOperation or IAwaitOperation or IDynamicInvocationOperation => true,
        IPropertyReferenceOperation { Arguments.IsEmpty: false } => true,
        IMemberReferenceOperation { Instance: { } instance } => instance is not IInstanceReferenceOperation && (instance.Type is null or { IsReferenceType: true } or { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } or ITypeParameterSymbol),
        IBinaryOperation { OperatorKind: BinaryOperatorKind.Divide or BinaryOperatorKind.IntegerDivide or BinaryOperatorKind.Remainder } division => !(division.RightOperand.ConstantValue is { HasValue: true, Value: { } by } && Convert.ToDouble(by, System.Globalization.CultureInfo.InvariantCulture) != 0),
        IConversionOperation { IsImplicit: false, IsTryCast: false, Conversion: { IsNumeric: false, IsIdentity: false } } => true,
        _ => false,
    };

    /// <summary>The outermost operation around a node: the body of its method, accessor, lambda's member or top-level code.</summary>
    public static IOperation? BodyOf(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken)
    {
        IOperation? body = null;
        foreach (var current in node.AncestorsAndSelf())
        {
            body = model.GetOperation(current, cancellationToken) ?? body;
            if (current is CS.MemberDeclarationSyntax and not CS.GlobalStatementSyntax or CS.AccessorDeclarationSyntax or VB.MethodBlockBaseSyntax)
            {
                break;
            }
        }

        while (body?.Parent is { } parent)
        {
            body = parent;
        }

        return body;
    }

    /// <summary>
    /// What lies between the point a value is computed at and one of its uses: branches, loops and lambdas that the use
    /// is in and the point is not, and exits before it.
    /// </summary>
    public static Crossing Between(IOperation body, int takenAt, SyntaxNode use)
    {
        var crossing = Crossing.None;
        for (var (child, parent) = (use, use.Parent); parent is not null && parent.SpanStart > takenAt; (child, parent) = (parent, parent.Parent))
        {
            crossing |= Step(child, parent);
        }

        return crossing | (body.DescendantsAndSelf().Any(o => o is IReturnOperation { IsImplicit: false } or IThrowOperation && o.Syntax.SpanStart >= takenAt && o.Syntax.Span.End <= use.SpanStart)
            ? Crossing.Conditional
            : Crossing.None);
    }

    /// <summary>What lies between the start of a node's statement and the node.</summary>
    public static Crossing InStatement(SyntaxNode node)
    {
        var crossing = Crossing.None;
        for (var (child, parent) = (node, node.Parent); parent is not null; (child, parent) = (parent, parent.Parent))
        {
            crossing |= Step(child, parent);
            if (parent is CS.IfStatementSyntax { Parent: CS.ElseClauseSyntax } or VB.ElseIfStatementSyntax)
            {
                return crossing | Crossing.Conditional;
            }

            if (parent is CS.StatementSyntax or VB.StatementSyntax or CS.MemberDeclarationSyntax || IsLambda(parent))
            {
                break;
            }
        }

        return crossing;
    }

    private static Crossing Step(SyntaxNode child, SyntaxNode parent) => parent switch
    {
        CS.WhileStatementSyntax loop => loop.Condition == child ? Crossing.Repeated : Crossing.Repeated | Crossing.Conditional,
        CS.DoStatementSyntax or VB.WhileStatementSyntax or VB.WhileOrUntilClauseSyntax => Crossing.Repeated,
        CS.ForStatementSyntax loop => loop.Condition == child ? Crossing.Repeated
            : loop.Statement == child || loop.Incrementors.Contains(child) ? Crossing.Repeated | Crossing.Conditional
            : Crossing.None,
        CS.CommonForEachStatementSyntax loop => loop.Statement == child ? Crossing.Repeated | Crossing.Conditional : Crossing.None,
        VB.WhileBlockSyntax or VB.ForOrForEachBlockSyntax or VB.DoLoopBlockSyntax =>
            child is VB.WhileStatementSyntax or VB.ForOrForEachStatementSyntax or VB.DoStatementSyntax or VB.LoopStatementSyntax ? Crossing.None : Crossing.Repeated | Crossing.Conditional,
        CS.IfStatementSyntax branch when branch.Condition != child => Crossing.Conditional,
        CS.SwitchSectionSyntax or CS.CatchClauseSyntax or VB.CaseBlockSyntax or VB.CatchBlockSyntax or VB.ElseIfBlockSyntax or VB.ElseBlockSyntax or VB.SingleLineElseClauseSyntax => Crossing.Conditional,
        VB.MultiLineIfBlockSyntax when child is not VB.IfStatementSyntax => Crossing.Conditional,
        VB.SingleLineIfStatementSyntax branch when branch.Condition != child => Crossing.Conditional,
        CS.ConditionalExpressionSyntax conditional when conditional.Condition != child => Crossing.Conditional,
        CS.BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" or "??" } binary when binary.Right == child => Crossing.Conditional,
        CS.AssignmentExpressionSyntax { OperatorToken.Text: "??=" } assignment when assignment.Right == child => Crossing.Conditional,
        CS.ConditionalAccessExpressionSyntax access when access.WhenNotNull == child => Crossing.Conditional,
        CS.SwitchExpressionArmSyntax => Crossing.Conditional,
        VB.TernaryConditionalExpressionSyntax ternary when ternary.Condition != child => Crossing.Conditional,
        VB.BinaryConditionalExpressionSyntax coalesce when coalesce.SecondExpression == child => Crossing.Conditional,
        VB.ConditionalAccessExpressionSyntax access when access.WhenNotNull == child => Crossing.Conditional,
        VB.BinaryExpressionSyntax { OperatorToken.ValueText: var text } binary when binary.Right == child
            && (text.Equals("AndAlso", StringComparison.OrdinalIgnoreCase) || text.Equals("OrElse", StringComparison.OrdinalIgnoreCase)) => Crossing.Conditional,
        _ when IsLambda(parent) => Crossing.Conditional | Crossing.Repeated | Crossing.Deferred,
        _ => Crossing.None,
    };

    private static bool IsLoop(SyntaxNode node) =>
        node is CS.WhileStatementSyntax or CS.DoStatementSyntax or CS.ForStatementSyntax or CS.CommonForEachStatementSyntax or VB.WhileBlockSyntax or VB.ForOrForEachBlockSyntax or VB.DoLoopBlockSyntax;

    private static bool IsLambda(SyntaxNode node) =>
        node is CS.AnonymousFunctionExpressionSyntax or CS.LocalFunctionStatementSyntax or CS.QueryClauseSyntax or CS.SelectOrGroupClauseSyntax or VB.LambdaExpressionSyntax or VB.QueryClauseSyntax;

    /// <summary>Whether a node is all of a loop's condition, or a side of its <c>&amp;&amp;</c> and <c>||</c>.</summary>
    public static bool DecidesALoop(SyntaxNode node)
    {
        var current = node;
        while (current.Parent is CS.ParenthesizedExpressionSyntax or CS.PrefixUnaryExpressionSyntax or CS.BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" }
            or VB.ParenthesizedExpressionSyntax or VB.UnaryExpressionSyntax
            || (current.Parent is VB.BinaryExpressionSyntax { OperatorToken.ValueText: var text } && text.ToUpperInvariant() is "ANDALSO" or "ORELSE" or "AND" or "OR"))
        {
            current = current.Parent;
        }

        return current.Parent switch
        {
            CS.WhileStatementSyntax loop => loop.Condition == current,
            CS.DoStatementSyntax loop => loop.Condition == current,
            CS.ForStatementSyntax loop => loop.Condition == current,
            VB.WhileStatementSyntax or VB.WhileOrUntilClauseSyntax => true,
            _ => false,
        };
    }
}
