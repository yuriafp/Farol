using System.Text;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Engine.CodeActions;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Applying an edit across files writes all of it or none of it.</summary>
public sealed class CodeActionEditorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("farol-apply-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task A_failed_write_puts_back_the_files_already_written()
    {
        var ct = TestContext.Current.CancellationToken;
        var written = Path.Combine(_root, "Cart.cs");
        File.WriteAllText(written, "class Cart { }");
        // A folder where the second file goes: the write fails after the first file is written.
        var blocked = Path.Combine(_root, "Order.cs");
        Directory.CreateDirectory(blocked);
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        FileEdit[] files =
        [
            new(written, "class Cart { }", "class Basket { }", encoding, "Shop", InSdkStyleProject: true),
            new(blocked, null, "class Order { }", encoding, "Shop", InSdkStyleProject: true),
        ];

        var error = await Assert.ThrowsAsync<FarolException>(() => CodeActionEditor.ApplyAsync(files, new PathSandbox(_root), ct));

        Assert.Equal(ErrorCodes.WriteFailed, error.Code);
        Assert.Contains("put back as they were", error.Message, StringComparison.Ordinal);
        Assert.Equal("class Cart { }", File.ReadAllText(written));
    }
}
