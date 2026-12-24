using System;
using Dalamud.Plugin.Services;

namespace FF14DataAysnc.Services;

/// <summary>
/// 角色名缓存：存档 .DAT 里读不到自己的角色名，所以只在登录时从客户端内存取一次，
/// 之后写进插件配置（pluginConfigs\FF14DataAysnc.json）当存档用。
/// 记录格式为「角色名@服务器名」，避免不同服务器上的同名角色混在一起。
/// 没登录过的角色没有名字，界面留空即可。
/// </summary>
internal sealed class CharacterNameService(Configuration config, IPlayerState playerState)
{
    /// <summary>名字与服务器之间的分隔符。</summary>
    private const char WorldSeparator = '@';

    /// <summary>取已缓存的角色名；没有返回 null。</summary>
    public string? GetName(string folderName) =>
        config.CharacterNames.TryGetValue(folderName, out var cached) && !string.IsNullOrWhiteSpace(cached)
            ? cached
            : null;

    /// <summary>登录时记录「目录名 → 角色名@服务器」，内容没变就不写配置。</summary>
    public void UpdateFromCurrent(string folderName, string? characterName)
    {
        if (string.IsNullOrWhiteSpace(characterName))
        {
            return;
        }

        var display = Compose(characterName, GetHomeWorldName());

        if (config.CharacterNames.TryGetValue(folderName, out var existing) &&
            string.Equals(existing, display, StringComparison.Ordinal))
        {
            return;
        }

        config.CharacterNames[folderName] = display;
        config.Save();
    }

    /// <summary>拼成「角色名@服务器」；取不到服务器名时只留角色名。</summary>
    private static string Compose(string characterName, string? worldName)
    {
        var name = characterName.Trim();

        if (string.IsNullOrWhiteSpace(worldName))
        {
            return name;
        }

        var world = worldName.Trim();

        return name.Contains(WorldSeparator) || world.Length == 0 ? name : $"{name}{WorldSeparator}{world}";
    }

    /// <summary>取角色所属服务器名；没登录或读取失败返回 null。</summary>
    private string? GetHomeWorldName()
    {
        try
        {
            var homeWorld = playerState.HomeWorld;

            return homeWorld is { IsValid: true } ? homeWorld.Value.Name.ToString() : null;
        }
        catch (Exception)
        {
            // 世界表还没加载完时可能取不到，这一帧放弃，下次登录刷新会补上。
            return null;
        }
    }
}
