using GeneralUpdate.Drivelution.Core.Utilities;
using GeneralUpdate.Drivelution.Abstractions.Models;

namespace DrivelutionTest.Utilities;

/// <summary>
/// Tests for VersionComparer utility class.
/// Validates semantic versioning comparison functionality.
/// </summary>
public class VersionComparerTests
{
    /// <summary>
    /// Tests that Compare returns 0 for equal versions.
    /// </summary>
    [Fact]
    public void Compare_WithEqualVersions_ReturnsZero()
    {
        // Act
        var result = VersionComparer.Compare("1.0.0", "1.0.0");

        // Assert
        Assert.Equal(0, result);
    }

    /// <summary>
    /// Tests that Compare returns 1 when first version is greater.
    /// </summary>
    [Fact]
    public void Compare_WithGreaterFirstVersion_ReturnsOne()
    {
        // Act
        var result = VersionComparer.Compare("2.0.0", "1.0.0");

        // Assert
        Assert.Equal(1, result);
    }

    /// <summary>
    /// Tests that Compare returns -1 when first version is less.
    /// </summary>
    [Fact]
    public void Compare_WithLesserFirstVersion_ReturnsNegativeOne()
    {
        // Act
        var result = VersionComparer.Compare("1.0.0", "2.0.0");

        // Assert
        Assert.Equal(-1, result);
    }

    /// <summary>
    /// Tests version comparison with minor version differences.
    /// </summary>
    [Fact]
    public void Compare_WithMinorVersionDifference_ReturnsCorrectResult()
    {
        // Assert
        Assert.True(VersionComparer.Compare("1.1.0", "1.0.0") > 0);
        Assert.True(VersionComparer.Compare("1.0.0", "1.1.0") < 0);
    }

    /// <summary>
    /// Tests version comparison with patch version differences.
    /// </summary>
    [Fact]
    public void Compare_WithPatchVersionDifference_ReturnsCorrectResult()
    {
        // Assert
        Assert.True(VersionComparer.Compare("1.0.1", "1.0.0") > 0);
        Assert.True(VersionComparer.Compare("1.0.0", "1.0.1") < 0);
    }

    /// <summary>
    /// Tests that version without prerelease is greater than version with prerelease.
    /// </summary>
    [Fact]
    public void Compare_ReleaseVersionIsGreaterThanPrerelease()
    {
        // Act
        var result = VersionComparer.Compare("1.0.0", "1.0.0-alpha");

        // Assert
        Assert.True(result > 0);
    }

    /// <summary>
    /// Tests prerelease version comparison.
    /// </summary>
    [Fact]
    public void Compare_WithPrereleaseVersions_ComparesCorrectly()
    {
        // Assert
        Assert.True(VersionComparer.Compare("1.0.0-beta", "1.0.0-alpha") > 0);
        Assert.True(VersionComparer.Compare("1.0.0-alpha.2", "1.0.0-alpha.1") > 0);
    }

    /// <summary>
    /// Tests IsGreaterThan method.
    /// </summary>
    [Fact]
    public void IsGreaterThan_WithGreaterVersion_ReturnsTrue()
    {
        // Act
        var result = VersionComparer.IsGreaterThan("2.0.0", "1.0.0");

        // Assert
        Assert.True(result);
    }

    /// <summary>
    /// Tests IsGreaterThan method with lesser version.
    /// </summary>
    [Fact]
    public void IsGreaterThan_WithLesserVersion_ReturnsFalse()
    {
        // Act
        var result = VersionComparer.IsGreaterThan("1.0.0", "2.0.0");

        // Assert
        Assert.False(result);
    }

    /// <summary>
    /// Tests IsLessThan method.
    /// </summary>
    [Fact]
    public void IsLessThan_WithLesserVersion_ReturnsTrue()
    {
        // Act
        var result = VersionComparer.IsLessThan("1.0.0", "2.0.0");

        // Assert
        Assert.True(result);
    }

    /// <summary>
    /// Tests IsLessThan method with greater version.
    /// </summary>
    [Fact]
    public void IsLessThan_WithGreaterVersion_ReturnsFalse()
    {
        // Act
        var result = VersionComparer.IsLessThan("2.0.0", "1.0.0");

        // Assert
        Assert.False(result);
    }

    /// <summary>
    /// Tests IsEqual method.
    /// </summary>
    [Fact]
    public void IsEqual_WithEqualVersions_ReturnsTrue()
    {
        // Act
        var result = VersionComparer.IsEqual("1.0.0", "1.0.0");

        // Assert
        Assert.True(result);
    }

    /// <summary>
    /// Tests IsEqual method with different versions.
    /// </summary>
    [Fact]
    public void IsEqual_WithDifferentVersions_ReturnsFalse()
    {
        // Act
        var result = VersionComparer.IsEqual("1.0.0", "1.0.1");

        // Assert
        Assert.False(result);
    }

