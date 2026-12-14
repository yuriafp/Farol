using Farol.Engine.Refactoring;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 005, slice 2: a new argument written into a call from the other language is noted only when it may read differently there.</summary>
public sealed class ChangeSignatureValueTests
{
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("-1.5")]
    [InlineData("\"EUR\"")]
    [InlineData("orderId")]
    [InlineData("Settings.Default.Rate")]
    public void Values_that_read_the_same_in_csharp_and_visual_basic_are_not_noted(string value)
    {
        Assert.True(ChangeSignatureRefactoring.ReadsTheSame(value, LanguageNames.VisualBasic));
        Assert.True(ChangeSignatureRefactoring.ReadsTheSame(value, LanguageNames.CSharp));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("Nothing")]
    [InlineData("True")]
    [InlineData("0m")]
    [InlineData("0D")]
    [InlineData("\"a\\n\"")]
    [InlineData("$\"{x}\"")]
    [InlineData("x => x")]
    [InlineData("a ? b : c")]
    [InlineData("new Order()")]
    [InlineData("this.Rate")]
    [InlineData("")]
    public void Values_that_may_read_differently_are_noted(string value)
    {
        Assert.False(ChangeSignatureRefactoring.ReadsTheSame(value, LanguageNames.VisualBasic));
    }
}
