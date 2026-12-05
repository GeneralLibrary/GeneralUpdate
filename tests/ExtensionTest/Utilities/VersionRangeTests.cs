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


    [Theory]
    [InlineData("dep@>=1.0.0 <=0.5.0")] // inverted interval: syntactically valid, empty range
    public void TryParse_倒置区间_语法有效但为空(string input)
    {
        // An inverted range is a parseable, empty range — a dependency on it can never be
        // satisfied, which is what dependency resolution then reports.
        Assert.True(DependencyRef.TryParse(input, out var reference));
        Assert.NotNull(reference!.Range);
        Assert.False(reference.Range.IsSatisfiedBy("0.5.0"));
        Assert.False(reference.Range.IsSatisfiedBy("1.0.0"));
    }

    [Theory]
    [InlineData("1.0.0", ">=2.0.0 1.0.0", false)]      // accumulation used to widen: accepted 1.0.0
    [InlineData("1.5.0", ">=2.0.0 1.0.0", false)]      // intersection: (2.0.0,∞) ∩ (-∞,1.0.0] is empty
    [InlineData("2.0.0", ">=2.0.0 1.0.0", false)]      // the lower bound survives
    [InlineData("1.0.0", "1.0.0 1.0.0", true)]         // two exact comparators agree
    [InlineData("2.0.0", "^1.2.3 ^1.4.0", false)]      // carets intersect: [1.4.0, 2.0.0)
    [InlineData("1.5.0", "^1.2.3 ^1.4.0", true)]       // inside the intersection
    [InlineData("1.3.0", "^1.2.3 ^1.4.0", false)]      // below the narrowed lower bound
    [InlineData("1.2.5", "~1.2.3 ~1.2.8", false)]      // tildes intersect: [1.2.8, 1.3.0)
    [InlineData("1.2.8", "~1.2.3 ~1.2.8", true)]       // order does not matter
    [InlineData("1.9.9", ">=1.0.0 <2.0.0 >=1.5.0", true)]
    [InlineData("1.4.0", ">=1.0.0 <2.0.0 >=1.5.0", false)]
    public void TryParse_多个比较器按交集计算(string version, string rangeText, bool expected)
    {
        // The review's case: ">=2.0.0 1.0.0" accepted 1.0.0 because a later comparator
        // widened the accumulated interval instead of intersecting it. Every comparator
        // narrows now; incompatible ones leave an interval no version can satisfy.
        Assert.True(VersionRange.TryParse(rangeText, out var range), $"failed to parse '{rangeText}'");
        Assert.Equal(expected, range!.IsSatisfiedBy(version));
    }

    [Theory]
    [InlineData("1.0.0", ">=2.0.0 1.0.0")]                        // disjoint interval — either comparator order
    [InlineData("1.0.0", "1.0.0 >=2.0.0")]                        // order reversed
    [InlineData("1.0.0", ">3.0.0 <1.0.0")]
    [InlineData("1.0.0", "<1.0.0 >3.0.0")]                        // order reversed
    [InlineData("1.2.0", "^2.0.0 ^1.0.0")]                        // disjoint caret windows
    [InlineData("1.2.0", "^1.0.0 ^2.0.0")]                        // order reversed
    [InlineData("1.0.0", "<1.0.0 1.0.0")]                         // an exact match against an excluded bound
    [InlineData("1.0.0", "1.0.0 <1.0.0")]                         // order reversed
    [InlineData("1.0.0", "<1.0.0 <=1.0.0 >=1.0.0 >1.0.0")]        // contradictory endpoints
    public void TryParse_不相容比较器_没有版本能满足(string version, string rangeText)
    {
        // An interval whose bounds crossed (or whose single point is excluded) parses
        // successfully but is empty: no version can ever satisfy it. TryParse returning false —
        // the old behavior — conflated an empty range with a syntax error.
        Assert.True(VersionRange.TryParse(rangeText, out var range), $"failed to parse '{rangeText}'");
        Assert.False(range!.IsSatisfiedBy(version), $"'{version}' must not satisfy '{rangeText}'");
        Assert.False(range.IsSatisfiedBy("9.9.9"));
    }

    [Fact]
    public void TryParse_相容比较器_交集端点正确()
    {
        Assert.True(VersionRange.TryParse(">=1.2.0 <2.0.0 >=1.5.0 <=1.9.0", out var range));
        Assert.False(range!.IsSatisfiedBy("1.2.0"));
        Assert.True(range.IsSatisfiedBy("1.5.0"));
        Assert.True(range.IsSatisfiedBy("1.9.0"));
        Assert.False(range.IsSatisfiedBy("1.9.1"));
        Assert.Equal(">=1.5.0 <=1.9.0", range.ToString());
    }
}