    /// <summary>
    /// Tests IsValidSemVer with valid versions.
    /// </summary>
    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.0.0-alpha")]
    [InlineData("1.0.0-alpha.1")]
    [InlineData("1.0.0+20130313144700")]
    [InlineData("1.0.0-beta+exp.sha.5114f85")]
    [InlineData("10.20.30")]
    public void IsValidSemVer_WithValidVersions_ReturnsTrue(string version)
    {
        // Act
        var result = VersionComparer.IsValidSemVer(version);

        // Assert
        Assert.True(result);
    }

    /// <summary>
    /// Tests that very large version numbers (beyond int.MaxValue) are handled gracefully.
    /// The aligned <see cref="Semver"/> uses int for version components, so values
    /// exceeding int.MaxValue (~2.1e9) are treated as invalid and Compare returns 0.
    /// </summary>
    [Fact]
    public void Compare_VeryLargeNumbers_AreInvalid()
    {
        // These values exceed int.MaxValue (2147483647) so they are invalid
        // in the aligned Semver implementation. Compare returns 0 for invalid pairs.
        var result1 = VersionComparer.Compare("999999999999.0.0", "999999999998.0.0");
        Assert.Equal(0, result1);

        var result2 = VersionComparer.Compare("999999999999.0.0", "999999999999.0.0");
        Assert.Equal(0, result2);

        var result3 = VersionComparer.Compare("999999999999.0.0", "0.999999999999.0");
        Assert.Equal(0, result3);
    }

    /// <summary>
    /// Tests prerelease comparison with very large numeric prerelease identifiers.
    /// These are valid per SemVer 2.0 — prerelease identifiers are compared as long.
    /// </summary>
    [Fact]
    public void Compare_PrereleaseWithLargeNumbers_ComparesCorrectly()
    {
        // Prerelease "999999999999" > "0" (both fit in long)
        var result = VersionComparer.Compare("1.0.0-999999999999", "1.0.0-0");
        Assert.True(result > 0);
    }

    /// <summary>
    /// Tests IsValidSemVer with invalid versions.
    /// Note: "1.0.0.0" is now accepted as a legacy 4-part format (see <see cref="Semver.IsValid"/>).
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("1")]
    [InlineData("1.0")]
    [InlineData("v1.0.0")]
    [InlineData("01.0.0")]
    public void IsValidSemVer_WithInvalidVersions_ReturnsFalse(string version)
    {
        // Act
        var result = VersionComparer.IsValidSemVer(version);

        // Assert
        Assert.False(result);
    }

    /// <summary>
    /// Tests Compare returns 0 for null/empty/whitespace inputs via Semver.Compare fallback.
    /// </summary>
    [Fact]
    public void Compare_WithNullOrEmptyVersion_ReturnsZeroOrFallback()
    {
        // Semver.Compare returns 0 when both are null/empty, -1 for (null, "1.0.0"),
        // and 0 for invalid pairs (silent fallback).
        Assert.Equal(0, VersionComparer.Compare("", ""));
        Assert.Equal(-1, VersionComparer.Compare("", "1.0.0"));
        Assert.Equal(1, VersionComparer.Compare("1.0.0", ""));
        // null treated as empty
        Assert.Equal(-1, VersionComparer.Compare(null!, "1.0.0"));
    }

    /// <summary>
    /// Tests Compare returns 0 for invalid format (not FormatException) via Semver.Compare.
    /// </summary>
    [Fact]
    public void Compare_WithInvalidFormat_ReturnsZero()
    {
        // Semver.Compare returns 0 when either version is not parseable.
        Assert.Equal(0, VersionComparer.Compare("invalid", "1.0.0"));
        Assert.Equal(0, VersionComparer.Compare("1.0.0", "v1.0.0"));
    }

    /// <summary>
    /// Tests complex prerelease version comparison scenarios.
    /// </summary>
    [Fact]
    public void Compare_WithComplexPrereleaseVersions_ComparesCorrectly()
    {
        // Arrange & Act & Assert
        Assert.True(VersionComparer.Compare("1.0.0-rc.1", "1.0.0-beta.11") > 0);
        Assert.True(VersionComparer.Compare("1.0.0-rc.1", "1.0.0-rc.0") > 0);
        Assert.True(VersionComparer.Compare("1.0.0-alpha.beta", "1.0.0-alpha.1") > 0); // alphanumeric > numeric
        Assert.True(VersionComparer.Compare("1.0.0-alpha", "1.0.0-alpha.1") < 0); // shorter < longer
    }

    /// <summary>
    /// Tests that build metadata is ignored in comparison.
    /// </summary>
    [Fact]
    public void Compare_IgnoresBuildMetadata()
    {
        // Act
        var result = VersionComparer.Compare("1.0.0+build1", "1.0.0+build2");

        // Assert
        Assert.Equal(0, result);
    }

    /// <summary>
    /// Tests version comparison with various real-world scenarios.
    /// </summary>
    [Theory]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("2.0.0", "1.9.9", 1)]
    [InlineData("1.0.0", "1.0.1", -1)]
    [InlineData("1.1.0", "1.0.9", 1)]
    [InlineData("1.0.0", "1.0.0-rc.1", 1)]
    [InlineData("1.0.0-rc.2", "1.0.0-rc.1", 1)]
    public void Compare_RealWorldScenarios_ReturnsExpectedResult(string version1, string version2, int expected)
    {
        // Act
        var result = VersionComparer.Compare(version1, version2);

        // Assert
        Assert.Equal(Math.Sign(expected), Math.Sign(result));
    }
}

