using GeneralUpdate.Extension.Utilities;

namespace ExtensionTest;

public class VersionRangeTests
{
    #region DependencyRef.TryParse

    [Theory]
    [InlineData("dep-id", "dep-id", null)]
    [InlineData("dep-id@1.2.3", "dep-id", "1.2.3")]
    [InlineData("dep-id@^1.2.3", "dep-id", "^1.2.3")]
    [InlineData("dep-id@>=1.2.3", "dep-id", ">=1.2.3")]
    [InlineData("dep-id@*", "dep-id", "*")]
    public void TryParse_合法输入_解析出Id和区间(string input, string expectedId, string? expectedRawRange)
    {
        var ok = DependencyRef.TryParse(input, out var reference);

        Assert.True(ok);
        Assert.NotNull(reference);
        Assert.Equal(expectedId, reference!.Id);
        Assert.Equal(expectedRawRange, reference.RawRange);
        if (expectedRawRange == null)
        {
            Assert.Null(reference.Range);
        }
        else
        {
            Assert.NotNull(reference.Range);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("@1.2.3")]
    [InlineData("dep@not-a-version")]
    [InlineData("dep@>=1.0.0 <=0.5.0")] // inverted interval
    public void TryParse_非法输入_返回False(string input)
    {
        var ok = DependencyRef.TryParse(input, out var reference);
        Assert.False(ok);
        Assert.Null(reference);
    }

    [Fact]
    public void ParseMany_非法项被收集到invalid列表()
    {
        var invalid = new List<string>();
        var refs = DependencyRef.ParseMany(new[] { "a", "b@^1.0.0", "c@bad" }, invalid);

        Assert.Equal(2, refs.Count);
        Assert.Equal(new[] { "c@bad" }, invalid);
    }

    #endregion

    #region Range semantics

    [Theory]
    [InlineData("1.2.3", "1.2.3", true)]
    [InlineData("1.2.4", "1.2.3", false)]   // exact match required
    [InlineData("1.2.3", "=1.2.3", true)]
    [InlineData("1.9.9", "^1.2.3", true)]
    [InlineData("2.0.0", "^1.2.3", false)]  // major lock
    [InlineData("1.2.2", "^1.2.3", false)]  // below min
    [InlineData("0.2.9", "^0.2.3", true)]   // 0.x caret locks the minor
    [InlineData("0.3.0", "^0.2.3", false)]
    [InlineData("0.0.3", "^0.0.3", true)]   // 0.0.x caret locks the patch
    [InlineData("0.0.4", "^0.0.3", false)]
    [InlineData("1.2.9", "~1.2.3", true)]   // tilde locks the minor
    [InlineData("1.3.0", "~1.2.3", false)]
    [InlineData("1.5.0", ">=1.2.3", true)]
    [InlineData("1.2.2", ">=1.2.3", false)]
    [InlineData("1.2.2", "<1.2.3", true)]
    [InlineData("1.2.3", "<=1.2.3", true)]
    [InlineData("1.2.4", "<1.2.3", false)]
    [InlineData("1.0.0", "*", true)]
    [InlineData("1.0.0", ">=1.0.0 <2.0.0", true)]
    [InlineData("2.0.0", ">=1.0.0 <2.0.0", false)]
    [InlineData("1.6.0", ">=1.0.0 <2.0.0, >=1.5.0 <3.0.0", true)]  // all comparators (AND)
    [InlineData("1.4.0", ">=1.0.0 <2.0.0, >=1.5.0 <3.0.0", false)] // fails the second comparator
    [InlineData("1.0.0-beta.1", ">=1.0.0", false)]           // prerelease below release
    [InlineData("2.0.0-beta.1", ">=2.0.0", false)]           // 2.0.0-beta.1 < 2.0.0
    [InlineData("1.2.3-beta.2", "^1.2.3-beta.1", true)]      // prerelease caret
    [InlineData("1.0.0", ">=1.0.0.0", true)]                 // legacy 4-part normalizes
    public void IsSatisfiedBy_区间语义正确(string version, string rangeText, bool expected)
    {
        Assert.True(DependencyRef.TryParse($"dep@{rangeText}", out var reference));
        Assert.Equal(expected, reference!.Range!.IsSatisfiedBy(version));
    }

    [Fact]
    public void IsSatisfiedBy_非法版本_返回False()
    {
        Assert.True(VersionRange.TryParse("^1.0.0", out var range));
        Assert.False(range!.IsSatisfiedBy("garbage"));
        Assert.False(range!.IsSatisfiedBy(null));
    }

    [Fact]
    public void TryParse_空输入返回Any行为()
    {
        Assert.True(VersionRange.TryParse("*", out var range));
        Assert.True(range!.IsSatisfiedBy("1.0.0"));
        Assert.True(range!.IsSatisfiedBy("99.0.0"));
    }

    [Fact]
    public void ToString_往返可读()
    {
        Assert.True(VersionRange.TryParse(">=1.2.3 <2.0.0", out var range));
        Assert.Equal(">=1.2.3 <2.0.0", range!.ToString());
    }

    #endregion
}
