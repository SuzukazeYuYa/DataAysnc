using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace FF14DataAysnc;

/// <summary>同步的触发方式。</summary>
public enum SyncTriggerMode
{
    /// <summary>只在我点按钮或执行命令时同步。</summary>
    Manual = 0,

    /// <summary>长期监听当前角色目录，文件一变就同步（含登出过程中的写入）。</summary>
    LiveWatch = 1,

    /// <summary>只在退出角色、回到登录界面时批量同步一次。</summary>
    OnLogout = 2,
}

/// <summary>插件配置。全部为属性，由 System.Text.Json 序列化。</summary>
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>存档根目录（FINAL FANTASY XIV - A Realm Reborn）。空字符串表示自动探测。</summary>
    public string SaveDirectory { get; set; } = string.Empty;

    /// <summary>文件名（大写）→ 是否参与同步。</summary>
    public Dictionary<string, bool> SyncRules { get; set; } = [];

    /// <summary>不作为同步目标的角色文件夹名，例如调试用的小号。</summary>
    public List<string> ExcludedCharacters { get; set; } = [];

    /// <summary>同步触发方式，默认手动：装好之后不点按钮不会动任何文件。</summary>
    public SyncTriggerMode Mode { get; set; } = SyncTriggerMode.Manual;

    /// <summary>登录时补一次同步，用于覆盖插件没运行期间的改动（下线写入抓不到）。</summary>
    public bool CatchUpOnLogin { get; set; } = true;

    /// <summary>
    /// 直接退出游戏时（不是退回登录界面）也补一次同步。
    /// 这条路径跑在插件卸载阶段，时间预算有限，所以只补"指纹有差异"的文件，且不做稳定性等待。
    /// 崩溃或被结束进程时插件根本不会被卸载，因此天然不会执行。
    /// </summary>
    public bool SyncOnShutdown { get; set; }

    /// <summary>退出时同步的时间预算（毫秒），超时放弃剩余文件，交给下次登录补同步。</summary>
    public int ShutdownBudgetMilliseconds { get; set; } = 800;

    /// <summary>用户是否已经确认过同步清单。未确认前插件不会自动同步任何文件。</summary>
    public bool RulesReviewed { get; set; }

    /// <summary>
    /// 允许作为"同步来源"的角色：目录名 → 目录创建时间（UTC ticks）。
    /// 只有被登记过的角色才会被当作源广播出去；新角色首次登录时客户端只会写一套系统默认值，
    /// 万一拿它当源就会把其他角色的配置全部洗成默认。
    /// 记录创建时间是为了识别"删档重建"——重建后创建时间变了，资格自动失效。
    /// </summary>
    public Dictionary<string, long> SourceEligibleCharacters { get; set; } = [];

    /// <summary>是否已经做过"首次运行时的来源资格登记"。</summary>
    public bool SourceRegistryInitialized { get; set; }

    /// <summary>
    /// 上面那张登记表属于哪个存档根目录。
    /// 换了存档目录（换了安装、或者之前探测错了）就必须作废重来，
    /// 否则新目录里的角色全都没有资格，插件会显得"什么都不干"。
    /// </summary>
    public string SourceRegistryBaseDirectory { get; set; } = string.Empty;

    /// <summary>角色目录名 → 角色名。只在登录时由客户端内存取得并缓存，存档文件里读不到自己的名字。</summary>
    public Dictionary<string, string> CharacterNames { get; set; } = [];

    /// <summary>覆盖目标文件前先备份到 _FfxivDataSync\backup。</summary>
    public bool BackupBeforeOverwrite { get; set; } = true;

    /// <summary>同一文件连续写入的合并窗口（毫秒）。</summary>
    public int DebounceMilliseconds { get; set; } = 600;

    [NonSerialized]
    private IDalamudPluginInterface? _pluginInterface;

    public void Initialize(IDalamudPluginInterface pluginInterface) => _pluginInterface = pluginInterface;

    public void Save() => _pluginInterface?.SavePluginConfig(this);

    /// <summary>查询某个文件是否参与同步；未配置过的文件按不同步处理。</summary>
    public bool IsSyncEnabled(string fileName) =>
        SyncRules.TryGetValue(fileName.ToUpperInvariant(), out var enabled) && enabled;

    /// <summary>查询某个角色文件夹是否被排除在同步目标之外。</summary>
    public bool IsCharacterExcluded(string folderName) =>
        ExcludedCharacters.Exists(x => string.Equals(x, folderName, StringComparison.OrdinalIgnoreCase));

    /// <summary>登记一个文件名的同步开关（键统一大写存储）。</summary>
    public void SetSyncEnabled(string fileName, bool enabled) =>
        SyncRules[fileName.ToUpperInvariant()] = enabled;
}
