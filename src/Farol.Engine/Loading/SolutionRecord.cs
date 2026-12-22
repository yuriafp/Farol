using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.VisualBasic;
using CSharpLanguageVersion = Microsoft.CodeAnalysis.CSharp.LanguageVersion;
using VisualBasicLanguageVersion = Microsoft.CodeAnalysis.VisualBasic.LanguageVersion;

namespace Farol.Engine.Loading;

/// <summary>
/// What an MSBuild load gave the compiler, as data (spec 006, the cached load's candidate B): each project's files,
/// references, options and analyzers, without their contents. The next start builds the solution again from it, and the
/// verification load is compared with it.
/// </summary>
internal sealed record SolutionRecord(IReadOnlyList<ProjectRecord> Projects)
{
    /// <summary>The record of a solution as MSBuild opened it, before Farol changes its analyzers; or why it cannot be recorded.</summary>
    public static async Task<(SolutionRecord? Record, string? Problem)> FromAsync(Solution solution, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        var positions = solution.ProjectIds.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var projects = new List<ProjectRecord>();
        foreach (var project in solution.ProjectIds.Select(id => solution.GetProject(id)!))
        {
            if (ProblemOf(project, positions) is { } problem)
            {
                return (null, $"{project.Name}: {problem}");
            }

            projects.Add(new ProjectRecord
            {
                Name = project.Name,
                AssemblyName = project.AssemblyName,
                Language = project.Language,
                FilePath = project.FilePath,
                OutputFilePath = project.OutputFilePath,
                OutputRefFilePath = project.OutputRefFilePath,
                CompiledAssembly = project.CompilationOutputInfo.AssemblyPath,
                DefaultNamespace = project.DefaultNamespace,
                Options = OptionsRecord.Of(project.CompilationOptions!),
                Parse = ParseRecord.Of(project.ParseOptions!),
                Documents = await DocumentsAsync(project.Documents, cancellationToken),
                AdditionalDocuments = await DocumentsAsync(project.AdditionalDocuments, cancellationToken),
                AnalyzerConfigs = [.. project.AnalyzerConfigDocuments.Select(d => new DocumentRecord(d.Name, d.FilePath!, [.. d.Folders]))],
                ProjectReferences = [.. project.AllProjectReferences.Select(r => new ProjectReferenceRecord(positions[r.ProjectId], [.. r.Aliases], r.EmbedInteropTypes))],
                References = [.. project.MetadataReferences.Cast<PortableExecutableReference>().Select(r => new ReferenceRecord(r.FilePath!, [.. r.Properties.Aliases], r.Properties.EmbedInteropTypes))],
                Analyzers = [.. project.AnalyzerReferences.Select(r => r.FullPath!)],
            });
        }

        return (new SolutionRecord(projects), null);
    }

    private static string? ProblemOf(Project project, Dictionary<ProjectId, int> positions)
    {
        if (project.CompilationOptions is not (CSharpCompilationOptions or VisualBasicCompilationOptions) || project.ParseOptions is null)
        {
            return $"{project.Language} is not recorded";
        }

        if (project.MetadataReferences.FirstOrDefault(r => r is not PortableExecutableReference { FilePath.Length: > 0 }) is { } reference)
        {
            return $"the reference {reference.Display} has no file";
        }

        if (project.AllProjectReferences.Any(r => !positions.ContainsKey(r.ProjectId)))
        {
            return "a project it references is not in the solution";
        }

        if (project.AnalyzerReferences.Any(r => r is not (AnalyzerFileReference or UnresolvedAnalyzerReference) || r.FullPath is null))
        {
            return "an analyzer has no file";
        }

        var unnamed = project.Documents.Concat(project.AdditionalDocuments).Concat<TextDocument>(project.AnalyzerConfigDocuments).FirstOrDefault(d => d.FilePath is null);
        return unnamed is null ? null : $"the document {unnamed.Name} has no file";
    }

