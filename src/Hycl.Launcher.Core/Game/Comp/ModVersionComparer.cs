using System.Text.RegularExpressions;

namespace Hycl.Launcher.Core.Game.Comp;

/// <summary>
/// Mod / 资源包的版本号比较（SemVer 风格，兼容常见非规范写法）：
/// <list type="bullet">
/// <item><c>3.8.0</c> 与 <c>3.8.0+forge</c> 视为同一版本（<c>+</c> 之后是构建元数据，不参与比较）。</item>
/// <item><c>1.2.3-beta.1</c> 低于 <c>1.2.3</c>（预发布低于同号正式版）。</item>
/// <item><c>1.2.3-forge</c> 这类「版本号-加载器」后缀按可比较的预发布标签处理。</item>
/// <item>前导 <c>v</c>、多余空白、数字段位数差异（<c>1.2</c> == <c>1.2.0</c>）都按语义等价处理。</item>
/// </list>
///
/// 为什么需要它：版本列表的更新判定原先只看「版本 Id 不同 + 发布日期更新」，
/// 于是会出现「已装 6.2.3 却提示可更新到 5.6.3」的降级误导，以及
/// 「3.8.0 → 3.8.0+forge」这种同一个版本被当成新版本的问题。
/// </summary>
public static class ModVersionComparer
{
    /// <summary>版本号主体：数字段 + 可选预发布标签 + 可选构建元数据。</summary>
    private static readonly Regex VersionPattern = new(
        @"^v?(?<core>\d+(\.\d+)*)(?:[-_.](?<pre>[0-9A-Za-z.\-]+))?(?:\+(?<build>[0-9A-Za-z.\-]+))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>「版本号 + 加载器」后缀（1.2.3-forge / 1.2.3_fabric）：属于构建变体，不是版本差异。</summary>
    private static readonly HashSet<string> LoaderSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "forge", "neoforge", "fabric", "quilt", "liteloader", "optifine", "iris", "cleanroom", "labymod"
    };

    /// <summary>
    /// 比较两个版本号：a &lt; b 返回负值，相等返回 0，a &gt; b 返回正值；
    /// 任一侧无法解析（如 "latest"、纯日期）时返回 <c>null</c>，由调用方回退到其它判据。
    /// </summary>
    public static int? Compare(string? left, string? right)
    {
        if (!TryParse(left, out var a) || !TryParse(right, out var b))
        {
            return null;
        }

        // ① 主体数字段：缺失段按 0 处理（1.2 == 1.2.0）
        var count = Math.Max(a.Core.Count, b.Core.Count);
        for (var i = 0; i < count; i++)
        {
            var va = i < a.Core.Count ? a.Core[i] : 0;
            var vb = i < b.Core.Count ? b.Core[i] : 0;
            if (va != vb)
            {
                return va < vb ? -1 : 1;
            }
        }

        // ② 预发布：有预发布标签的一侧更低（1.2.3-beta < 1.2.3）
        if (a.Pre.Length == 0 && b.Pre.Length == 0)
        {
            return 0;
        }

        if (a.Pre.Length == 0)
        {
            return 1;
        }

        if (b.Pre.Length == 0)
        {
            return -1;
        }

        var tokens = Math.Max(a.PreTokens.Count, b.PreTokens.Count);
        for (var i = 0; i < tokens; i++)
        {
            var hasA = i < a.PreTokens.Count;
            var hasB = i < b.PreTokens.Count;
            if (!hasA)
            {
                return -1;
            }

            if (!hasB)
            {
                return 1;
            }

            var ta = a.PreTokens[i];
            var tb = b.PreTokens[i];
            var numberA = int.TryParse(ta, out var na);
            var numberB = int.TryParse(tb, out var nb);
            if (numberA && numberB)
            {
                if (na != nb)
                {
                    return na < nb ? -1 : 1;
                }

                continue;
            }

            // 数字段低于字母段（SemVer：numeric identifiers always have lower precedence）
            if (numberA != numberB)
            {
                return numberA ? -1 : 1;
            }

            var text = string.Compare(ta, tb, StringComparison.OrdinalIgnoreCase);
            if (text != 0)
            {
                return text < 0 ? -1 : 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// 两个版本号是否语义等价（<c>3.8.0</c> == <c>3.8.0+forge</c> == <c>v3.8.0</c>）。
    /// 无法解析时返回 false，交由调用方按「不同」处理。
    /// </summary>
    public static bool AreEquivalent(string? left, string? right) => Compare(left, right) == 0;

    /// <summary>
    /// 判断 <paramref name="candidate"/> 是否确实比 <paramref name="installed"/> 更新。
    /// 解析失败时返回 <c>null</c>（不知道），让调用方回退到发布日期等其它判据。
    /// </summary>
    public static bool? IsNewer(string? candidate, string? installed)
        => Compare(candidate, installed) switch
        {
            null => null,
            0 => false,
            var value => value > 0
        };

    private readonly record struct ParsedVersion(
        IReadOnlyList<int> Core,
        string Pre,
        IReadOnlyList<string> PreTokens);

    private static bool TryParse(string? version, out ParsedVersion parsed)
    {
        parsed = default;
        var text = Normalize(version);
        if (text.Length == 0)
        {
            return false;
        }

        var match = VersionPattern.Match(text);
        if (!match.Success)
        {
            return false;
        }

        var core = match.Groups["core"].Value
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => int.TryParse(part, out var value) ? value : (int?)null)
            .ToList();
        if (core.Count == 0 || core.Any(value => value is null))
        {
            return false;
        }

        var pre = match.Groups["pre"].Value;

        // 「1.2.3-forge」「1.2.3_fabric」：加载器名是构建变体，不是预发布，直接丢弃后缀
        if (pre.Length > 0 && LoaderSuffixes.Contains(pre))
        {
            pre = "";
        }

        parsed = new ParsedVersion(
            core.Select(value => value!.Value).ToList(),
            pre,
            pre.Length == 0
                ? []
                : pre.Split(['-', '.', '_'], StringSplitOptions.RemoveEmptyEntries));
        return true;
    }

    /// <summary>去掉首尾空白与包裹的引号/方括号（部分源站返回 "1.2.3" 或 <b>[1.2.3]</b>）。</summary>
    private static string Normalize(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "";
        }

        var text = version.Trim().Trim('"', '\'', '[', ']', '(', ')');
        return text.Trim();
    }
}
