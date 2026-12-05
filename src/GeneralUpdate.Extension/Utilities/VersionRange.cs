using System;
using System.Collections.Generic;
using System.Linq;

namespace GeneralUpdate.Extension.Utilities;

/// <summary>
/// A parsed dependency reference of the form <c>id</c> or <c>id@range</c>.
/// Ranges follow a NuGet/Node-style subset:
/// <list type="bullet">
/// <item><c>id</c> / <c>id@*</c> — any version satisfies.</item>
/// <item><c>id@1.2.3</c> / <c>id@=1.2.3</c> — exact version.</item>
/// <item><c>id@^1.2.3</c> — same-major range <c>[1.2.3, 2.0.0)</c>; for <c>0.x</c> versions the major-lock degrades to the minor (<c>^0.2.3 → [0.2.3, 0.3.0)</c>, <c>^0.0.3 → [0.0.3, 0.0.4)</c>).</item>
/// <item><c>id@~1.2.3</c> — same-minor patch range <c>[1.2.3, 1.3.0)</c>.</item>
/// <item><c>id@&gt;=1.2.3</c>, <c>id@&gt;1.2.3</c>, <c>id@&lt;=1.2.3</c>, <c>id@&lt;1.2.3</c> — comparison bounds.</item>
/// </list>
/// Prerelease parts are compared per SemVer 2.0. Build metadata is ignored.
/// </summary>
public sealed class DependencyRef
{
    /// <summary>Dependency extension ID (the part before <c>@</c>).</summary>
    public string Id { get; }

    /// <summary>Parsed version range; null means "any version".</summary>
    public VersionRange? Range { get; }

    /// <summary>The raw range text (the part after <c>@</c>), or null when absent.</summary>
    public string? RawRange { get; }

    public DependencyRef(string id, VersionRange? range = null, string? rawRange = null)
    {
        Id = id;
        Range = range;
        RawRange = rawRange;
    }

    /// <summary>
    /// Parses a dependency string of the form <c>id</c> or <c>id@range</c>.
    /// Returns null when the input is empty or the range is syntactically invalid.
    /// </summary>
    public static bool TryParse(string? input, out DependencyRef? reference)
    {
        reference = null;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var trimmed = input!.Trim();
        string id;
        VersionRange? range = null;
        string? rawRange = null;

        var atIdx = trimmed.IndexOf('@');
        if (atIdx >= 0)
        {
            id = trimmed.Substring(0, atIdx).Trim();
            rawRange = trimmed.Substring(atIdx + 1).Trim();
            if (id.Length == 0) return false;
            if (!VersionRange.TryParse(rawRange, out range)) return false;
        }
        else
        {
            id = trimmed;
        }

        reference = new DependencyRef(id, range, rawRange);
        return true;
    }

    /// <summary>
    /// Parses a comma-separated dependency list into references.
    /// Invalid entries are skipped (and reported via <paramref name="invalid"/> when provided).
    /// </summary>
    public static IReadOnlyList<DependencyRef> ParseMany(
        IEnumerable<string> dependencyIds,
        List<string>? invalid = null)
    {
        var result = new List<DependencyRef>();
        foreach (var raw in dependencyIds)
        {
            if (TryParse(raw, out var reference) && reference != null)
                result.Add(reference);
            else
                invalid?.Add(raw ?? string.Empty);
        }
        return result;
    }

    public override string ToString() => RawRange == null ? Id : $"{Id}@{RawRange}";
}

/// <summary>
/// A SemVer 2.0 version interval used for dependency constraints. Immutable.
/// </summary>
public sealed class VersionRange
{
    /// <summary>Inclusive lower bound, or null for unbounded.</summary>
    public SemVersion? MinVersion { get; }

    /// <summary>Whether <see cref="MinVersion"/> is inclusive.</summary>
    public bool MinInclusive { get; }

    /// <summary>Exclusive upper bound, or null for unbounded.</summary>
    public SemVersion? MaxVersion { get; }

    /// <summary>Whether <see cref="MaxVersion"/> is inclusive.</summary>
    public bool MaxInclusive { get; }

    private VersionRange(SemVersion? min, bool minInclusive, SemVersion? max, bool maxInclusive)
    {
        MinVersion = min;
        MinInclusive = minInclusive;
        MaxVersion = max;
        MaxInclusive = maxInclusive;
    }

    /// <summary>A range that any valid version satisfies.</summary>
    public static readonly VersionRange Any = new(null, false, null, false);

    /// <summary>
    /// Parses a range expression. Returns false for empty/invalid input.
    /// Multiple whitespace-separated comparators are AND-ed (e.g. <c>&gt;=1.0.0 &lt;2.0.0</c>):
    /// every comparator intersects the interval collected so far, so an incompatible comparator
    /// narrows (or empties) the range instead of widening it, and an endpoint already excluded
    /// stays excluded.
    /// </summary>
    public static bool TryParse(string? text, out VersionRange? range)
    {
        range = null;
        if (text == null) return false;
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed == "*") { range = Any; return true; }