    private static async Task<IReadOnlyList<DocumentRecord>> DocumentsAsync(IEnumerable<TextDocument> documents, CancellationToken cancellationToken)
    {
        var records = new List<DocumentRecord>();
        foreach (var document in documents)
        {
            // Roslyn reads a file without a byte order mark as UTF-8, and in the project's or the system's code page when it
            // is not. Only the text says which was used.
            var encoding = document is Document ? (await document.GetTextAsync(cancellationToken)).Encoding : null;
            var codePage = encoding is null or UTF8Encoding ? (int?)null : encoding.CodePage;
            records.Add(new DocumentRecord(document.Name, document.FilePath!, [.. document.Folders])
            {
                Script = document is Document { SourceCodeKind: SourceCodeKind.Script },
                CodePage = codePage,
                WrittenAt = codePage is null ? null : File.GetLastWriteTimeUtc(document.FilePath!).Ticks,
            });
        }

        return records;
    }

    /// <summary>
    /// Adds the recorded projects to a workspace, their files read from disk as they are now. Analyzers are named by their
    /// own files: the load prepares them as it does MSBuild's. Throws <see cref="IOException"/> when a reference is gone.
    /// </summary>
    public Solution AddTo(AdhocWorkspace workspace, string? solutionPath)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var ids = Projects.Select(p => ProjectId.CreateNewId(p.Name)).ToList();
        var paths = Projects.SelectMany(p => p.References).Distinct(ReferenceRecord.Comparer).ToList();
        var references = new Dictionary<ReferenceRecord, MetadataReference>(ReferenceRecord.Comparer);
        var opened = new MetadataReference[paths.Count];
        Parallel.For(0, paths.Count, i => opened[i] = paths[i].Open());
        for (var i = 0; i < paths.Count; i++)
        {
            references[paths[i]] = opened[i];
        }

        var infos = Projects.Select((project, i) => project.ToInfo(ids[i], ids, references));
        var solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), solutionPath, infos));
        for (var i = 0; i < ids.Count; i++)
        {
            solution = solution.WithProjectDefaultNamespace(ids[i], Projects[i].DefaultNamespace);
        }

        return solution;
    }

    /// <summary>
    /// What another load of the workspace found that this record does not have, one line per project that differs; empty
    /// when both give the compiler the same. The order of files and references does not count.
    /// </summary>
    public IReadOnlyList<string> DifferencesFrom(SolutionRecord other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var mine = Projects.GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var theirs = other.Projects.GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var differences = new List<string>();
        foreach (var key in mine.Keys.Union(theirs.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var before = mine.GetValueOrDefault(key) ?? [];
            var after = theirs.GetValueOrDefault(key) ?? [];
            if (before.Count != after.Count)
            {
                differences.Add($"{(before.Count == 0 ? after : before)[0].Name}: {(before.Count < after.Count ? "added" : "removed")}");
                continue;
            }

            var changed = before.Zip(after).SelectMany(pair => pair.First.DifferencesFrom(this, pair.Second, other)).Distinct().ToList();
            if (changed.Count > 0)
            {
                differences.Add($"{before[0].Name}: {string.Join("; ", changed)}");
            }
        }

        return differences;
    }

    private static string KeyOf(ProjectRecord project) => $"{project.FilePath}|{project.Name}";
}

internal sealed record ProjectRecord
{
    public required string Name { get; init; }

    public required string AssemblyName { get; init; }

    public required string Language { get; init; }

    public string? FilePath { get; init; }

    public string? OutputFilePath { get; init; }

    public string? OutputRefFilePath { get; init; }

    public string? CompiledAssembly { get; init; }

    public string? DefaultNamespace { get; init; }

    public required OptionsRecord Options { get; init; }

    public required ParseRecord Parse { get; init; }

    public required IReadOnlyList<DocumentRecord> Documents { get; init; }

    public required IReadOnlyList<DocumentRecord> AdditionalDocuments { get; init; }

    public required IReadOnlyList<DocumentRecord> AnalyzerConfigs { get; init; }

    public required IReadOnlyList<ProjectReferenceRecord> ProjectReferences { get; init; }

