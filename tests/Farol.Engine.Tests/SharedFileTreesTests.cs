using Farol.Engine.Loading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 006, slice 9: a file two target frameworks compile is read in each one's language version.</summary>
public sealed class SharedFileTreesTests
{
    [Theory]
    [InlineData(LanguageVersion.CSharp8, LanguageVersion.CSharp14)]
    [InlineData(LanguageVersion.CSharp14, LanguageVersion.CSharp8)]
    public async Task A_file_shared_by_two_language_versions_is_parsed_for_each(LanguageVersion first, LanguageVersion second)
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var documents = new Dictionary<LanguageVersion, DocumentId>();
        foreach (var version in new[] { first, second })
        {
            var id = ProjectId.CreateNewId();
            documents[version] = DocumentId.CreateNewId(id);
            solution = solution
                .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), $"P{version}", "P", LanguageNames.CSharp, parseOptions: new CSharpParseOptions(version)))
                .AddDocument(documents[version], "E.cs", SourceText.From("public class E { }"), filePath: "C:/x/E.cs");
        }

        // The workspace is what shares the tree of files with the same text.
        Assert.True(workspace.TryApplyChanges(solution));
        solution = workspace.CurrentSolution;
        foreach (var id in documents.Values)
        {
            solution = solution.WithDocumentText(id, SourceText.From("public record E { public int Id { get; set; } }"));
        }

        Assert.True(workspace.TryApplyChanges(solution));
        solution = MSBuildWorkspaceLoader.WithOwnTrees(workspace.CurrentSolution);

        async Task<bool> IsRecordAsync(LanguageVersion version) =>
            (await solution.GetDocument(documents[version])!.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!.DescendantNodes().Any(n => n.IsKind(SyntaxKind.RecordDeclaration));
        Assert.True(await IsRecordAsync(LanguageVersion.CSharp14));
        Assert.False(await IsRecordAsync(LanguageVersion.CSharp8));
    }
}
