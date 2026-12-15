using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Tests;

public class NumberLimitTests
{
    [Theory]
    [InlineData("169", true)]
    [InlineData("1223123123", true)]
    [InlineData("99999999999999999999999999999999999999999999", true)]
    [InlineData("168", false)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("abc", false)]
    public void Only_numbers_above_the_maximum_are_over(string? text, bool over) => Assert.Equal(over, NumberLimit.IsOver(text, 168));
}
