using Xunit;

namespace BoosterAI.Tests;

/// <summary>#789: issue numbers are read aloud digit by digit; other numbers are left to the voice.</summary>
public sealed class SpokenIssueNumbersTests
{
    [Theory]
    [InlineData("en", "Booster is working on the sign-in (#4119).", "Booster is working on the sign-in (four one one nine).")]
    [InlineData("en", "Issue 4119 is done.", "Issue four one one nine is done.")]
    [InlineData("en", "issue #4119 and issue number 205", "issue four one one nine and issue number two zero five")]
    [InlineData("en", "Issues 98, 101 and 102 are closed.", "Issues nine eight, one zero one and one zero two are closed.")]
    [InlineData("en", "#781–#784, owner/app#12", "seven eight one–seven eight four, owner/app one two")]
    [InlineData("sv", "Booster arbetar med inloggningen (#4120).", "Booster arbetar med inloggningen (fyra ett två noll).")]
    [InlineData("sv", "Ärende 4119 och ärendena 12 och 13", "Ärende fyra ett ett nio och ärendena ett två och ett tre")]
    [InlineData("sv", "Ärende nr 7.", "Ärende nr sju.")]
    public void IssueNumbersAreSaidDigitByDigit(string language, string text, string said) => Assert.Equal(said, SpokenIssueNumbers.Say(text, language));

    [Theory]
    [InlineData("4732 tests passed, 40 % of 12 issues, version 0.133.0 at 14:30.")]
    [InlineData("Colour #112233ff and C#12, issue 4.1, issues 40 %")]
    [InlineData("4119 filer och 25 ärenden")]
    public void OtherNumbersAreUnchanged(string text)
    {
        Assert.Equal(text, SpokenIssueNumbers.Say(text, "en"));
        Assert.Equal(text, SpokenIssueNumbers.Say(text, "sv"));
    }

    [Fact]
    public void AnAmountAfterAnIssueStaysAnAmount() =>
        Assert.Equal("issue four one one nine and 12 tabs", SpokenIssueNumbers.Say("issue 4119 and 12 tabs", "en"));
}
