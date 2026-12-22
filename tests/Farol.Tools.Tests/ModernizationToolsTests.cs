using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 006, AC-137 and AC-138: kind=target and dotnet_appsettings on the fixtures.</summary>
public sealed class ModernizationToolsTests
{
    private const string NeedsVisualStudio = "Needs Windows with Visual Studio Build Tools to load the legacy fixture.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Has(string text, string expected) => Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{text}");

    private static async Task RefusedAsync(LegacyServer server, string tool, Dictionary<string, object?> arguments, params string[] expected)
    {
        var (isError, text) = await server.Harness!.CallAsync(tool, arguments, Ct);
        Assert.True(isError, text);
        Assert.All(expected, e => Has(text, e));
    }

    [Fact]
    public async Task AC137_a_library_is_multi_targeted_by_default_and_its_new_errors_name_the_target_framework()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, NeedsVisualStudio);
        const string tool = "dotnet_convert_project";
        Dictionary<string, object?> Target(bool apply = false, string? framework = null) => new() { ["project"] = "Legacy.Core", ["kind"] = "target", ["apply"] = apply, ["targetFramework"] = framework };

        await RefusedAsync(server, tool, Target(), "classic project", "kind=sdk_style");
        await server.CallAsync(tool, new() { ["project"] = "Legacy.Core", ["kind"] = "sdk_style", ["apply"] = true });
        await RefusedAsync(server, tool, Target(framework: "net48;net99.0"), "cannot build net99.0", "SDK in use here");
        await RefusedAsync(server, tool, new() { ["project"] = "Legacy.Core", ["kind"] = "sdk_style", ["targetFramework"] = "net10.0" }, "keeps the target framework");

        var preview = await server.CallAsync(tool, Target());
        Has(preview, "preview of retarget Legacy.Core to net48;net10.0");
        Has(preview, "+    <TargetFrameworks>net48;net10.0</TargetFrameworks>");

        var text = await server.CallAsync(tool, Target(apply: true));
        Has(text, "applied retarget Legacy.Core to net48;net10.0");
        Has(text, "new error: net10.0 · CS");
        Has(text, "ConfigurationManager");
        Assert.DoesNotContain("new error: net48", text, StringComparison.Ordinal);
        Assert.DoesNotContain("restore failed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("source files no longer compiled", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC138_appsettings_are_written_to_the_new_project_without_the_secrets()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy =>
        {
            var config = copy.PathOf("Legacy.Web", "Web.config");
            File.WriteAllText(config, File.ReadAllText(config).Replace(
                "</appSettings>",
                "<add key=\"Feed\" value=\"https://reader:hunter2@feed.example.test/v3\" /><add key=\"KeyboardLayout\" value=\"abnt2\" /></appSettings>",
                StringComparison.Ordinal));
            File.WriteAllText(copy.PathOf("Legacy.Web", "Web.Staging.config"), """
                <configuration xmlns:xdt="http://schemas.microsoft.com/XML-Document-Transform">
                  <appSettings><add key="TaxRate" value="0.2" xdt:Transform="SetAttributes" xdt:Locator="Match(key)" /></appSettings>
                  <connectionStrings><add name="LegacyDb" connectionString="Server=staging;User ID=app;Password=staging-password" xdt:Transform="Replace" xdt:Locator="Match(name)" /></connectionStrings>
                  <system.web><compilation xdt:Transform="RemoveAttributes(debug)" /></system.web>
                </configuration>
                """);

            // The migration's new project: a console, whose SDK does not copy appsettings files.
            Directory.CreateDirectory(copy.PathOf("Next.App"));
            File.WriteAllText(copy.PathOf("Next.App", "Next.App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net48</TargetFramework>\n    <OutputType>Exe</OutputType>\n  </PropertyGroup>\n</Project>\n");
            File.WriteAllText(copy.PathOf("Next.App", "Program.cs"), "class Program { static void Main() { } }\n");

            // Older than the load: a file written as it starts counts as changed while the workspace loaded.
            File.SetLastWriteTimeUtc(copy.PathOf("Next.App", "Program.cs"), DateTime.UtcNow.AddMinutes(-5));
            File.WriteAllText(copy.PathOf("Next.App", "appsettings.json"), "{\n  // tuned\n  \"Reports\": { \"PageSize\": \"99\" }\n}\n");
            var solution = copy.PathOf("Legacy.sln");
            File.WriteAllText(solution, File.ReadAllText(solution).ReplaceLineEndings("\n").Replace(
                "\nGlobal\n",
                "\nProject(\"{9A19103F-16F7-4668-BE54-9A1E7A4F7556}\") = \"Next.App\", \"Next.App\\Next.App.csproj\", \"{5B1F7F0E-6E0B-4E0A-9C53-0C6E6A2B7D11}\"\nEndProject\nGlobal\n",
                StringComparison.Ordinal));
        });
        Assert.SkipUnless(server.Available, NeedsVisualStudio);
        const string tool = "dotnet_appsettings";
        var web = server.Copy.PathOf("Legacy.Web", "Web.config");
        var configs = new[] { await File.ReadAllBytesAsync(web, Ct), await File.ReadAllBytesAsync(server.Copy.PathOf("Legacy.Web", "Web.Staging.config"), Ct) };
        var arguments = new Dictionary<string, object?> { ["config"] = "Legacy.Web/Web.config", ["project"] = "Next.App" };

        var preview = await server.CallAsync(tool, arguments);
        Has(preview, "+  \"TaxRate\": \"0.12\",");
        Has(preview, "+  \"PaymentApiKey\": \"\",");
        Has(preview, "+  \"Feed\": \"\",");
        Has(preview, "+    \"LegacyDb\": \"Server=(localdb)\\\\MSSQLLocalDB;Database=Legacy;Integrated Security=True\",");
        Has(preview, "+    \"ReportingDb\": \"\"");
        Has(preview, "+  \"TaxRate\": \"0.2\",");
        Has(preview, "already sets Reports:PageSize to another value: kept");
        Has(preview, "dotnet user-secrets set \"PaymentApiKey\"");
        Has(preview, "dotnet user-secrets set \"Feed\"");
        Has(preview, "dotnet user-secrets set \"ConnectionStrings:ReportingDb\"");
        Has(preview, "ConnectionStrings__LegacyDb");
        Has(preview, "check that they hold no secret: KeyboardLayout");
        Has(preview, "not applied from the Staging transform: system.web");
        Has(preview, "ConfigurationManager.AppSettings[\"TaxRate\"] → IConfiguration[\"TaxRate\"]: Legacy.Core/Orders/OrderCalculator.cs:29");
        Has(preview, "+    <None Update=\"appsettings.json\" CopyToOutputDirectory=\"PreserveNewest\" />");
        Has(preview, "+    <None Update=\"appsettings.Staging.json\" CopyToOutputDirectory=\"PreserveNewest\" />");
        foreach (var secret in new[] { "hunter2", "fixture-password", "fixture-not-a-real-key", "staging-password" })
        {
            Assert.DoesNotContain(secret, preview, StringComparison.Ordinal);
        }

        // The config file is not written, but the change is made of it: another one since the preview is another change.
        await File.WriteAllTextAsync(web, (await File.ReadAllTextAsync(web, Ct)).Replace("0.12", "0.13", StringComparison.Ordinal), Ct);
        await RefusedAsync(server, tool, new(arguments) { ["apply"] = true }, "changed since the diff was shown");
        await File.WriteAllBytesAsync(web, configs[0], Ct);

        var text = await server.CallAsync(tool, new(arguments) { ["apply"] = true });
        Has(text, "check after applying:");
        Has(text, "no source files changed");
        Has(await File.ReadAllTextAsync(server.Copy.PathOf("Next.App", "appsettings.json"), Ct), "  // tuned\n  \"Reports\": { \"PageSize\": \"99\" },\n");
        Has(await File.ReadAllTextAsync(server.Copy.PathOf("Next.App", "appsettings.Staging.json"), Ct), "\"LegacyDb\": \"\"");
        Has(await File.ReadAllTextAsync(server.Copy.PathOf("Next.App", "Next.App.csproj"), Ct), "appsettings.Staging.json");
        Assert.Equal(configs[0], await File.ReadAllBytesAsync(web, Ct));
        Assert.Equal(configs[1], await File.ReadAllBytesAsync(server.Copy.PathOf("Legacy.Web", "Web.Staging.config"), Ct));

        Has(await server.CallAsync(tool, arguments), "nothing to change");
        await RefusedAsync(server, tool, new() { ["config"] = "Legacy.Web/Web.Staging.config" }, "is not a web.config or app.config");
        await RefusedAsync(server, tool, new() { ["config"] = "Legacy.Web/Web.config", ["project"] = "Nope" }, "No project named 'Nope'");
        Has(await server.CallAsync(tool, new() { ["config"] = "Legacy.Web/Web.config" }), "Legacy.Web is a classic project");
    }
}
