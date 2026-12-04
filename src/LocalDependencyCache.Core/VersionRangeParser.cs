using System.Diagnostics.CodeAnalysis;
using NuGet.Versioning;

namespace LocalDependencyCache.Core;

public static class VersionRangeParser
{
    /// <summary>
    /// Parses a NuGet version range as it appears in PowerShell Gallery metadata.
    /// Empty, <c>*</c>, and unbounded forms such as <c>(, )</c> mean any version.
    /// </summary>
    public static bool TryParse(string? rawVersionRange, [NotNullWhen(true)] out VersionRange? range)
    {
        var cleaned = rawVersionRange?.Trim() ?? string.Empty;
        if (cleaned.Length == 0 || cleaned == "*" || IsUnbounded(cleaned))
        {
            range = VersionRange.All;
            return true;
        }

        return VersionRange.TryParse(cleaned, out range);
    }

    /// <summary>
    /// Returns the parsed range, or null when the text is not a valid range.
    /// </summary>
    public static VersionRange? Parse(string? rawVersionRange)
        => TryParse(rawVersionRange, out var range) ? range : null;

    private static bool IsUnbounded(string range)
        => range.Replace(" ", string.Empty) is "(,)" or "[,]" or "[,)" or "(,]";
}
