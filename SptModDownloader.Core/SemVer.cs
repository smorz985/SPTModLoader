using System.Text.RegularExpressions;

namespace SptModDownloader.Core;

/// <summary>
/// Semantic versions and npm-style ranges, as SPT checks them (SemanticVersioning, which follows
/// node-semver): "~4.1.0", "^3.0.0", ">=1.2 <2", "1.2.x", "1.0.0 - 2.0.0", "a || b".
/// Four-part dll versions (1.2.3.4) compare on all four parts. Prerelease versions sort before the release.
/// </summary>
public static partial class SemVer
{
    public readonly record struct Version(int Major, int Minor, int Patch, int Build, string? Pre) : IComparable<Version>
    {
        public int CompareTo(Version o)
        {
            var c = Major.CompareTo(o.Major);
            if (c == 0) c = Minor.CompareTo(o.Minor);
            if (c == 0) c = Patch.CompareTo(o.Patch);
            if (c == 0) c = Build.CompareTo(o.Build);
            if (c == 0 && Pre != o.Pre)
            {
                c = Pre is null ? 1 : o.Pre is null ? -1 : string.CompareOrdinal(Pre, o.Pre);
            }

            return c;
        }

        public static bool operator <(Version a, Version b) => a.CompareTo(b) < 0;
        public static bool operator >(Version a, Version b) => a.CompareTo(b) > 0;
        public static bool operator <=(Version a, Version b) => a.CompareTo(b) <= 0;
        public static bool operator >=(Version a, Version b) => a.CompareTo(b) >= 0;

        public override string ToString() => $"{Major}.{Minor}.{Patch}" + (Build > 0 ? $".{Build}" : "") + (Pre is null ? "" : $"-{Pre}");
    }

    [GeneratedRegex(@"^\s*[v=]*\s*(?<n>\d+(?:\.\d+){0,3})(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[\sv~^<>=*xX\d.|+-]+$")]
    private static partial Regex RangeChars();

    /// <summary>"4.1.6-RELEASE+731d7a2" gives 4.1.6-RELEASE; "1.0.4+abc" gives 1.0.4. Null when there is no number.</summary>
    public static Version? Parse(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var m = VersionPattern().Match(text);
        if (!m.Success)
        {
            return null;
        }

        var n = m.Groups["n"].Value.Split('.').Select(s => int.TryParse(s, out var i) ? i : 0).ToArray();
        var pre = m.Groups["pre"].Success ? m.Groups["pre"].Value : null;
        return new Version(n[0], n.ElementAtOrDefault(1), n.ElementAtOrDefault(2), n.ElementAtOrDefault(3), pre);
    }

    /// <summary>Compares two version strings; null when either has no version number.</summary>
    public static int? Compare(string? a, string? b) =>
        Parse(a) is { } va && Parse(b) is { } vb ? va.CompareTo(vb) : null;

    public static bool LooksLikeRange(string s) =>
        s.Length > 0 && RangeChars().IsMatch(s) && s.Any(c => char.IsDigit(c) || c is '*' or 'x' or 'X');

    /// <summary>Whether <paramref name="version"/> is in <paramref name="range"/>; null when either cannot be read.</summary>
    public static bool? Satisfies(string? version, string? range)
    {
        if (Parse(version) is not { } v || range is null)
        {
            return null;
        }

        // SPT compares the release: 4.1.6-RELEASE counts as 4.1.6.
        v = v with { Pre = null, Build = 0 };
        try
        {
            return range.Split("||").Any(set => SetSatisfied(v, set));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool SetSatisfied(Version v, string set)
    {
        set = set.Trim();
        var hyphen = set.Split(" - ", StringSplitOptions.TrimEntries);
        if (hyphen.Length == 2)
        {
            set = $">={hyphen[0]} <={hyphen[1]}";
        }

        // ">= 1.2" -> ">=1.2"
        var tokens = new List<string>();
        foreach (var t in set.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (tokens.Count > 0 && tokens[^1].TrimStart('<', '>', '=', '~', '^').Length == 0)
            {
                tokens[^1] += t;
            }
            else
            {
                tokens.Add(t);
            }
        }

        return tokens.Count == 0 || tokens.All(t => Comparator(v, t));
    }

    private static bool Comparator(Version v, string token)
    {
        var op = new string(token.TakeWhile(c => c is '<' or '>' or '=' or '~' or '^').ToArray());
        var rest = token[op.Length..].TrimStart('v');
        op = op.Replace("~>", "~");
        if (op == "=")
        {
            op = "";
        }

        // Partial version: how many parts are given (x, X, * and missing count as wildcards).
        var parts = rest.Split('-', '+')[0].Split('.');
        var nums = new List<int>();
        foreach (var p in parts)
        {
            if (p is "" or "x" or "X" or "*" || !int.TryParse(p, out var n))
            {
                break;
            }

            nums.Add(n);
        }

        if (nums.Count == 0)
        {
            // "*", "x", ">=*": anything; "<*": nothing.
            return op is not ("<" or ">");
        }

        var pre = rest.Contains('-') && nums.Count >= 3 ? rest[(rest.IndexOf('-') + 1)..].Split('+')[0] : null;
        var major = nums[0];
        var minor = nums.ElementAtOrDefault(1);
        var patch = nums.ElementAtOrDefault(2);
        var low = new Version(major, minor, patch, 0, pre);

        // Exclusive upper bound when the version is partial ("1.2" means 1.2.x).
        Version NextPartial() => nums.Count switch
        {
            1 => new Version(major + 1, 0, 0, 0, null),
            2 => new Version(major, minor + 1, 0, 0, null),
            _ => new Version(major, minor, patch + 1, 0, null),
        };

        switch (op)
        {
            case "":
                return nums.Count >= 3 ? v.CompareTo(low) == 0 : v >= low && v < NextPartial();
            case ">=":
                return v >= low;
            case ">":
                return nums.Count >= 3 ? v > low : v >= NextPartial();
            case "<":
                return v < low;
            case "<=":
                return nums.Count >= 3 ? v <= low : v < NextPartial();
            case "~":
                var tildeHigh = nums.Count == 1 ? new Version(major + 1, 0, 0, 0, null) : new Version(major, minor + 1, 0, 0, null);
                return v >= low && v < tildeHigh;
            case "^":
                Version caretHigh;
                if (major > 0 || nums.Count == 1)
                {
                    caretHigh = new Version(major + 1, 0, 0, 0, null);
                }
                else if (minor > 0 || nums.Count == 2)
                {
                    caretHigh = new Version(0, minor + 1, 0, 0, null);
                }
                else
                {
                    caretHigh = new Version(0, 0, patch + 1, 0, null);
                }

                return v >= low && v < caretHigh;
            default:
                throw new FormatException($"Unknown range operator '{op}'");
        }
    }
}
