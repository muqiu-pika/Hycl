using Hycl.Launcher.Core.Auth;
using Hycl.Launcher.Core.Config;

namespace Hycl.Launcher.Core.Game;

/// <summary>
/// 启动选项统一组装：实例级设置优先，缺省回落全局配置。
/// 启动页与主页共用同一份取值逻辑，保证从任何入口启动行为一致。
/// </summary>
public static class LaunchOptionsBuilder
{
    public static LaunchOptions Build(
        LauncherConfig config,
        MinecraftInstance instance,
        PlayerAccount? account,
        string? authlibJar = null,
        string? authlibPrefetched = null,
        string? authlibServer = null,
        (int Width, int Height)? launcherWindowSize = null)
    {
        var instanceSettings = config.FindInstanceSettings(instance.Id);
        var isolated = instanceSettings?.VersionIsolation ?? true;

        // 「与启动器相同」需要真实的启动器窗口尺寸：优先用调用方注入的实时尺寸，
        // 否则读启动器关闭时持久化的 window-state.json；两者都没有才用兜底值。
        // 无论哪条路径都经过 GameWindowResolution，绝不会把 0 传给游戏。
        var (fallbackWidth, fallbackHeight) = launcherWindowSize ?? ReadLauncherWindowSize();
        var (launcherWidth, launcherHeight) = GameWindowResolution.Resolve(
            windowType: 2,
            customWidth: 0,
            customHeight: 0,
            launcherWidth: fallbackWidth,
            launcherHeight: fallbackHeight);
        return new LaunchOptions
        {
            InstanceId = instance.Id,
            GameVersion = instance.GameVersion,
            GameDirectory = config.EffectiveGameDirectory,
            InstanceDirectory = isolated ? instance.Directory : "",
            GameSettings = instanceSettings?.GameSettingsMode == "instance"
                ? null
                : config.GameSettings,
            JavaPath = string.IsNullOrWhiteSpace(instanceSettings?.JavaPath)
                ? config.JavaPath
                : instanceSettings.JavaPath,
            MemoryMegabytes = instanceSettings is { MemoryMegabytes: > 0 }
                ? instanceSettings.MemoryMegabytes
                : config.GetEffectiveMemoryMegabytes(),
            InitialMemoryMegabytes = instanceSettings is { InitialMemoryMegabytes: >= 0 }
                ? instanceSettings.InitialMemoryMegabytes
                : config.InitialMemoryMegabytes,
            LockMemory = config.LockMemory,
            WindowType = instanceSettings is { WindowType: >= 0 }
                ? instanceSettings.WindowType
                : config.WindowType,
            WindowWidth = instanceSettings is { WindowWidth: > 0 }
                ? instanceSettings.WindowWidth
                : config.WindowWidth,
            WindowHeight = instanceSettings is { WindowHeight: > 0 }
                ? instanceSettings.WindowHeight
                : config.WindowHeight,
            LauncherWindowWidth = launcherWidth,
            LauncherWindowHeight = launcherHeight,
            ExtraJvmArguments = string.IsNullOrWhiteSpace(instanceSettings?.ExtraJvmArguments)
                ? config.ExtraJvmArguments
                : instanceSettings.ExtraJvmArguments,
            ExtraGameArguments = string.IsNullOrWhiteSpace(instanceSettings?.ExtraGameArguments)
                ? config.ExtraGameArguments
                : instanceSettings.ExtraGameArguments,
            PlayerName = account?.Name ?? "",
            PlayerUuid = account?.Uuid ?? "",
            AccessToken = account?.AccessToken ?? "",
            UserType = account?.Type switch
            {
                "msa" => "msa",
                "authlib" => "Legacy",
                _ => "legacy"
            },
            AuthClientId = account?.Type == "msa" ? HyclSecrets.MicrosoftOAuthClientId : "",
            AuthXuid = account?.Xuid ?? "",
            // 皮肤站填站点根；离线自定义皮肤填本地皮肤服务根（两者都通过 authlib-injector 注入）
            AuthlibServer = authlibServer ?? (account?.Type == "authlib" ? account.Server : ""),
            AuthlibJarPath = authlibJar ?? "",
            AuthlibPrefetched = authlibPrefetched ?? "",
            WindowTitle = string.IsNullOrWhiteSpace(instanceSettings?.WindowTitle)
                ? config.WindowTitle
                : instanceSettings.WindowTitle,
            TypeInfo = string.IsNullOrWhiteSpace(instanceSettings?.TypeInfo)
                ? config.TypeInfo
                : instanceSettings.TypeInfo,
            LauncherVisibility = config.LauncherVisibility,
            ProcessPriority = config.ProcessPriority,
            PreferredIpStack = config.PreferredIpStack,
            PreLaunchCommand = config.PreLaunchCommand,
            PreLaunchCommandWait = config.PreLaunchCommandWait,
            ServerToEnter = instanceSettings?.ServerToEnter.Trim() ?? "",
            // 让 Minecraft 游戏内语言跟随启动器界面语言：zh-Hans→zh_cn，en-US→en_us。
            UiGameLanguage = config.UiLanguage switch
            {
                "zh-Hans" => "zh_cn",
                "en-US" => "en_us",
                _ => ""
            }
        };
    }

    /// <summary>
    /// 读启动器上次关闭时保存的窗口尺寸（window-state.json）。
    /// 缺失/损坏时返回 (0, 0)，交给 <see cref="GameWindowResolution.Resolve"/> 回退兜底值。
    /// </summary>
    private static (int Width, int Height) ReadLauncherWindowSize()
    {
        var state = Services.LauncherWindowState.Load();
        if (state is null)
        {
            return (0, 0);
        }

        // 状态里是逻辑像素（double），转成整数后仍要过一遍最小尺寸；异常值一律当成未知
        return (
            (int)Math.Round(state.Width),
            (int)Math.Round(state.Height));
    }
}