    public required IReadOnlyList<ReferenceRecord> References { get; init; }

    public required IReadOnlyList<string> Analyzers { get; init; }

    public ProjectInfo ToInfo(ProjectId id, IReadOnlyList<ProjectId> ids, IReadOnlyDictionary<ReferenceRecord, MetadataReference> references)
    {
        var parse = Parse.ToOptions(Language);
        return ProjectInfo.Create(
                id,
                VersionStamp.Create(),
                Name,
                AssemblyName,
                Language,
                FilePath,
                OutputFilePath,
                Options.ToOptions(this, parse),
                parse,
                Documents.Select(d => d.ToInfo(id)),
                ProjectReferences.Select(r => new ProjectReference(ids[r.Project], [.. r.Aliases], r.EmbedInteropTypes)),
                References.Select(r => references[r]),
                Analyzers.Select(a => File.Exists(a) ? new AnalyzerFileReference(a, UnloadedAnalyzers.Instance) : (AnalyzerReference)new UnresolvedAnalyzerReference(a)),
                AdditionalDocuments.Select(d => d.ToInfo(id)),
                outputRefFilePath: OutputRefFilePath)
            .WithCompilationOutputInfo(default(CompilationOutputInfo).WithAssemblyPath(CompiledAssembly))
            .WithAnalyzerConfigDocuments(AnalyzerConfigs.Select(d => d.ToInfo(id)));
    }

    public IEnumerable<string> DifferencesFrom(SolutionRecord mine, ProjectRecord other, SolutionRecord theirs)
    {
        if (AssemblyName != other.AssemblyName || Language != other.Language || OutputFilePath != other.OutputFilePath || OutputRefFilePath != other.OutputRefFilePath
            || CompiledAssembly != other.CompiledAssembly || DefaultNamespace != other.DefaultNamespace)
        {
            yield return "its names or outputs changed";
        }

        if (!Options.Same(other.Options) || !Parse.Same(other.Parse))
        {
            yield return "its compiler options changed";
        }

        foreach (var difference in new[]
        {
            Compare("source file(s)", Documents.Select(d => d.Key), other.Documents.Select(d => d.Key)),
            Compare("additional file(s)", AdditionalDocuments.Select(d => d.Key), other.AdditionalDocuments.Select(d => d.Key)),
            Compare("analyzer config(s)", AnalyzerConfigs.Select(d => d.Key), other.AnalyzerConfigs.Select(d => d.Key)),
            Compare("reference(s)", References.Select(r => r.Key), other.References.Select(r => r.Key)),
            Compare("project reference(s)", ProjectReferences.Select(r => r.KeyIn(mine)), other.ProjectReferences.Select(r => r.KeyIn(theirs))),
            Compare("analyzer(s)", Analyzers, other.Analyzers),
        })
        {
            if (difference is not null)
            {
                yield return difference;
            }
        }
    }

    private static string? Compare(string what, IEnumerable<string> mine, IEnumerable<string> theirs)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var before = mine.ToHashSet(comparer);
        var after = theirs.ToHashSet(comparer);
        var added = after.Except(before, comparer).ToList();
        var removed = before.Except(after, comparer).ToList();
        if (added.Count == 0 && removed.Count == 0)
        {
            return null;
        }

        var example = Path.GetFileName((added.Count > 0 ? added : removed)[0].Split('|')[0]);
        return $"{added.Count} {what} added and {removed.Count} removed (e.g. {example})";
    }
}

internal sealed record DocumentRecord(string Name, string Path, IReadOnlyList<string> Folders)
{
    public bool Script { get; init; }

    /// <summary>The code page the file was read in, when it is not UTF-8.</summary>
    public int? CodePage { get; init; }

    /// <summary>When a file with a <see cref="CodePage"/> was written: another program may have saved it in UTF-8 since.</summary>
    public long? WrittenAt { get; init; }

    internal string Key => $"{System.IO.Path.GetFullPath(Path)}|{Script}";

