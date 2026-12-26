using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public class EmailPolicyTests
{
    [Theory]
    [InlineData("jan@example.com")]
    [InlineData("jan.novak+panel@mail.example.co.uk")]
    [InlineData("o'brien@example.com")]
    [InlineData("user_name-1=x@example.com")]
    [InlineData("double..dot.@example.com")] // against the standard, but some providers gave out such addresses
    [InlineData("admin@localhost")]
    [InlineData("jan@xn--pklad-zsa96e.cz")]
    [InlineData("ji\u0159\u00ed@p\u0159\u00edklad.cz")]
    [InlineData("\u7528\u6237@\u4f8b\u5b50.\u5e7f\u544a")]
    [InlineData("\u0938\u0902\u092a\u0930\u094d\u0915@\u0921\u093e\u091f\u093e\u092e\u0947\u0932.\u092d\u093e\u0930\u0924")] // Hindi, with combining marks
    [InlineData("\u0639\u0644\u06cc\u200c\u0631\u0636\u0627@\u0645\u062b\u0627\u0644.\u0627\u06cc\u0631\u0627\u0646")] // Persian, with a non-joiner
    [InlineData("paral\u00b7lel@paral\u00b7lel.cat")]
    [InlineData("i@\u2764.ws")]
    public void PlainAndInternationalAddresses_AreAccepted(string email)
    {
        Assert.Null(EmailPolicy.Check(email));
    }

    [Theory]
    // More than one address, or something around it.
    [InlineData("Jan Nov\u00e1k <jan@example.com>")]
    [InlineData("<jan@example.com>")]
    [InlineData("jan@example.com,eva@example.com")]
    [InlineData("jan@example.com, eva@example.com")]
    [InlineData("jan@example.com;eva@example.com")]
    [InlineData("jan@example.com eva@example.com")]
    [InlineData("jan@example.com@example.org")]
    [InlineData("jan(comment)@example.com")]
    [InlineData("jan@example.com (comment)")]
    [InlineData("mailto:jan@example.com")]
    [InlineData("\"jan@home\"@example.com")]
    // Lines and characters that would add a header or hide something.
    [InlineData("jan@example.com\r\nBcc: eva@example.com")]
    [InlineData("jan@example.com\nBcc:eva@example.com")]
    [InlineData("jan\r\n@example.com")]
    [InlineData("jan@example.com\r\n")]
    [InlineData("jan@example.com\0")]
    [InlineData("jan@exam\u001bple.com")]
    [InlineData("jan@example\u2028.com")]
    [InlineData("\u202ejan@example.com")]
    [InlineData("jan\u200b@example.com")] // zero-width space
    [InlineData("jan@example.com\ufeff")]
    [InlineData("jan\u00a0@example.com")]
    [InlineData("jan\uff20example.com")] // full-width @
    [InlineData("jan\uff0ceva@example.com")] // full-width comma
    // Not an address.
    [InlineData("jan")]
    [InlineData("jan@")]
    [InlineData("@example.com")]
    [InlineData("@")]
    [InlineData("jan@.com")]
    [InlineData("jan@example..com")]
    [InlineData("jan@example.com.")]
    [InlineData("jan@-example.com")]
    [InlineData("jan@example-.com")]
    [InlineData("jan@exam_ple.com")]
    [InlineData("jan@[192.0.2.1]")]
    [InlineData("<img src=x onerror=alert(1)>@example.com")]
    public void AnythingButOnePlainAddress_IsRefused(string email)
    {
        Assert.Equal("E-mail must be one address, such as name@example.com.", EmailPolicy.Check(email));
    }

    // Not theory data, which the test runner would repair on the way.
    [Fact]
    public void HalfOfATwoUnitCharacter_IsRefused()
    {
        Assert.NotNull(EmailPolicy.Check("jan\ud83e@example.com"));
        Assert.NotNull(EmailPolicy.Check("jan@ex\udd94ample.com"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("\u200b")]
    public void AMissingAddress_IsRefused(string? email)
    {
        Assert.Equal("E-mail is required.", EmailPolicy.Check(email));
    }

    [Fact]
    public void Length_IsAcceptedUpToTheLimitAndNoFurther()
    {
        // Host names have at most 63 characters between two dots.
        var domain = string.Join('.', Enumerable.Repeat(new string('d', 63), 3));
        var longest = new string('a', EmailPolicy.MaxLength - 1 - domain.Length) + "@" + domain;

        Assert.Equal(254, longest.Length);
        Assert.Null(EmailPolicy.Check(longest));
        Assert.Equal("E-mail must not exceed 254 characters.", EmailPolicy.Check("a" + longest));
        Assert.NotNull(EmailPolicy.Check("jan@" + new string('d', 64) + ".com"));
    }
}
