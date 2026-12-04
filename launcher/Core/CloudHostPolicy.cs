using System.Text.RegularExpressions;

namespace ServerS5A3;

public static class CloudHostPolicy
{
    private static readonly Regex Label = new("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant);
    private static readonly Regex Tld = new("^(?:[a-z]{2,63}|xn--[a-z0-9-]{1,59})$", RegexOptions.CultureInvariant);
    private static readonly string[] Reserved = ["localhost", "local", "internal", "lan", "arpa", "invalid"];
    private static readonly string[] PublicSecondLevel = ["com", "net", "org", "gov", "edu", "mil", "ac", "co", "ne", "or", "go"];
    private static readonly string[] Builtin = ["cloudcube.wuxi.cn", "*.mini189.cn", "pan.baidu.com", "d.pcs.baidu.com", "baidupcs.com", "*.baidupcs.com"];

    public static string[] Validate(string[]? patterns)
    {
        patterns ??= [];
        if (patterns.Length > 32) throw new InvalidDataException("云下载主机列表过长。");
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var input in patterns) {
            if (input is null || input.Any(c => c > 127)) throw new InvalidDataException("云下载主机须使用 ASCII 域名。");
            var pattern = input.ToLowerInvariant();
            if (!Valid(pattern)) throw new InvalidDataException("云下载主机格式无效。");
            result.Add(pattern);
        }
        return result.ToArray();
    }

    private static bool Valid(string pattern)
    {
        var wildcard = pattern.StartsWith("*.", StringComparison.Ordinal);
        var host = wildcard ? pattern[2..] : pattern;
        var labels = host.Split('.');
        return pattern.Length <= 253 && labels.Length >= 2 && Tld.IsMatch(labels[^1]) &&
            labels.All(label => Label.IsMatch(label) && !label.EndsWith('\n')) &&
            !Reserved.Contains(labels[^1], StringComparer.Ordinal) &&
            !(wildcard && labels.Length == 2 && labels[1].Length == 2 && PublicSecondLevel.Contains(labels[0], StringComparer.Ordinal));
    }

    public static bool Matches(string host, IEnumerable<string> patterns)
    {
        if (host.Any(c => c > 127)) return false;
        host = host.ToLowerInvariant();
        return !host.Contains('*') && Valid(host) && patterns.Any(p => p == host ||
            (p.StartsWith("*.", StringComparison.Ordinal) && host.EndsWith(p[1..], StringComparison.Ordinal)));
    }

    public static bool IsAllowed(string host, IEnumerable<string> extra) => Matches(host, Builtin) || Matches(host, extra);
    public static bool IsBaiduHost(string host) => Matches(host, ["pan.baidu.com", "d.pcs.baidu.com", "baidupcs.com", "*.baidupcs.com"]);
}
