using Farol.Core.Execution;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>A child process's output is kept up to a size, start and end.</summary>
public sealed class CappedOutputTests
{
    [Fact]
    public void Output_within_the_cap_is_kept_whole()
    {
        var output = new CappedOutput(1000);
        output.Add("first");
        output.Add("second");

        Assert.Equal($"first{Environment.NewLine}second{Environment.NewLine}", output.ToString());
    }

    [Fact]
    public void Output_past_the_cap_keeps_the_start_and_the_end()
    {
        var output = new CappedOutput(100);
        for (var i = 0; i < 1000; i++)
        {
            output.Add($"line {i}");
        }

        var text = output.ToString();
        Assert.StartsWith("line 0" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.EndsWith("line 999" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("lines of output left out", text, StringComparison.Ordinal);
        Assert.True(text.Length < 200, $"kept {text.Length} characters");
    }
}