    public DocumentInfo ToInfo(ProjectId project)
    {
        var encoding = CodePage is { } page && File.GetLastWriteTimeUtc(Path).Ticks == WrittenAt ? CodePagesEncodingProvider.Instance.GetEncoding(page) ?? Encoding.GetEncoding(page) : null;
        return DocumentInfo.Create(
            DocumentId.CreateNewId(project, Path), Name, Folders, Script ? SourceCodeKind.Script : SourceCodeKind.Regular, new FileTextLoader(Path, encoding), Path);
    }
}

internal sealed record ProjectReferenceRecord(int Project, IReadOnlyList<string> Aliases, bool EmbedInteropTypes)
{
    public string KeyIn(SolutionRecord solution) => $"{solution.Projects[Project].Name}|{string.Join(',', Aliases)}|{EmbedInteropTypes}";
}

internal sealed record ReferenceRecord(string Path, IReadOnlyList<string> Aliases, bool EmbedInteropTypes)
{
    /// <summary>By what makes two references the same file read once.</summary>
    public static readonly IEqualityComparer<ReferenceRecord> Comparer =
        EqualityComparer<ReferenceRecord>.Create((a, b) => a?.Key == b?.Key, r => r.Key.GetHashCode(StringComparison.Ordinal));

    internal string Key => $"{Path}|{string.Join(',', Aliases)}|{EmbedInteropTypes}";

    public MetadataReference Open() => MetadataReference.CreateFromFile(
        Path,
        new MetadataReferenceProperties(MetadataImageKind.Assembly, [.. Aliases], EmbedInteropTypes),
        XmlDocumentationProvider.CreateFromFile(System.IO.Path.ChangeExtension(Path, ".xml")));
}

/// <summary>The language version, symbols and features sources are parsed with.</summary>
internal sealed record ParseRecord(int LanguageVersion, int DocumentationMode, int Kind, IReadOnlyList<SymbolRecord> Symbols, IReadOnlyDictionary<string, string> Features)
{
    public static ParseRecord Of(ParseOptions options) => options switch
    {
        CSharpParseOptions csharp => new(
            (int)csharp.SpecifiedLanguageVersion, (int)csharp.DocumentationMode, (int)csharp.Kind,
            [.. csharp.PreprocessorSymbolNames.Select(name => new SymbolRecord(name, null, null))], Sorted(csharp.Features)),
        VisualBasicParseOptions basic => new(
            (int)basic.SpecifiedLanguageVersion, (int)basic.DocumentationMode, (int)basic.Kind,
            [.. basic.PreprocessorSymbols.Select(s => SymbolRecord.Of(s.Key, s.Value))], Sorted(basic.Features)),
        _ => throw new ArgumentException($"Unknown parse options {options.GetType().Name}.", nameof(options)),
    };

    public ParseOptions ToOptions(string language) => language == LanguageNames.CSharp
        ? new CSharpParseOptions((CSharpLanguageVersion)LanguageVersion, (DocumentationMode)DocumentationMode, (SourceCodeKind)Kind, Symbols.Select(s => s.Name)).WithFeatures(Features)
        : new VisualBasicParseOptions(
            (VisualBasicLanguageVersion)LanguageVersion, (DocumentationMode)DocumentationMode, (SourceCodeKind)Kind,
            Symbols.Select(s => new KeyValuePair<string, object>(s.Name, s.ToValue()!))).WithFeatures(Features);

    public bool Same(ParseRecord other) =>
        LanguageVersion == other.LanguageVersion && DocumentationMode == other.DocumentationMode && Kind == other.Kind
        && Symbols.ToHashSet().SetEquals(other.Symbols) && Features.OrderBy(f => f.Key, StringComparer.Ordinal).SequenceEqual(other.Features.OrderBy(f => f.Key, StringComparer.Ordinal));

    private static Dictionary<string, string> Sorted(IReadOnlyDictionary<string, string> features) => features.ToDictionary(StringComparer.Ordinal);
}

