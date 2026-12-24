using System.Text.Json;
using Farol.Core;
using Farol.Engine.Legacy;
using Farol.Testing;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 006, AC-138: the keys a config file adds to an appsettings file, and what its transforms set.</summary>
public sealed class AppSettingsJsonTests
{
    private static AppSettingsMerge Merge(string? existing, params (string Key, string Value)[] values) =>
        AppSettingsJson.Merge(existing, [.. values.Select(v => new AppSettingsValue(v.Key, v.Value))], "appsettings.json", "\n");

    [Fact]
    public void AC138_a_new_file_nests_sections_and_keeps_a_key_that_is_also_a_prefix_whole()
    {
        var merge = Merge(null, ("Reports:PageSize", "50"), ("Mail", "on"), ("Mail:Host", "smtp"), ("reports:Title", "Ação \"1\""), ("A::B", "x"));

        Assert.Equal("{\n  \"Reports\": {\n    \"PageSize\": \"50\",\n    \"Title\": \"Ação \\\"1\\\"\"\n  },\n  \"Mail\": \"on\",\n  \"Mail:Host\": \"smtp\",\n  \"A::B\": \"x\"\n}\n", merge.Text);
    }

    [Theory]
    [InlineData("{}", "{\n  \"B\": \"2\"\n}")]
    [InlineData("{\n}\n", "{\n  \"B\": \"2\"\n}\n")]
    [InlineData("{ \"A\": 1 }", "{ \"A\": 1,\n  \"B\": \"2\"\n }")]
    [InlineData("{\r\n    \"A\": 1\r\n}\r\n", "{\r\n    \"A\": 1,\r\n    \"B\": \"2\"\r\n}\r\n")]
    [InlineData("{\n  \"A\": 1, // one\n}\n", "{\n  \"A\": 1, // one\n  \"B\": \"2\"\n}\n")]
    [InlineData("{\n  // first\n  \"A\": 1 // one, or\n  /* two */\n}\n", "{\n  // first\n  \"A\": 1, // one, or\n  /* two */\n  \"B\": \"2\"\n}\n")]
    [InlineData("{\n  \"A\": [ { \"B\": 1 } ]\n}\n", "{\n  \"A\": [ { \"B\": 1 } ],\n  \"B\": \"2\"\n}\n")]
    public void AC138_a_key_is_added_and_the_rest_of_the_file_stays_as_written(string existing, string expected)
    {
        var text = Merge(existing, ("B", "2")).Text;
        Assert.Equal(expected, text);
        using var parsed = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        Assert.Equal("2", parsed.RootElement.GetProperty("B").GetString());
    }

    [Fact]
    public void AC138_existing_keys_keep_their_value_whatever_their_case_and_sections_gain_what_is_missing()
    {
        const string existing = "{\n  \"Reports\": {\n    \"PageSize\": 20\n  },\n  \"TaxRate\": \"0.12\",\n  \"Hosts\": [ \"a\" ],\n  \"Log:Level\": \"Warning\"\n}\n";

        var merge = Merge(existing, ("reports:pagesize", "50"), ("Reports:Title", "T"), ("TAXRATE", "0.12"), ("Hosts", "a"), ("Reports", "x"), ("log:level", "Debug"));

        Assert.Equal(["reports:pagesize", "log:level"], merge.Kept);
        Assert.Equal(["Hosts", "Reports"], merge.Conflicts);
        Assert.Equal(existing.Replace("\"PageSize\": 20\n", "\"PageSize\": 20,\n    \"Title\": \"T\"\n", StringComparison.Ordinal), merge.Text);
    }

    [Fact]
    public void AC138_a_section_gains_a_key_in_place()
    {
        var merge = Merge("{\n\t\"Reports\": {\n\t\t\"PageSize\": 20\n\t}\n}\n", ("Reports:Mail:Host", "smtp"));

        Assert.Equal("{\n\t\"Reports\": {\n\t\t\"PageSize\": 20,\n\t\t\"Mail\": {\n\t\t\t\"Host\": \"smtp\"\n\t\t}\n\t}\n}\n", merge.Text);
    }

    [Theory]
    [InlineData("{ \"A\": }")]
    [InlineData("[ 1 ]")]
    public void AC138_a_file_that_is_not_a_json_object_is_refused(string existing) =>
        Assert.Contains("Nothing was written", Assert.Throws<FarolException>(() => Merge(existing, ("B", "2"))).Message, StringComparison.Ordinal);

    [Fact]
    public void AC138_values_are_read_as_the_configuration_system_does_and_only_plain_transforms_apply()
    {
        using var directory = new TempDirectory();
        var config = directory.PathOf("Web.config");
        File.WriteAllText(config, """
            <configuration>
              <appSettings>
                <add key="Old" value="1" /><clear />
                <add key="Rate" value="1" /><add key="rate" value="2" /><add key="Gone" value="3" /><remove key="Gone" />
                <add key="Queue" value="amqp://user:p@ss@host/v" /><add key="Mail" value="me@example.test" />
              </appSettings>
              <connectionStrings><add name="Db" connectionString="Server=.;Integrated Security=True" /></connectionStrings>
            </configuration>
            """);
        var transform = directory.PathOf("Web.Staging.config");
        File.WriteAllText(transform, """
            <configuration xmlns:xdt="http://schemas.microsoft.com/XML-Document-Transform">
              <appSettings>
                <add key="rate" value="9" xdt:Transform="SetAttributes" xdt:Locator="Match(key)" />
                <add key="New" value="n" xdt:Transform="Insert" />
                <add key="Missing" value="m" xdt:Transform="Replace" xdt:Locator="Match(key)" />
                <add key="Mail" xdt:Transform="Remove" xdt:Locator="Match(key)" />
                <add key="Quiet" value="q" />
              </appSettings>
              <connectionStrings xdt:Transform="Replace"><add name="Other" connectionString="Server=x;Password=y" /></connectionStrings>
              <system.web><compilation xdt:Transform="RemoveAttributes(debug)" /></system.web>
            </configuration>
            """);

        var values = ConfigInspector.ReadValues(config);
        Assert.Equal(["rate", "Queue (secret)", "Mail", "ConnectionStrings:Db"], values.Select(v => v.ToString()));
        Assert.Equal("2", values[0].Value);

        // dotnet_config_inspect masks the same secret.
        var inspected = ConfigInspector.Read(config);
        Assert.Equal("amqp://***@host/v", inspected.AppSettings.Single(s => s.Key == "Queue").Value);

        var report = ConfigTransform.Read(transform, "Staging", values);
        Assert.Equal(["rate", "New", "ConnectionStrings:Other (secret)"], report.Values.Select(v => v.ToString()));
        Assert.Equal(5, report.NotApplied.Count);
        Assert.Contains(report.NotApplied, n => n.Contains("'Missing'", StringComparison.Ordinal) && n.Contains("no such entry", StringComparison.Ordinal));
        Assert.Contains(report.NotApplied, n => n.Contains("'Mail': Remove", StringComparison.Ordinal));
        Assert.Contains(report.NotApplied, n => n.Contains("'Quiet': no xdt:Transform", StringComparison.Ordinal));
        Assert.Contains(report.NotApplied, n => n.Contains("'Db': removed there", StringComparison.Ordinal));
        Assert.Contains("system.web", report.NotApplied);
    }
}
