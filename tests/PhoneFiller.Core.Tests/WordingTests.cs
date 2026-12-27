using PhoneFiller.Core;

namespace PhoneFiller.Core.Tests;

public class WordingTests
{
    [Theory]
    [InlineData(0, "0 songs")]
    [InlineData(1, "1 song")]
    [InlineData(2, "2 songs")]
    public void Counts_are_singular_only_for_one(int n, string expected) => Assert.Equal(expected, Wording.Count(n, "song"));
}