/// <summary>A preprocessor symbol; in Visual Basic, with its value and that value's type.</summary>
internal sealed record SymbolRecord(string Name, string? Type, string? Value)
{
    public static SymbolRecord Of(string name, object? value) =>
        new(name, value is null ? null : System.Type.GetTypeCode(value.GetType()).ToString(), value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture));

    public object? ToValue() => Type is null ? null : Convert.ChangeType(Value, Enum.Parse<TypeCode>(Type), CultureInfo.InvariantCulture);
}

/// <summary>The compiler options of a project. Resolvers are not data: they are made again from the project's folder, as MSBuildWorkspace makes them.</summary>
internal sealed record OptionsRecord
{
    public int OutputKind { get; init; }

    public string? ModuleName { get; init; }

    public string? MainTypeName { get; init; }

    public string? ScriptClassName { get; init; }

    public int OptimizationLevel { get; init; }

    public bool CheckOverflow { get; init; }

    public string? CryptoKeyContainer { get; init; }

    public string? CryptoKeyFile { get; init; }

    public IReadOnlyList<byte> CryptoPublicKey { get; init; } = [];

    public bool? DelaySign { get; init; }

    public bool PublicSign { get; init; }

    public int Platform { get; init; }

    public int GeneralDiagnosticOption { get; init; }

    public int WarningLevel { get; init; }

    public IReadOnlyDictionary<string, int> SpecificDiagnosticOptions { get; init; } = new Dictionary<string, int>();

    public bool ConcurrentBuild { get; init; }

    public bool Deterministic { get; init; }

    public bool ReportSuppressedDiagnostics { get; init; }

    public int MetadataImportOptions { get; init; }

    // C#
    public bool AllowUnsafe { get; init; }

    public int Nullable { get; init; }

    public IReadOnlyList<string> Usings { get; init; } = [];

    // Visual Basic
    public IReadOnlyList<string> GlobalImports { get; init; } = [];

    public string? RootNamespace { get; init; }

    public int OptionStrict { get; init; }

    public bool OptionInfer { get; init; }

    public bool OptionExplicit { get; init; }

    public bool OptionCompareText { get; init; }

    public bool EmbedVbCoreRuntime { get; init; }

    public static OptionsRecord Of(CompilationOptions options)
    {
        var record = new OptionsRecord
        {
            OutputKind = (int)options.OutputKind,
            ModuleName = options.ModuleName,
            MainTypeName = options.MainTypeName,
            ScriptClassName = options.ScriptClassName,
            OptimizationLevel = (int)options.OptimizationLevel,
            CheckOverflow = options.CheckOverflow,
            CryptoKeyContainer = options.CryptoKeyContainer,
            CryptoKeyFile = options.CryptoKeyFile,
            CryptoPublicKey = [.. options.CryptoPublicKey],
            DelaySign = options.DelaySign,
            PublicSign = options.PublicSign,
            Platform = (int)options.Platform,
            GeneralDiagnosticOption = (int)options.GeneralDiagnosticOption,
            WarningLevel = options.WarningLevel,
            SpecificDiagnosticOptions = options.SpecificDiagnosticOptions.ToDictionary(o => o.Key, o => (int)o.Value, StringComparer.Ordinal),
            ConcurrentBuild = options.ConcurrentBuild,
            Deterministic = options.Deterministic,
            ReportSuppressedDiagnostics = options.ReportSuppressedDiagnostics,
            MetadataImportOptions = (int)options.MetadataImportOptions,
        };
        return options switch
        {
            CSharpCompilationOptions csharp => record with { AllowUnsafe = csharp.AllowUnsafe, Nullable = (int)csharp.NullableContextOptions, Usings = [.. csharp.Usings] },
            VisualBasicCompilationOptions basic => record with
            {
                GlobalImports = [.. basic.GlobalImports.Select(i => i.Name)],
                RootNamespace = basic.RootNamespace,
                OptionStrict = (int)basic.OptionStrict,
                OptionInfer = basic.OptionInfer,
                OptionExplicit = basic.OptionExplicit,
                OptionCompareText = basic.OptionCompareText,
                EmbedVbCoreRuntime = basic.EmbedVbCoreRuntime,
            },
            _ => throw new ArgumentException($"Unknown compilation options {options.GetType().Name}.", nameof(options)),
        };
    }

