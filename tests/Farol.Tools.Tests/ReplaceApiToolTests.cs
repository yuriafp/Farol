using Farol.Core.Execution;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 006, AC-140: dotnet_replace_api on code added to the legacy fixture.</summary>
public sealed class ReplaceApiToolTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Code = """

        namespace Legacy.Core.Hashing
        {
            using System;
            using System.Security.Cryptography;

            public static class Hashes
            {
                public static byte[] Local(byte[] data) { using (var hash = new SHA256Managed()) { return hash.ComputeHash(data); } }
                public static byte[] Receiver(byte[] data) { return new System.Security.Cryptography.MD5CryptoServiceProvider().ComputeHash(data); }
                public static HashAlgorithm Returned() { return new SHA1Managed(); }
                public static void Random(byte[] data) { using (var random = new RNGCryptoServiceProvider()) { random.GetBytes(data); } }
                public static void Argument() { Take(new SHA512Managed()); }
                public static void Overloaded() { Pick(new SHA384Managed()); }
                public static string Asked() { var hash = new SHA256CryptoServiceProvider(); return hash.GetType().Name; }
                public static bool Tested() { HashAlgorithm hash = new SHA1CryptoServiceProvider(); return hash is SHA1Managed; }
                public static byte[] Declared(byte[] data) { AesManaged aes = new AesManaged(); return aes.Key; }
                public static object Initialized() { return new AesManaged { KeySize = 128 }; }
                public static object Rijndael() { return new RijndaelManaged(); }
                private static void Take(HashAlgorithm hash) { }
                private static void Pick(HashAlgorithm hash) { }
                private static void Pick(SHA384Managed hash) { }
            }
        }

        """;

    private const string VisualBasic = """

        Public Module Hashes
            Public Function Inferred(data As Byte()) As Byte()
                Using hash = New System.Security.Cryptography.SHA256Managed()
                    Return hash.ComputeHash(data)
                End Using
            End Function
            Public Function Base(data As Byte()) As Byte()
                Dim hash As System.Security.Cryptography.HashAlgorithm = new System.Security.Cryptography.md5CryptoServiceProvider
                Return hash.ComputeHash(data)
            End Function
            Public Function Declared(data As Byte()) As Byte()
                Dim hash As New System.Security.Cryptography.SHA512Managed()
                Return hash.ComputeHash(data)
            End Function
        End Module

        """;

    [Fact]
    public async Task AC140_visual_basic_is_replaced_by_the_same_rules()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy =>
        {
            var path = copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb");
            File.AppendAllText(path, VisualBasic);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        });
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_replace_api", new() { ["scope"] = "Legacy.VbLib", ["maxTokens"] = 8000 });
        foreach (var expected in new[]
        {
            "replace 3 use(s)",
            "+        Using hash = System.Security.Cryptography.SHA256.Create()",
            "As System.Security.Cryptography.HashAlgorithm = System.Security.Cryptography.MD5.Create()",
            "Dim hash As System.Security.Cryptography.SHA512 = System.Security.Cryptography.SHA512.Create()",
        })
        {
            Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{text}");
        }
    }

    [Fact]
    public async Task AC140_only_uses_that_keep_their_meaning_are_replaced()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy =>
        {
            var path = copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs");
            File.AppendAllText(path, Code);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        });
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        const string tool = "dotnet_replace_api";
        var file = server.Copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs");
        var before = await File.ReadAllBytesAsync(file, Ct);

        var portability = await server.CallAsync("dotnet_portability", new() { ["maxTokens"] = 8000 });
        Assert.Contains("dotnet_replace_api entries=SHA256Managed", portability, StringComparison.Ordinal);
        Assert.Contains("Obsolete cryptography types", await server.CallAsync("dotnet_legacy_inventory", new() { ["maxTokens"] = 8000 }), StringComparison.Ordinal);

        var preview = await server.CallAsync(tool, new() { ["maxTokens"] = 8000 });
        Assert.Equal(before, await File.ReadAllBytesAsync(file, Ct));
        foreach (var expected in new[]
        {
            "replace 4 use(s) of obsolete types",
            "using (var hash = SHA256.Create())",
            "return System.Security.Cryptography.MD5.Create().ComputeHash(data);",
            "left SHA1Managed, 1 use(s): goes on as another type, and the code asks for the exact type at Legacy.Core/Orders/OrderCalculator.cs:50",
            "using (var random = RandomNumberGenerator.Create())",
            "Take(SHA512.Create());",
            "left SHA384Managed",
            "left SHA256CryptoServiceProvider, 1 use(s): its variable is tested for its type",
            "left SHA1CryptoServiceProvider, 1 use(s): its variable is tested for its type",
            "declare it Aes, then call again",
            "created with an initializer",
        })
        {
            Assert.True(preview.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{preview}");
        }

        Assert.DoesNotContain("RijndaelManaged,", preview, StringComparison.Ordinal);

        var one = await server.CallAsync(tool, new() { ["scope"] = "Legacy.Core/Orders/OrderCalculator.cs", ["entries"] = "sha512managed", ["apply"] = true });
        Assert.Contains("no errors or warnings introduced", one, StringComparison.Ordinal);
        var written = await File.ReadAllTextAsync(file, Ct);
        Assert.Contains("Take(SHA512.Create());", written, StringComparison.Ordinal);
        Assert.Contains("new SHA256Managed()", written, StringComparison.Ordinal);

        var (isError, text) = await server.Harness!.CallAsync(tool, new() { ["entries"] = "RijndaelManaged" }, Ct);
        Assert.True(isError);
        Assert.Contains("No entry 'RijndaelManaged'", text, StringComparison.Ordinal);
    }

    /// <summary>Review 13: what the code asks of the object later, outside the statement that makes it.</summary>
    [Theory]
    [InlineData("HashAlgorithm h = new SHA256Managed(); var m = (SHA256Managed)h; m.Dispose();", false, "asks for the exact type at ")]
    [InlineData("HashAlgorithm h = new SHA1Managed(); var same = (h as SHA1Managed) != null; h.Dispose();", false, "asks for the exact type at ")]
    [InlineData("HashAlgorithm h = new SHA256CryptoServiceProvider(); var same = Other(h) is SHA256Managed;", false, "asks for the exact type at ")]
    [InlineData("var all = System.Linq.Enumerable.OfType<SHA512Managed>(new object[] { new SHA512Managed() });", false, "goes on as object")]
    [InlineData("HashAlgorithm h = Other(new SHA384Managed()); var name = h.GetType().Name;", false, "asks for the exact type at ")]
    [InlineData("dynamic h = new SHA256Managed(); Pick(h);", false, "converted to dynamic")]
    [InlineData("Other(new /* keep */ SHA256Managed());", false, "a comment stands inside")]
    [InlineData("var h = new SHA256Managed(); var n = nameof(h); h.ComputeHash(new byte[1]);", true, "SHA256.Create()")]
    [InlineData("Other(new SHA256Managed()); Other(new MD5CryptoServiceProvider()); var t = typeof(MD5CryptoServiceProvider);", true, "Other(SHA256.Create())")]
    [InlineData("Other(new SHA256Managed());", true, "1 of the new objects go on as a base type")]
    [InlineData("object o = new MD5CryptoServiceProvider(); Pick(o);", false, "goes on as object")]
    [InlineData("var h = new SHA512Managed(); object o = h; Pick(o);", false, "goes on as object")]
    [InlineData("System.IDisposable h = new SHA1Managed(); h.Dispose();", false, "goes on as IDisposable")]
    [InlineData("HashAlgorithm h = new SHA512CryptoServiceProvider(); var s = $\"{h}\";", false, "its variable is tested for its type")]
    [InlineData("ICryptoTransform t = new SHA1Managed(); Ask.Name(t);", false, "asks for the exact type at Ask.cs:1")]
    [InlineData("System.Linq.Expressions.Expression<System.Func<HashAlgorithm>> e = () => new SHA512Managed();", false, "in an expression tree")]
    [InlineData("var h = new SHA256Managed(); if (h != null) { h.Dispose(); }", true, "SHA256.Create()")]
    public async Task AC140_an_object_the_code_asks_for_its_type_is_left(string body, bool replaced, string expected)
    {
        await using var server = await OneFileAsync(body);
        var (isError, text) = await server.CallAsync("dotnet_replace_api", new() { ["maxTokens"] = 6000 }, Ct);
        Assert.False(isError, text);
        Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{text}");
        Assert.True(replaced != text.Contains("replace 0 use(s)", StringComparison.Ordinal), text);
    }

    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private async Task<McpHarness> OneFileAsync(string body)
    {
        File.WriteAllText(_directory.PathOf("One.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(_directory.PathOf("One.cs"), $$"""
            using System.Security.Cryptography;
            public static class One
            {
                public static void Run() { {{body}} }
                private static HashAlgorithm Other(HashAlgorithm hash) => hash;
                private static void Pick(object hash) { }
            }
            """);
        if (body.Contains("Ask.", StringComparison.Ordinal))
        {
            File.WriteAllText(_directory.PathOf("Ask.cs"), "public static class Ask { public static string Name(System.Security.Cryptography.ICryptoTransform t) => t.GetType().Name; }");
        }

        var restore = await new LocalProcessRunner().RunAsync(new ProcessSpec("dotnet", ["restore"], _directory.PathOf("."), TimeSpan.FromMinutes(2)), Ct);
        Assert.True(restore.ExitCode == 0, restore.StandardOutput);
        return await McpHarness.StartAsync(_directory.PathOf("."), Ct);
    }
}
