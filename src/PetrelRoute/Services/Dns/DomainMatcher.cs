namespace PetrelRoute.Services.Dns;

/// <summary>
/// 域名匹配规则：
///   gitlab.company.com  → 精确匹配，同时也覆盖它的子域
///   *.company.com       → 覆盖 company.com 的所有子域（不含 company.com 本身）
/// </summary>
public static class DomainMatcher
{
    public static bool IsDomainPattern(string pattern)
    {
        var p = Normalize(pattern);
        if (p.Length == 0) return false;
        if (p.Contains('/')) return false;
        if (System.Net.IPAddress.TryParse(p.TrimStart('*').TrimStart('.'), out _)) return false;
        return p.Contains('.') || p.StartsWith("*.");
    }

    public static string Normalize(string pattern)
        => (pattern ?? "").Trim().TrimEnd('.').ToLowerInvariant();

    public static bool IsMatch(string pattern, string host)
    {
        var p = Normalize(pattern);
        var h = Normalize(host);
        if (p.Length == 0 || h.Length == 0) return false;

        if (p.StartsWith("*."))
        {
            var suffix = p[1..]; // ".company.com"
            return h.EndsWith(suffix, StringComparison.Ordinal) && h.Length > suffix.Length;
        }

        if (h == p) return true;
        return h.EndsWith("." + p, StringComparison.Ordinal);
    }
}
