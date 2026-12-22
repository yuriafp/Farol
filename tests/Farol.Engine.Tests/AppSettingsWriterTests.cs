using Farol.Engine.CodeActions;
using Farol.Engine.Legacy;
using Farol.Engine.Workspaces;
using Farol.Testing;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 006, AC-138: what dotnet_appsettings shows and writes, and what it must never show.</summary>
public sealed class AppSettingsWriterTests : IDisposable
{
    private const string Xdt = "xmlns:xdt=\"http://schemas.microsoft.com/XML-Document-Transform\"";
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private (CodeActionChanges Changes, IReadOnlyList<string> Notes) Compute(string settings, string? json = null, string? transform = null, string? props = null)
    {
        File.WriteAllText(_directory.PathOf("app.config"), $"<configuration>{settings}</configuration>");
        File.WriteAllText(_directory.PathOf("App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n");
        foreach (var (name, text) in new[] { ("appsettings.json", json), ("app.Release.config", transform), ("Directory.Build.props", props) })
        {
            if (text is not null)
            {
                File.WriteAllText(_directory.PathOf(name), text);
            }
        }

        var root = _directory.PathOf(".");
        return AppSettingsWriter.Compute(_directory.PathOf("app.config"), new ProjectEntry(ProjectId.CreateNewId(), "App", _directory.PathOf("App.csproj"), "net10.0", IsSdkStyle: true), [], root);
    }

    [Fact]
    public void AC138_the_diff_hides_what_the_file_already_had()
    {
        const string json = """
            {
              // was Password=hunter1
              /* or
                 hunter2 */
              "ConnectionStrings": { "Existing": "Server=.;Password=hunter3" },
              "Pin": { "SecretNumber": 4321, "Tags": [ "hunter4" ] },
              "Level": 3
            }

            """;
        var (changes, notes) = Compute("<appSettings><add key=\"Title\" value=\"T\" /></appSettings>", json);

        var file = changes.Files.Single(f => f.FilePath.EndsWith(".json", StringComparison.Ordinal));
        Assert.Contains("hunter3", file.NewText, StringComparison.Ordinal);
        var (old, now) = file.Shown!.Value;
        Assert.DoesNotContain("hunter", old + now, StringComparison.Ordinal);
        Assert.DoesNotContain("4321", old + now, StringComparison.Ordinal);
        Assert.Contains("\"Level\": 3,", now, StringComparison.Ordinal);
        Assert.Contains("\"Title\": \"T\"", now, StringComparison.Ordinal);
        Assert.Equal(file.OldText!.Split('\n').Length, old!.Split('\n').Length);
        Assert.Equal(file.NewText!.Split('\n').Length, now!.Split('\n').Length);
        Assert.Contains(notes, n => n.Contains("already had as ***", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://a.blob.core.windows.net/c?sv=2021&amp;sig=Zq8")]
    [InlineData("Bearer Zq8")]
    [InlineData("https://reader:Zq8@host/")]
    public void AC138_credentials_in_a_url_or_a_header_are_secrets(string value)
    {
        var (changes, notes) = Compute($"<appSettings><add key=\"Blob\" value=\"{value}\" /></appSettings>");
        Assert.DoesNotContain("Zq8", string.Concat(changes.Files.Select(f => f.NewText)) + string.Concat(notes), StringComparison.Ordinal);
        Assert.Contains(notes, n => n.Contains("user-secrets set \"Blob\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Notify", "https://hooks.example.test/services/T0/B0/x")]
    [InlineData("Mail", "smtp://user:a/b@host")]
    [InlineData("AuthHeader", "x")]
    public void AC138_a_value_that_may_hold_a_secret_is_named(string key, string value) =>
        Assert.Contains(Compute($"<appSettings><add key=\"{key}\" value=\"{value}\" /></appSettings>").Notes, n => n.Contains($"hold no secret: {key}", StringComparison.Ordinal));

    [Fact]
    public void AC138_a_transform_matches_keys_by_case_and_never_quotes_itself()
    {
        var (changes, notes) = Compute("<appSettings><add key=\"Endpoint\" value=\"a\" /></appSettings>", transform: $"""
            <configuration {Xdt}><appSettings>
              <add key="endpoint" value="wrong" xdt:Transform="Replace" xdt:Locator="Match(key)" />
              <add key="Endpoint" value="b" xdt:Transform="Replace" xdt:Locator="Condition(@value='hunter2')" />
            </appSettings></configuration>
            """);
        Assert.DoesNotContain(changes.Files, f => f.FilePath.EndsWith("Release.json", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("'endpoint': Replace, but the config file has no such entry", StringComparison.Ordinal) && n.Contains("'Endpoint': Replace at Condition", StringComparison.Ordinal));
        Assert.DoesNotContain("hunter2", string.Concat(notes), StringComparison.Ordinal);

        (_, notes) = Compute("<appSettings><add key=\"Endpoint\" value=\"a\" /></appSettings>", transform: "<configuration><appSettings><add key=\"P\" value=\"a&hunter2;\" /></appSettings></configuration>");
        Assert.Contains(notes, n => n.Contains("as XML: line 1, position ", StringComparison.Ordinal));
        Assert.DoesNotContain("hunter2", string.Concat(notes), StringComparison.Ordinal);
    }

    [Fact]
    public void AC138_the_file_is_copied_when_an_import_turns_default_items_off()
    {
        const string settings = "<appSettings><add key=\"A\" value=\"1\" /></appSettings>";
        Assert.Contains("<None Update=\"appsettings.json\"", Compute(settings).Changes.Files.Single(f => f.FilePath.EndsWith("proj", StringComparison.Ordinal)).NewText, StringComparison.Ordinal);
        var text = Compute(settings, props: "<Project><PropertyGroup><EnableDefaultItems>false</EnableDefaultItems></PropertyGroup></Project>").Changes.Files.Single(f => f.FilePath.EndsWith("proj", StringComparison.Ordinal)).NewText!;
        Assert.Contains("<None Remove=\"appsettings.json\" />\n    <None Include=\"appsettings.json\" CopyToOutputDirectory", text, StringComparison.Ordinal);
    }
}
