using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>What names and descriptions may hold. Unusual characters are written as escapes, so they can be seen here.</summary>
public class TextPolicyTests
{
    /// <summary>Text no name may hold, whatever it names.</summary>
    public static readonly TheoryData<string> BadInAnyName = new()
    {
        "Jan\rNov\u00e1k",
        "Jan\nNov\u00e1k",
        "Jan\r\nNov\u00e1k",
        "Jan\tNov\u00e1k",
        "Jan\0Nov\u00e1k",
        "Jan\u001b[31mNov\u00e1k", // colours a terminal
        "Jan\u009b31mNov\u00e1k", // the same in one character
        "Jan\u007fNov\u00e1k",
        "Jan\u0085Nov\u00e1k", // next line
        "Jan\u2028Nov\u00e1k",
        "Jan\u2029Nov\u00e1k",
        "Jan\u202eNov\u00e1k", // right-to-left override
        "Jan\u202aNov\u00e1k",
        "Jan\u2066Nov\u00e1k", // isolate
        "Jan\u2069Nov\u00e1k",
        "\u202e"
    };

    /// <summary>Names people and machines really have, and markup, which is the page's business to escape.</summary>
    public static readonly TheoryData<string> Good = new()
    {
        "P\u0159\u00ed\u0161 \u017dlu\u0165ou\u010dk\u00fd-K\u016f\u0148",
        "O'Brien",
        "D\u2019Angelo",
        "Mary \"Molly\" Smith; Jr. & co.",
        "\u0639\u0644\u06cc\u200c\u0631\u0636\u0627", // Persian Ali-Reza, with a zero-width non-joiner
        "\u0645\u062d\u0645\u062f \u0639\u0628\u062f \u0627\u0644\u0644\u0647",
        "\u0915\u094d\u200d\u0937", // Hindi, with a zero-width joiner
        "\u738b\u5c0f\u660e",
        "\U00020bb7\u91ce\u5bb6", // a surname with a character outside the basic plane
        "\U0001f994 hedgehog",
        "\U0001f469\u200d\U0001f4bb\ufe0f", // an emoji made of several, held together by a joiner
        "<img src=x onerror=alert(1)>",
        "'; DROP TABLE users; --"
    };

    [Theory]
    [MemberData(nameof(BadInAnyName))]
    public void ControlCharactersLineBreaksAndDirectionChanges_AreRefusedInEveryName(string text)
    {
        Assert.NotNull(TextPolicy.CheckName("Name", TextPolicy.Normalize(text), 100));
        Assert.StartsWith("First name", TextPolicy.CheckPersonNames(TextPolicy.Normalize(text), null, null));
        Assert.StartsWith("Middle name", TextPolicy.CheckPersonNames("Jan", TextPolicy.Normalize(text), null));
        Assert.StartsWith("Last name", TextPolicy.CheckPersonNames("Jan", null, TextPolicy.Normalize(text)));
        Assert.StartsWith("Group name", TextPolicy.CheckGroup(TextPolicy.Normalize(text), null));
        Assert.StartsWith("Server name", TextPolicy.CheckServer(TextPolicy.Normalize(text), null));
    }

    [Theory]
    [MemberData(nameof(Good))]
    public void NamesInAnyScript_AreAcceptedAsTheyAre(string text)
    {
        Assert.Equal(text, TextPolicy.Normalize(text));
        Assert.Null(TextPolicy.CheckPersonNames(text, text, text));
        Assert.Null(TextPolicy.CheckGroup(text, text));
        Assert.Null(TextPolicy.CheckServer(text, text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    [InlineData("\u200b\u200c\u200d")] // zero-width characters
    [InlineData("\ufeff")]
    [InlineData(" \u200e\u00a0\u2060 ")]
    [InlineData("\u3164")] // drawn as a space, though it counts as a letter
    [InlineData("\u2800\ufe0f")]
    public void TextThatCannotBeSeen_IsNoText(string? text)
    {
        Assert.Null(TextPolicy.Normalize(text));
        Assert.Equal("Group name is required.", TextPolicy.CheckGroup(text, null));
        Assert.Equal("Server name is required.", TextPolicy.CheckServer(text, null));
        Assert.Equal("Name is required.", TextPolicy.CheckName("Name", text, 100));
    }

    // Not theory data, which the test runner would repair on the way.
    [Fact]
    public void HalfOfATwoUnitCharacter_IsRefusedEverywhere()
    {
        foreach (var text in new[] { "Jan\ud83e", "\udd94Jan", "a\ud800b", "\ud800" })
        {
            Assert.Equal("Name contains a broken character.", TextPolicy.CheckName("Name", TextPolicy.Normalize(text), 100));
            Assert.Equal("Description contains a broken character.", TextPolicy.CheckDescription(TextPolicy.Normalize(text)));
        }
    }

    [Fact]
    public void MissingPersonNamesAndDescriptions_AreFine()
    {
        Assert.Null(TextPolicy.CheckPersonNames(null, null, null));
        Assert.Null(TextPolicy.CheckDescription(null));
    }

    [Fact]
    public void WhiteSpaceAround_IsRemoved_AndTextNotNormalizedFirstIsRefused()
    {
        Assert.Equal("Jan", TextPolicy.Normalize("  Jan\r\n"));

        // What is checked is what gets stored, so a caller that forgets to normalize stores no line break.
        Assert.NotNull(TextPolicy.CheckName("Name", "Jan\r\n", 100));
    }

    [Fact]
    public void Lengths_AreAcceptedUpToTheLimitAndNoFurther()
    {
        static string Text(int length) => new('\u017e', length);

        Assert.Null(TextPolicy.CheckPersonNames(Text(100), Text(100), Text(100)));
        Assert.Equal("First name must not exceed 100 characters.", TextPolicy.CheckPersonNames(Text(101), null, null));
        Assert.Equal("Middle name must not exceed 100 characters.", TextPolicy.CheckPersonNames(null, Text(101), null));
        Assert.Equal("Last name must not exceed 100 characters.", TextPolicy.CheckPersonNames(null, null, Text(101)));
        Assert.Null(TextPolicy.CheckGroup(Text(64), Text(500)));
        Assert.Equal("Group name must not exceed 64 characters.", TextPolicy.CheckGroup(Text(65), null));
        Assert.Equal("Description must not exceed 500 characters.", TextPolicy.CheckGroup("g", Text(501)));
        Assert.Null(TextPolicy.CheckServer(Text(100), Text(500)));
        Assert.Equal("Server name must not exceed 100 characters.", TextPolicy.CheckServer(Text(101), null));
        Assert.Equal("Description must not exceed 500 characters.", TextPolicy.CheckServer("s", Text(501)));
    }

    [Theory]
    [InlineData("first line\nsecond line")]
    [InlineData("first line\r\n\r\n\tindented")]
    [InlineData("<script>alert(1)</script>")]
    public void Descriptions_MayHaveLinesAndTabs(string text)
    {
        Assert.Null(TextPolicy.CheckDescription(text));
    }

    [Theory]
    [InlineData("overwritten\rby this")]
    [InlineData("ends with\r")]
    [InlineData("nul\0")]
    [InlineData("\u001b]0;title\u0007")]
    [InlineData("a\u2028b")]
    [InlineData("a\u202eb")]
    [InlineData("a\u2067b")]
    public void Descriptions_RefuseEverythingElseNamesDo(string text)
    {
        Assert.StartsWith("Description", TextPolicy.CheckDescription(text));
    }
}
