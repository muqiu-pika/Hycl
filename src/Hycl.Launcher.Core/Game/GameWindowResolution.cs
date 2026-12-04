using System.Globalization;

namespace Hycl.Launcher.Core.Game;

/// <summary>
/// 游戏窗口尺寸的解析、校正与命令行参数收口。
///
/// 为什么单独抽出来：GLFW error 65540（Invalid window size）的直接成因是
/// 启动参数里的 --width / --height 最终变成 0×0。这类 0 值有多个来源，
/// 历史上分散在三处，且互相不校验：
/// <list type="bullet">
/// <item>实例/全局设置里的宽高可能被写成 0（早期配置、手改 config.json、旧版本迁移）；</item>
/// <item>版本 JSON 自带的 ${resolution_width} 规则项与启动器注入的 --width 重复时，
///       后者被「已存在则跳过」逻辑直接放过，不校验值；</item>
/// <item>用户在「额外游戏参数」里手写 --width 0 / --height 0。</item>
/// </list>
/// 因此这里既提供安全取值，也提供「扫一遍最终参数、把非法分辨率就地修好」的收口，
/// 保证交给 GLFW 的一定是正数。
/// </summary>
public static class GameWindowResolution
{
    /// <summary>游戏能接受的最小窗口边长（再小也没有可玩性，且部分驱动会在 &lt;1 时直接拒绝）。</summary>
    public const int MinimumSize = 1;

    /// <summary>未指定时的兜底尺寸（与原版 Minecraft 默认窗口一致）。</summary>
    public const int DefaultWidth = 854;

    public const int DefaultHeight = 480;

    /// <summary>The launcher window size used when the game should match the launcher.</summary>
    public const int FallbackLauncherWidth = 850;

    public const int FallbackLauncherHeight = 500;

    /// <summary>
    /// 计算最终生效的宽高：窗口模式优先，其次实例/全局自定义值，最后兜底默认值。
    /// 任何一步得到非正数都继续往下一档回退，绝不把 0 传下去。
    /// </summary>
    /// <param name="windowType">0 默认 / 1 全屏 / 2 与启动器相同 / 3 自定义 / 4 最大化。</param>
    /// <param name="customWidth">自定义宽度（可能为 0，表示未设置）。</param>
    /// <param name="customHeight">自定义高度（可能为 0，表示未设置）。</param>
    /// <param name="launcherWidth">启动器窗口宽度（可能为 0，表示未知）。</param>
    /// <param name="launcherHeight">启动器窗口高度（可能为 0，表示未知）。</param>
    public static (int Width, int Height) Resolve(
        int windowType,
        int customWidth,
        int customHeight,
        int launcherWidth,
        int launcherHeight)
    {
        var width = windowType switch
        {
            3 => Sanitize(customWidth, 0),
            2 => Sanitize(launcherWidth, FallbackLauncherWidth),
            _ => DefaultWidth
        };
        var height = windowType switch
        {
            3 => Sanitize(customHeight, 0),
            2 => Sanitize(launcherHeight, FallbackLauncherHeight),
            _ => DefaultHeight
        };

        // 自定义档拿到 0（没填/被清空）时回退默认尺寸，而不是把 0 发给游戏
        if (width <= 0)
        {
            width = DefaultWidth;
        }

        if (height <= 0)
        {
            height = DefaultHeight;
        }

        return (width, height);
    }

    /// <summary>
    /// 终局校验：把 --width / --height（以及旧版的 --width=… 形式）就地修正为正数。
    ///
    /// 所有参数来源（版本 JSON、启动器注入、用户额外参数）合并完成后调用一次，
    /// 因此无论 0 是从哪来的都会被拦住——这是对 GLFW 65540 的最后一道防线。
    /// 返回是否发生过修正（调用方据此记日志）。
    /// </summary>
    /// <param name="arguments">已拼好的游戏参数列表（会被就地修改）。</param>
    /// <param name="fallbackWidth">发现非法值时使用的宽度。</param>
    /// <param name="fallbackHeight">发现非法值时使用的高度。</param>
    public static bool SanitizeArguments(List<string> arguments, int fallbackWidth, int fallbackHeight)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var safeWidth = Sanitize(fallbackWidth, DefaultWidth);
        var safeHeight = Sanitize(fallbackHeight, DefaultHeight);
        var changed = false;