/// <summary>
/// Tests for RestartHelper utility class.
/// Validates restart handling functionality.
/// </summary>
public class RestartHelperTests
{
    /// <summary>
    /// Tests that IsRestartRequired returns false for None mode.
    /// </summary>
    [Fact]
    public void IsRestartRequired_WithNoneMode_ReturnsFalse()
    {
        // Act
        var result = RestartHelper.IsRestartRequired(RestartMode.None);

        // Assert
        Assert.False(result);
    }

    /// <summary>
    /// Tests that IsRestartRequired returns true for non-None modes.
    /// </summary>
    [Theory]
    [InlineData(RestartMode.Prompt)]
    [InlineData(RestartMode.Delayed)]
    [InlineData(RestartMode.Immediate)]
    public void IsRestartRequired_WithRestartModes_ReturnsTrue(RestartMode mode)
    {
        // Act
        var result = RestartHelper.IsRestartRequired(mode);

        // Assert
        Assert.True(result);
    }

    /// <summary>
    /// Tests that HandleRestartAsync with None mode returns true (nothing to do).
    /// </summary>
    [Fact]
    public async Task HandleRestartAsync_WithNoneMode_ReturnsTrue()
    {
        // Act
        var result = await RestartHelper.HandleRestartAsync(RestartMode.None, restartCallback: null);

        // Assert
        Assert.True(result);
    }

    /// <summary>
    /// Tests that HandleRestartAsync Prompt mode without a prompt callback returns false.
    /// </summary>
    [Fact]
    public async Task HandleRestartAsync_WithPromptMode_NoCallback_ReturnsFalse()
    {
        // Act
        var result = await RestartHelper.HandleRestartAsync(RestartMode.Prompt, restartCallback: null);

        // Assert
        Assert.False(result); // No prompt callback configured
    }

    /// <summary>
    /// Tests that HandleRestartAsync Prompt mode forwards the message to the prompt callback.
    /// </summary>
    [Fact]
    public async Task HandleRestartAsync_WithPromptMode_CallbackReceivesMessage()
    {
        // Arrange
        string? receivedMessage = null;
        var result = await RestartHelper.HandleRestartAsync(
            RestartMode.Prompt,
            restartCallback: null,
            promptCallback: message =>
            {
                receivedMessage = message;
                return Task.FromResult(true);
            },
            message: "Custom restart message");

        // Assert
        Assert.True(result);
        Assert.Equal("Custom restart message", receivedMessage);
    }

    /// <summary>
    /// Tests that HandleRestartAsync Delayed mode waits for the configured delay then invokes
    /// the restart callback with the delay seconds.
    /// </summary>
    [Fact]
    public async Task HandleRestartAsync_WithDelayedMode_InvokesCallbackAfterDelay()
    {
        // Arrange
        int? receivedDelay = null;
        var result = await RestartHelper.HandleRestartAsync(
            RestartMode.Delayed,
            restartCallback: (delaySeconds, ct) =>
            {
                receivedDelay = delaySeconds;
                return Task.FromResult(true);
            },
            delaySeconds: 1);

        // Assert
        Assert.True(result);
        Assert.Equal(1, receivedDelay);
    }

    /// <summary>
    /// Tests that HandleRestartAsync Immediate mode invokes the restart callback with zero delay.
    /// </summary>
    [Fact]
    public async Task HandleRestartAsync_WithImmediateMode_InvokesCallback()
    {
        // Arrange
        var called = false;
        int? receivedDelay = null;
        var result = await RestartHelper.HandleRestartAsync(
            RestartMode.Immediate,
            restartCallback: (delaySeconds, ct) =>
            {
                called = true;
                receivedDelay = delaySeconds;
                return Task.FromResult(true);
            });

        // Assert
        Assert.True(result);
        Assert.True(called);
        Assert.Equal(0, receivedDelay);
    }

    /// <summary>
    /// Tests that RestartHelper methods are callable without throwing exceptions
    /// in non-privileged test environment (actual restart will fail due to permissions).
    /// Note: We cannot actually restart the system during tests.
    /// </summary>
    [Fact]
    public void RestartHelper_PublicMethods_AreCallable()
    {
        // This test documents that the RestartHelper class and its public methods exist
        // and are callable. Actual restart functionality cannot be safely tested in unit tests.
        // Act & Assert
        Assert.True(RestartHelper.IsRestartRequired(RestartMode.None) == false);
        Assert.True(RestartHelper.IsRestartRequired(RestartMode.Prompt) == true);
    }
}