        // The interval accumulated so far: null bound = unbounded on that side.
        SemVersion? min = null, max = null;
        var minInclusive = false;
        var maxInclusive = false;
        var hasConstraint = false;

        bool IntersectLower(SemVersion bound, bool inclusive)
        {
            if (min == null || bound.CompareTo(min.Value) > 0)
            {
                min = bound;
                minInclusive = inclusive;
            }
            else if (bound.CompareTo(min.Value) == 0 && !inclusive)
            {
                // Same bound, now excluded: exclusion wins over inclusion.
                minInclusive = false;
            }
            return true;
        }

        bool IntersectUpper(SemVersion bound, bool inclusive)
        {
            if (max == null || bound.CompareTo(max.Value) < 0)
            {
                max = bound;
                maxInclusive = inclusive;
            }
            else if (bound.CompareTo(max.Value) == 0 && !inclusive)
            {
                // Same bound, now excluded: exclusion wins over inclusion.
                maxInclusive = false;
            }
            return true;
        }

        foreach (var rawPart in SplitComparators(trimmed))
        {
            var part = rawPart.Trim();
            if (part.Length == 0) continue;
            if (part == "*") continue; // wildcard token — no bound

            SemVersion version;
            var op = "="; // bare version means exact match
            var versionText = part;

            if (part.Length >= 2 && (part.StartsWith(">=") || part.StartsWith("<=") || part.StartsWith("==")))
            {
                op = part.Substring(0, 2);
                versionText = part.Substring(2).Trim();
            }
            else if (part.Length >= 1 && (part[0] == '>' || part[0] == '<' || part[0] == '=' || part[0] == '^' || part[0] == '~'))
            {
                op = part.Substring(0, 1);
                versionText = part.Substring(1).Trim();
            }

            if (versionText.Length == 0) return false;
            if (!Semver.TryParse(versionText, out version)) return false;

            switch (op)
            {
                case "=":
                case "==":
                    IntersectLower(version, true);
                    IntersectUpper(version, true);
                    hasConstraint = true;
                    break;
                case ">":
                    IntersectLower(version, false);
                    hasConstraint = true;
                    break;
                case ">=":
                    IntersectLower(version, true);
                    hasConstraint = true;
                    break;
                case "<":
                    IntersectUpper(version, false);
                    hasConstraint = true;
                    break;
                case "<=":
                    IntersectUpper(version, true);
                    hasConstraint = true;
                    break;
                case "^":
                case "~":
                    var upper = ComputeCaretOrTildeUpper(version, op == "^");
                    IntersectLower(version, true);
                    IntersectUpper(upper, false);
                    hasConstraint = true;
                    break;
                default:
                    return false;
            }
        }

        if (!hasConstraint) { range = Any; return true; }

        range = new VersionRange(min, minInclusive, max, maxInclusive);
        return true;
    }

    /// <summary>Returns true when <paramref name="version"/> is a valid version inside this range.</summary>
    public bool IsSatisfiedBy(string? version)
    {
        if (!Semver.TryParse(version, out var parsed)) return false;
        return Contains(parsed);
    }

    /// <summary>Returns true when the parsed version is inside this range.</summary>
    public bool Contains(SemVersion version)
    {
        if (MinVersion != null)
        {
            var cmp = version.CompareTo(MinVersion.Value);
            if (cmp < 0 || (cmp == 0 && !MinInclusive)) return false;
        }

        if (MaxVersion != null)
        {
            var cmp = version.CompareTo(MaxVersion.Value);
            if (cmp > 0 || (cmp == 0 && !MaxInclusive)) return false;
        }

        return true;
    }

    private static SemVersion ComputeCaretOrTildeUpper(SemVersion version, bool caret)
    {
        // ^1.2.3 → 2.0.0 ; ^0.2.3 → 0.3.0 ; ^0.0.3 → 0.0.4
        // ~1.2.3 → 1.3.0 ; ~1.2   → 1.3.0 (handled as 1.2.0)
        if (!caret) return new SemVersion(version.Major, version.Minor + 1, 0, string.Empty, string.Empty);
        if (version.Major > 0) return new SemVersion(version.Major + 1, 0, 0, string.Empty, string.Empty);
        if (version.Minor > 0) return new SemVersion(0, version.Minor + 1, 0, string.Empty, string.Empty);
        return new SemVersion(0, 0, version.Patch + 1, string.Empty, string.Empty);
    }

    private static IEnumerable<string> SplitComparators(string text)
    {
        // Split on whitespace, keeping operator glued to its version ("a && b" style separators also accepted).
        return text.Split(new[] { ' ', '\t', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
    }

    public override string ToString()
    {
        if (MinVersion == null && MaxVersion == null) return "*";
        var parts = new List<string>();
        if (MinVersion != null) parts.Add((MinInclusive ? ">=" : ">") + MinVersion.Value.ToString());
        if (MaxVersion != null) parts.Add((MaxInclusive ? "<=" : "<") + MaxVersion.Value.ToString());
        return string.Join(" ", parts);
    }
}
