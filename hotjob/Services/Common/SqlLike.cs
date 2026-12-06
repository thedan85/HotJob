namespace hotjob.Services.Common;

/// <summary>Escaped SQL LIKE contains-patterns: user %, _ and \ are treated literally.</summary>
public static class SqlLike
{
    public const string EscapeCharacter = "\\";

    public static string Contains(string? term)
    {
        var escaped = (term ?? string.Empty).Trim()
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        return $"%{escaped}%";
    }
}
