using System;
using System.Collections.Generic;

namespace FF14DataAysnc.Model;

/// <summary>
/// 已知存档文件的说明与默认同步策略。
/// 默认策略遵循一个原则：与"这台机器/这套操作习惯"相关的文件才共享，
/// 与"这个角色自己的游戏进度"相关的文件一律不碰，否则会把套装、背包、肖像覆盖掉。
/// 热键栏与宏按用户要求默认同步（它们同属操作习惯产物，跨角色保持一套手感），
/// 代价是各角色原本独立的热键栏/宏会被统一成来源角色的那份。
/// </summary>
internal static class FileCatalog
{
    private static readonly Dictionary<string, (string Description, bool Enabled)> Known =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ADDON.DAT"] = ("HUD 布局、界面元素位置与缩放", true),
            ["KEYBIND.DAT"] = ("键盘/手柄按键绑定", true),
            ["COMMON.DAT"] = ("角色设置（操作项除外）、日志颜色", true),
            ["CONTROL0.DAT"] = ("鼠标模式操作设置", true),
            ["CONTROL1.DAT"] = ("手柄模式操作设置", true),
            ["LOGFLTR.DAT"] = ("聊天窗口过滤器", true),
            ["HOTBAR.DAT"] = ("热键栏内容", true),
            ["MACRO.DAT"] = ("用户宏", true),
            ["ACQ.DAT"] = ("社交记录（最近密语等）", false),
            ["GEARSET.DAT"] = ("套装列表", false),
            ["GS.DAT"] = ("金碟游乐场记录（幻卡卡组等）", false),
            ["ITEMFDR.DAT"] = ("雇员物品栏顺序", false),
            ["ITEMODR.DAT"] = ("物品栏/兵装库物品顺序", false),
            ["UISAVE.DAT"] = ("界面使用记录（含肖像）", false),
        };

    public static string Describe(string fileName) =>
        Known.TryGetValue(fileName, out var entry) ? entry.Description : "未知文件，请自行判断";

    public static bool DefaultEnabled(string fileName) =>
        Known.TryGetValue(fileName, out var entry) && entry.Enabled;

    public static bool IsKnown(string fileName) => Known.ContainsKey(fileName);
}