        for (var index = 0; index < arguments.Count; index++)
        {
            var token = arguments[index];

            // 分离写法：--width 0
            if (TryMatchFlag(token, "--width", splitForm: false, out _))
            {
                if (index + 1 < arguments.Count && !IsFlag(arguments[index + 1]))
                {
                    if (!IsUsableSize(arguments[index + 1]))
                    {
                        arguments[index + 1] = safeWidth.ToString(CultureInfo.InvariantCulture);
                        changed = true;
                    }

                    index++;
                    continue;
                }

                // --width 后面没有值（紧跟另一个开关或到结尾）：补一个值
                arguments.Insert(index + 1, safeWidth.ToString(CultureInfo.InvariantCulture));
                changed = true;
                index++;
                continue;
            }

            // 合并写法：--width=0
            if (TryMatchFlag(token, "--width", splitForm: true, out var widthValue))
            {
                if (!IsUsableSize(widthValue))
                {
                    arguments[index] = $"--width={safeWidth}";
                    changed = true;
                }

                continue;
            }

            if (TryMatchFlag(token, "--height", splitForm: false, out _))
            {
                if (index + 1 < arguments.Count && !IsFlag(arguments[index + 1]))
                {
                    if (!IsUsableSize(arguments[index + 1]))
                    {
                        arguments[index + 1] = safeHeight.ToString(CultureInfo.InvariantCulture);
                        changed = true;
                    }

                    index++;
                    continue;
                }

                arguments.Insert(index + 1, safeHeight.ToString(CultureInfo.InvariantCulture));
                changed = true;
                index++;
                continue;
            }

            if (TryMatchFlag(token, "--height", splitForm: true, out var heightValue))
            {
                if (!IsUsableSize(heightValue))
                {
                    arguments[index] = $"--height={safeHeight}";
                    changed = true;
                }
            }
        }

        return changed;
    }

    /// <summary>参数里是否已经带了合法的 --width 与 --height（避免重复注入）。</summary>
    public static bool HasExplicitResolution(IReadOnlyList<string> arguments)
        => TryFindFlagValue(arguments, "--width", out var width) && IsUsableSize(width)
           && TryFindFlagValue(arguments, "--height", out var height) && IsUsableSize(height);

    /// <summary>该值是否是「可用的窗口尺寸」：能解析成正整数。</summary>
    public static bool IsUsableSize(string? value)
        => int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
           && parsed >= MinimumSize;

    private static int Sanitize(int value, int fallback)
        => value >= MinimumSize ? value : fallback;

    private static bool IsFlag(string token)
        => token.Length > 1 && token[0] == '-' && !char.IsDigit(token[^1]);

    /// <summary>匹配 <c>--width</c> / <c>--width=…</c>；分隔写法只认完全相等的 token。</summary>
    private static bool TryMatchFlag(string token, string flag, bool splitForm, out string value)
    {
        value = "";
        if (splitForm)
        {
            var prefix = flag + "=";
            if (!token.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            value = token[prefix.Length..];
            return true;
        }

        return token.Equals(flag, StringComparison.Ordinal);
    }

    private static bool TryFindFlagValue(IReadOnlyList<string> arguments, string flag, out string value)
    {
        value = "";
        for (var index = 0; index < arguments.Count; index++)
        {
            var token = arguments[index];
            if (token.Equals(flag, StringComparison.Ordinal))
            {
                if (index + 1 < arguments.Count)
                {
                    value = arguments[index + 1];
                    return true;
                }

                return false;
            }

            var prefix = flag + "=";
            if (token.StartsWith(prefix, StringComparison.Ordinal))
            {
                value = token[prefix.Length..];
                return true;
            }
        }

        return false;
    }
}