    public CompilationOptions ToOptions(ProjectRecord project, ParseOptions parse)
    {
        var directory = Path.GetDirectoryName(project.FilePath);
        var output = Path.GetDirectoryName(project.CompiledAssembly ?? project.OutputFilePath);
        var specific = SpecificDiagnosticOptions.Select(o => KeyValuePair.Create(o.Key, (ReportDiagnostic)o.Value));
        var xml = new XmlFileResolver(directory);
        var sources = new SourceFileResolver([], directory);
        var keys = new DesktopStrongNameProvider([.. new[] { directory, output }.OfType<string>().Distinct()], Path.GetTempPath());
        return project.Language == LanguageNames.CSharp
            ? new CSharpCompilationOptions(
                (OutputKind)OutputKind, ReportSuppressedDiagnostics, ModuleName, MainTypeName, ScriptClassName, Usings, (OptimizationLevel)OptimizationLevel, CheckOverflow, AllowUnsafe,
                CryptoKeyContainer, CryptoKeyFile, [.. CryptoPublicKey], DelaySign, (Platform)Platform, (ReportDiagnostic)GeneralDiagnosticOption, WarningLevel, specific, ConcurrentBuild,
                Deterministic, xml, sources, metadataReferenceResolver: null, DesktopAssemblyIdentityComparer.Default, keys, PublicSign, (MetadataImportOptions)MetadataImportOptions,
                (NullableContextOptions)Nullable)
            : new VisualBasicCompilationOptions(
                (OutputKind)OutputKind, ModuleName, MainTypeName, ScriptClassName!, GlobalImports.Select(GlobalImport.Parse), RootNamespace, (OptionStrict)OptionStrict, OptionInfer, OptionExplicit,
                OptionCompareText, (VisualBasicParseOptions)parse, EmbedVbCoreRuntime, (OptimizationLevel)OptimizationLevel, CheckOverflow, CryptoKeyContainer, CryptoKeyFile, [.. CryptoPublicKey],
                DelaySign, (Platform)Platform, (ReportDiagnostic)GeneralDiagnosticOption, specific, ConcurrentBuild, Deterministic, xml, sources, metadataReferenceResolver: null,
                DesktopAssemblyIdentityComparer.Default, keys, PublicSign, ReportSuppressedDiagnostics, (MetadataImportOptions)MetadataImportOptions);
    }

    public bool Same(OptionsRecord other) =>
        CryptoPublicKey.SequenceEqual(other.CryptoPublicKey) && Usings.SequenceEqual(other.Usings) && GlobalImports.SequenceEqual(other.GlobalImports)
        && SpecificDiagnosticOptions.OrderBy(o => o.Key, StringComparer.Ordinal).SequenceEqual(other.SpecificDiagnosticOptions.OrderBy(o => o.Key, StringComparer.Ordinal))
        && Scalars == other.Scalars;

    // The rest compares by value.
    private OptionsRecord Scalars => this with { CryptoPublicKey = NoBytes, Usings = NoStrings, GlobalImports = NoStrings, SpecificDiagnosticOptions = NoOptions };

    private static readonly IReadOnlyList<byte> NoBytes = [];
    private static readonly IReadOnlyList<string> NoStrings = [];
    private static readonly IReadOnlyDictionary<string, int> NoOptions = new Dictionary<string, int>();
}

/// <summary>Stands in until the load gives each analyzer its copy and the loader that runs it.</summary>
internal sealed class UnloadedAnalyzers : IAnalyzerAssemblyLoader
{
    public static readonly UnloadedAnalyzers Instance = new();

    public void AddDependencyLocation(string fullPath)
    {
    }

    public System.Reflection.Assembly LoadFromPath(string fullPath) => throw new FileNotFoundException("Analyzers are loaded from their copies.", fullPath);
}
