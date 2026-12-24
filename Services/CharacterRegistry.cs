using System;
using System.Collections.Generic;
using System.Linq;
using FF14DataAysnc.Model;

namespace FF14DataAysnc.Services;

/// <summary>
/// 判断"哪个角色有资格作为同步来源"。
///
/// 这是本插件最容易出致命错误的地方：角色第一次登录时，客户端没有任何存档，
/// 会在目录里新建一整套系统默认值（默认 HUD、默认键位、默认操作设置）。
/// 如果这时把该角色当成源广播出去，其他所有角色的配置会被默认值整体洗掉。
///
/// 判据由两部分组成：
///   1. 角色目录在"来源登记表"里；
///   2. 表里记录的创建时间与目录当前创建时间一致（不一致说明目录被删掉重建过，存档也是全新的）。
/// 登记只有三条路径：首次运行时把当时已有的老角色批量登记、用户手动标记、用户从别的角色拷入之后自动登记。
/// </summary>
internal sealed class CharacterRegistry
{
    /// <summary>首次运行时，创建时间比"现在"新这么多的目录不登记，避免把刚建的新角色当老角色。</summary>
    private static readonly TimeSpan FreshFolderThreshold = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 目录"建好之后基本没动过"的判定阈值。
    /// 角色第一次登录时客户端会一次性建好整套默认存档，目录创建时间与最后写入时间只差几秒；
    /// 真正玩过的角色每次保存都会刷新目录时间，差距是分钟级以上的。
    /// </summary>
    private static readonly TimeSpan UntouchedFolderThreshold = TimeSpan.FromSeconds(60);

    private readonly Configuration _config;
    private readonly SyncLog _log;

    public CharacterRegistry(Configuration config, SyncLog log)
    {
        _config = config;
        _log = log;
    }

    /// <summary>首次运行登记；之后每次扫描都会补齐"目录被重建"的资格失效。</summary>
    public void RegisterBaseline(IReadOnlyList<CharacterFolder> folders, string? baseDirectory)
    {
        // 登记表只对一个存档根目录有效。换了目录就整表作废，按新目录重新登记。
        var currentBase = baseDirectory ?? string.Empty;
        if (!string.Equals(_config.SourceRegistryBaseDirectory, currentBase, StringComparison.OrdinalIgnoreCase))
        {
            if (_config.SourceEligibleCharacters.Count > 0 || _config.SourceRegistryInitialized)
            {
                _log.Warn($"存档目录已变更为 {currentBase}，旧的来源登记表作废，按新目录重新登记");
            }

            _config.SourceEligibleCharacters.Clear();
            _config.SourceRegistryInitialized = false;
            _config.SourceRegistryBaseDirectory = currentBase;
            _config.Save();
        }

        if (!_config.SourceRegistryInitialized)
        {
            if (folders.Count == 0)
            {
                // 还没找到存档目录，等真正扫描到角色再登记，否则会把所有角色都判成新角色。
                return;
            }

            var cutoff = DateTime.UtcNow - FreshFolderThreshold;
            var registered = 0;

            foreach (var folder in folders)
            {
                var created = folder.CreationUtc;
                if (created == DateTime.MinValue)
                {
                    continue;
                }

                if (created > cutoff)
                {
                    _log.Warn($"{folder.Name} 是刚创建的目录，按新角色处理，暂不作为同步来源");
                    continue;
                }

                var lastWrite = folder.LastWriteUtc;
                if (lastWrite != DateTime.MinValue && lastWrite - created <= UntouchedFolderThreshold)
                {
                    // 建好之后就没人动过：这套文件还是客户端生成的默认值。
                    _log.Warn($"{folder.Name} 的存档从未被真正使用过（全是默认值），暂不作为同步来源");
                    continue;
                }

                _config.SourceEligibleCharacters[folder.Name] = created.Ticks;
                registered++;
            }

            _config.SourceRegistryInitialized = true;
            _config.Save();
            _log.Info($"首次登记同步来源 {registered} 个角色");
            return;
        }

        // 已登记过的角色，如果目录被删掉重建（创建时间变了），资格作废，需要重新确认。
        foreach (var folder in folders)
        {
            if (!_config.SourceEligibleCharacters.TryGetValue(folder.Name, out var ticks))
            {
                continue;
            }

            var created = folder.CreationUtc;
            if (created == DateTime.MinValue)
            {
                continue;
            }

            if (created.Ticks != ticks)
            {
                _config.SourceEligibleCharacters.Remove(folder.Name);
                _config.Save();
                _log.Warn($"{folder.Name} 的存档目录被重建过，已取消其同步来源资格");
            }
        }
    }

    /// <summary>该角色能否作为同步来源。</summary>
    public bool IsEligibleSource(CharacterFolder folder)
    {
        if (!_config.SourceEligibleCharacters.TryGetValue(folder.Name, out var ticks))
        {
            return false;
        }

        var created = folder.CreationUtc;
        return created != DateTime.MinValue && created.Ticks == ticks;
    }

    /// <summary>标记为可以同步来源（用户确认过、或者已经拷入过完整配置）。</summary>
    public void MarkEligible(CharacterFolder folder)
    {
        var created = folder.CreationUtc;
        if (created == DateTime.MinValue)
        {
            return;
        }

        _config.SourceEligibleCharacters[folder.Name] = created.Ticks;
        _config.Save();
    }

    /// <summary>取消来源资格，例如想单独保留一套默认配置的角色。</summary>
    public void MarkIneligible(CharacterFolder folder)
    {
        if (_config.SourceEligibleCharacters.Remove(folder.Name))
        {
            _config.Save();
        }
    }

    /// <summary>目前不具备来源资格的角色（新角色、重建过的角色、被手动取消的）。</summary>
    public IReadOnlyList<CharacterFolder> GetIneligible(IReadOnlyList<CharacterFolder> folders) =>
        folders.Where(folder => !IsEligibleSource(folder)).ToList();
}
