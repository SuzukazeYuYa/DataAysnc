using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using DataAysnc.Model;
using DataAysnc.Services;

namespace DataAysnc.UI;

internal sealed class ConfigWindow : Window
{
    private readonly Configuration _config;
    private readonly CharacterFolderService _folders;
    private readonly SaveDirectoryLocator _locator;
    private readonly CharacterRegistry _registry;
    private readonly FileSyncService _sync;
    private readonly SyncLog _log;
    private readonly CharacterNameService _names;
    private readonly CharacterFolderCleanup _cleanup;

    private List<SyncFileInfo> _files = [];
    private string _pathBuffer = string.Empty;
    private string? _status;
    private bool _autoScroll = true;
    private int _pullSourceIndex = -1;
    private int _pullTargetIndex = -1;

    /// <summary>等待二次确认删除的角色目录；为 null 表示没有待确认的删除。</summary>
    private CharacterFolder? _pendingDeleteFolder;

    /// <summary>删除确认弹窗的固定 ID。必须放在角色表之外，否则会被行级 PushID 影响。</summary>
    private const string DeletePopupId = "确认删除角色文件夹";

    /// <summary>定向拷入的范围：0 = 只拷勾选项；1 = 目录里所有存档文件（含默认排除的角色私有数据）。</summary>
    private int _pullScopeIndex;

    // 弹性列宽只算一次就固定住，避免逐帧重算把用户拖出来的宽度顶回去。
    private float _filesDescWidth;
    private float _charsNoteWidth;
    private float _logContentWidth;
    private float _candidateDirWidth;

    /// <summary>当前角色名字的强调色，顶部信息行与角色表里共用同一个色值。</summary>
    private static readonly Vector4 CurrentCharacterColor = new(0.42f, 0.72f, 1.00f, 1f);

    /// <summary>定向拷入的范围选项，顺序必须与 _pullScopeIndex 的语义一致。</summary>
    private static readonly string[] PullScopeLabels = ["仅同步项", "全部文件"];

    public ConfigWindow(
        Configuration config,
        CharacterFolderService folders,
        SaveDirectoryLocator locator,
        CharacterRegistry registry,
        FileSyncService sync,
        SyncLog log,
        CharacterNameService names,
        CharacterFolderCleanup cleanup)
        : base("角色配置同步###DataAysncMainWindow")
    {
        _config = config;
        _folders = folders;
        _locator = locator;
        _registry = registry;
        _sync = sync;
        _log = log;
        _names = names;
        _cleanup = cleanup;

        Size = new Vector2(880, 780);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(760, 620),
            MaximumSize = new Vector2(4096, 2160),
        };
    }

    public override void OnOpen()
    {
        _pathBuffer = _locator.BaseDirectory ?? _config.SaveDirectory;
        RefreshFiles();
    }

    public override void Draw()
    {
        var tabs = new[]
        {
            "同步设置",
            $"角色（{_folders.Folders.Count}）",
            $"日志（{_log.Snapshot().Count}）",
        };

        if (!ImGui.BeginTabBar("##mainTabs"))
        {
            return;
        }

        // 三个页签按最长文案补 padding，宽度统一；高度本来就由字体决定，天然一致。
        var padding = ImGui.GetStyle().FramePadding;
        var maxTextWidth = tabs.Max(tab => ImGui.CalcTextSize(tab).X);

        for (var index = 0; index < tabs.Length; index++)
        {
            var extra = (maxTextWidth - ImGui.CalcTextSize(tabs[index]).X) * 0.5f;
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(padding.X + extra, padding.Y));

            if (ImGui.BeginTabItem(tabs[index]))
            {
                switch (index)
                {
                    case 0:
                        DrawLocationSection();
                        ImGui.Spacing();
                        DrawModeSection();
                        ImGui.Spacing();
                        DrawFileSection();
                        break;

                    case 1:
                        DrawCharacterSection();
                        break;

                    default:
                        DrawLogSection();
                        break;
                }

                ImGui.EndTabItem();
            }

            ImGui.PopStyleVar();
        }

        ImGui.EndTabBar();
    }

    private void DrawLocationSection()
    {
        var baseDirectory = _locator.BaseDirectory;

        if (baseDirectory is null)
        {
            ImGui.TextColored(new Vector4(0.94f, 0.42f, 0.38f, 1f), "存档目录：未找到");
        }
        else
        {
            var newest = _locator.BaseDirectoryNewestWriteUtc;
            var stale = newest != DateTime.MinValue &&
                        DateTime.UtcNow - newest > SaveDirectoryLocator.StaleThreshold;

            ImGui.TextUnformatted($"存档目录：{baseDirectory}");

            if (stale)
            {
                ImGui.TextColored(new Vector4(0.94f, 0.42f, 0.38f, 1f),
                    $"最后写入 {newest.ToLocalTime():yyyy-MM-dd HH:mm}，很久没动过，可能不是客户端正在用的那套");
            }
            else if (newest != DateTime.MinValue)
            {
                ImGui.TextDisabled($"最后写入 {newest.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            }
        }

        // 三个按钮同组等高同宽，避免文字长短造成的参差。
        const float dirButtonWidth = 108f;
        var buttonHeight = ImGui.GetFrameHeight();

        if (ImGui.Button("重找目录", new Vector2(dirButtonWidth, buttonHeight)))
        {
            _locator.Resolve(forceRedetect: true);
            RefreshFiles();
            _status = "已重找存档目录";
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("按当前客户端的安装位置重新推断存档目录（国服走游戏目录，国际服走文档）");
        }

        ImGui.SameLine();
        if (ImGui.Button("打开存档目录", new Vector2(dirButtonWidth, buttonHeight)))
        {
            OpenDirectory();
        }

        ImGui.SameLine();
        if (ImGui.Button("重扫文件", new Vector2(dirButtonWidth, buttonHeight)))
        {
            // 只是重扫目录和文件，属于即时可见的操作，不留文字回执。
            RefreshFiles();
            _status = null;
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("重新扫描当前存档目录下的角色目录和 .DAT 文件（不改路径，也不重新推断目录）");
        }

        if (_status is not null)
        {
            ImGui.TextDisabled(_status);
        }

        // 只列真正有角色目录、且能切换过去的候选；没有角色目录的没有意义，只剩当前那套也没得选。
        var switchable = _locator.Candidates
            .Where(c => c.IsValid &&
                        !string.Equals(c.Path, _locator.BaseDirectory, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (switchable.Count > 0 &&
            ImGui.CollapsingHeader($"其他存档目录（{switchable.Count} 个可切换）##candidatesHeader"))
        {
            const ImGuiTableFlags flags = ImGuiTableFlags.Borders
                                          | ImGuiTableFlags.RowBg
                                          | ImGuiTableFlags.Resizable
                                          | ImGuiTableFlags.ContextMenuInBody;

            var dirWidth = Cached(ref _candidateDirWidth, 118f + 100f + 56f, columnCount: 4);

            if (ImGui.BeginTable("##candidates", 4, flags, new Vector2(0, 0)))
            {
                ImGui.TableSetupColumn("目录", ImGuiTableColumnFlags.WidthFixed, dirWidth);
                ImGui.TableSetupColumn("最后写入", ImGuiTableColumnFlags.WidthFixed, 118);
                ImGui.TableSetupColumn("来源", ImGuiTableColumnFlags.WidthFixed, 100);
                ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 56);
                ImGui.TableHeadersRow();

                foreach (var candidate in switchable)
                {
                    ImGui.TableNextRow();
                    ImGui.PushID(candidate.Path);

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(candidate.Path);

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(candidate.NewestWriteUtc == DateTime.MinValue
                        ? "-"
                        : candidate.NewestWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));

                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(candidate.TierText);

                    ImGui.TableNextColumn();
                    if (ImGui.Button("切换", new Vector2(48f, ImGui.GetFrameHeight())))
                    {
                        _config.SaveDirectory = candidate.Path;
                        _config.Save();
                        _locator.Resolve(forceRedetect: true);
                        RefreshFiles();
                        _status = "已切换存档目录";
                    }

                    ImGui.PopID();
                }

                ImGui.EndTable();
            }
        }

        // 候选目录表收起时，这一行是直接接上的输入框，留一点呼吸空间。
        ImGui.Spacing();

        const float applyWidth = 84f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - applyWidth - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputText("##savedir", ref _pathBuffer, 512);

        ImGui.SameLine();
        if (ImGui.Button("应用路径", new Vector2(applyWidth, buttonHeight)))
        {
            _config.SaveDirectory = _pathBuffer.Trim();
            _config.Save();
            _locator.Resolve(forceRedetect: true);
            RefreshFiles();
            _status = SaveDirectoryLocator.IsValid(_pathBuffer.Trim()) ? "路径已应用" : "该路径下没有角色目录";
        }
    }

    private void DrawModeSection()
    {
        ImGui.TextUnformatted("同步方式");

        if (!_config.RulesReviewed)
        {
            ImGui.TextColored(new Vector4(0.92f, 0.78f, 0.35f, 1f),
                "还没有确认过同步清单：插件目前不会自动写入任何文件，请先在下面确认要同步的文件。");
        }

        DrawModeOption(
            SyncTriggerMode.Manual,
            "手动同步",
            "只在点「立即同步全部」或执行 /ds sync 时写入，平时只读不写。");

        DrawModeOption(
            SyncTriggerMode.LiveWatch,
            "实时监听",
            "盯着当前角色目录，文件一保存就同步过去，退出角色时的写入也算；连续写入按「合并窗口」归并成一次。");

        DrawModeOption(
            SyncTriggerMode.OnLogout,
            "登出时同步",
            "平时不监听。退出角色回登录界面、或正常退出游戏时，等存档写完统一同步一次。");

        ImGui.Spacing();

        var catchUp = _config.CatchUpOnLogin;
        if (ImGui.Checkbox("登录补同步", ref catchUp))
        {
            _config.CatchUpOnLogin = catchUp;
            _config.Save();
        }

        ImGui.SameLine();
        var backup = _config.BackupBeforeOverwrite;
        if (ImGui.Checkbox("覆盖前备份", ref backup))
        {
            _config.BackupBeforeOverwrite = backup;
            _config.Save();
        }

        ImGui.SameLine();
        var shutdown = _config.SyncOnShutdown;
        if (ImGui.Checkbox("退出游戏时补一次", ref shutdown))
        {
            _config.SyncOnShutdown = shutdown;
            _config.Save();
        }

        var debounce = _config.DebounceMilliseconds;
        DrawNumberOption("合并窗口", "##debounce", ref debounce, 100, 3000, () =>
        {
            _config.DebounceMilliseconds = debounce;
            _config.Save();
        }, "把连续写入合并成一次");

        var budget = _config.ShutdownBudgetMilliseconds;
        DrawNumberOption("退出预算", "##budget", ref budget, 200, 3000, () =>
        {
            _config.ShutdownBudgetMilliseconds = budget;
            _config.Save();
        }, "卸载阶段最多花多少毫秒");

        ImGui.TextDisabled("登录补同步只在你错过自动同步时才会补写（例如上次直接结束进程）。");
        ImGui.TextDisabled("「退出游戏时补一次」只在插件正常卸载时执行，只补指纹有差异的文件；崩溃/被结束进程时不会执行。");
    }

    /// <summary>标签左对齐、控件等宽的一行数值设置。</summary>
    private static void DrawNumberOption(string label, string id, ref int value, int min, int max, Action onChanged, string hint)
    {
        const float labelColumn = 68f;
        const float fieldWidth = 132f;

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine(labelColumn);
        ImGui.SetNextItemWidth(fieldWidth);

        if (ImGui.SliderInt(id, ref value, min, max))
        {
            onChanged();
        }

        ImGui.SameLine();
        ImGui.TextDisabled("毫秒 · " + hint);
    }

    private void DrawModeOption(SyncTriggerMode mode, string title, string description)
    {
        var active = _config.Mode == mode;
        if (ImGui.RadioButton(title, active) && !active)
        {
            _config.Mode = mode;
            _config.Save();
        }

        ImGui.Indent(20f);
        ImGui.TextDisabled(description);
        ImGui.Unindent(20f);
        ImGui.Spacing();
    }

    private void DrawFileSection()
    {
        ImGui.Spacing();
        ImGui.TextUnformatted("同步开关（勾选的文件在当前角色变化后，会覆盖到其他所有角色）");

        const float ruleButtonWidth = 76f;
        var ruleButtonHeight = ImGui.GetFrameHeight();

        if (ImGui.Button("全选", new Vector2(ruleButtonWidth, ruleButtonHeight)))
        {
            SetAllRules(_ => true);
        }

        ImGui.SameLine();
        if (ImGui.Button("全不选", new Vector2(ruleButtonWidth, ruleButtonHeight)))
        {
            SetAllRules(_ => false);
        }

        ImGui.SameLine();
        if (ImGui.Button("恢复推荐", new Vector2(ruleButtonWidth, ruleButtonHeight)))
        {
            SetAllRules(FileCatalog.DefaultEnabled);
        }

        ImGui.TextDisabled("推荐：界面布局、键位与操作设置、聊天过滤、热键栏、宏；不含物品、套装、社交与界面记录");

        // 文件清单是固定的一小批 .DAT，全部铺开展示，不给滚动条。
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders
                                      | ImGuiTableFlags.RowBg
                                      | ImGuiTableFlags.Resizable
                                      | ImGuiTableFlags.ContextMenuInBody;

        const float checkWidth = 46f;
        const float nameWidth = 150f;
        const float countWidth = 68f;
        const float sizeWidth = 176f;
        const float filesFixed = checkWidth + nameWidth + countWidth + sizeWidth;

        var descWidth = Cached(ref _filesDescWidth, filesFixed, columnCount: 5);

        if (!ImGui.BeginTable("##files", 5, flags))
        {
            return;
        }

        ImGui.TableSetupColumn("##check", ImGuiTableColumnFlags.WidthFixed, checkWidth);
        ImGui.TableSetupColumn("文件", ImGuiTableColumnFlags.WidthFixed, nameWidth);
        ImGui.TableSetupColumn("说明", ImGuiTableColumnFlags.WidthFixed, descWidth);
        ImGui.TableSetupColumn("##count", ImGuiTableColumnFlags.WidthFixed, countWidth);
        ImGui.TableSetupColumn("##size", ImGuiTableColumnFlags.WidthFixed, sizeWidth);

        // 表头手绘：勾选框居中、两个数字列靠右，与下面的数据行严格同一条轴线。
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        ImGui.TableSetColumnIndex(0);
        DrawAlignedHeader("同步", 0.5f);
        ImGui.TableSetColumnIndex(1);
        ImGui.TableHeader("文件");
        ImGui.TableSetColumnIndex(2);
        ImGui.TableHeader("说明");
        ImGui.TableSetColumnIndex(3);
        DrawAlignedHeader("角色数", 1f);
        ImGui.TableSetColumnIndex(4);
        DrawAlignedHeader("大小", 1f);

        foreach (var file in _files)
        {
            ImGui.TableNextRow();
            ImGui.PushID(file.FileName);

            ImGui.TableNextColumn();
            var enabled = _config.IsSyncEnabled(file.FileName);
            CenterCheckbox();
            if (ImGui.Checkbox("##enable", ref enabled))
            {
                _config.SetSyncEnabled(file.FileName, enabled);
                _config.RulesReviewed = true;
                _config.Save();
            }

            ImGui.TableNextColumn();
            if (FileCatalog.IsKnown(file.FileName))
            {
                ImGui.TextUnformatted(file.FileName);
            }
            else
            {
                ImGui.TextColored(new Vector4(0.92f, 0.78f, 0.35f, 1f), file.FileName);
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(FileCatalog.Describe(file.FileName));

            ImGui.TableNextColumn();
            DrawAlignedText(file.CharacterCount.ToString(), 1f);

            ImGui.TableNextColumn();
            DrawAlignedText(FormatSizes(file.Sizes), 1f);
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(string.Join("\n", file.Sizes.Select(FormatSize)));
            }

            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void DrawCharacterSection()
    {
        DrawCharacterHeader();
        ImGui.Spacing();

        ImGui.TextDisabled("「作为来源」勾上，这个角色的改动才会同步给其他角色。");
        ImGui.TextDisabled("新角色首次登录只有系统默认配置，默认不具备来源资格，避免把默认 HUD 和键位覆盖到其他角色身上。");

        var current = _folders.Current;
        var folders = _folders.Folders;
        var eligibleCount = 0;

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders
                                      | ImGuiTableFlags.RowBg
                                      | ImGuiTableFlags.Resizable
                                      | ImGuiTableFlags.ContextMenuInBody
                                      | ImGuiTableFlags.ScrollY;

        const float nameWidth = 112f;
        const float dirWidth = 196f;
        const float toggleWidth = 76f;
        const float actionWidth = 60f;
        const float charsFixed = nameWidth + dirWidth + toggleWidth * 2f + actionWidth;

        var noteWidth = Cached(ref _charsNoteWidth, charsFixed, columnCount: 6, hasVerticalScrollbar: true);
        var charsHeight = Math.Max(160f, ImGui.GetContentRegionAvail().Y - 132f);

        if (ImGui.BeginTable("##chars", 6, flags, new Vector2(0, charsHeight)))
        {
            ImGui.TableSetupColumn("角色", ImGuiTableColumnFlags.WidthFixed, nameWidth);
            ImGui.TableSetupColumn("存档目录", ImGuiTableColumnFlags.WidthFixed, dirWidth);
            ImGui.TableSetupColumn("##source", ImGuiTableColumnFlags.WidthFixed, toggleWidth);
            ImGui.TableSetupColumn("##target", ImGuiTableColumnFlags.WidthFixed, toggleWidth);
            ImGui.TableSetupColumn("说明", ImGuiTableColumnFlags.WidthFixed, noteWidth);
            ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, actionWidth);

            // 表头手绘：两个勾选列的标题与下面的勾选框一样在格内居中。
            ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
            ImGui.TableSetColumnIndex(0);
            ImGui.TableHeader("角色");
            ImGui.TableSetColumnIndex(1);
            ImGui.TableHeader("存档目录");
            ImGui.TableSetColumnIndex(2);
            DrawAlignedHeader("作为来源", 0.5f);
            ImGui.TableSetColumnIndex(3);
            DrawAlignedHeader("接收同步", 0.5f);
            ImGui.TableSetColumnIndex(4);
            ImGui.TableHeader("说明");
            ImGui.TableSetColumnIndex(5);
            DrawAlignedHeader("操作", 0.5f);

            foreach (var folder in folders)
            {
                var eligible = _registry.IsEligibleSource(folder);
                if (eligible)
                {
                    eligibleCount++;
                }

                var isCurrent = current is not null &&
                                string.Equals(current.Name, folder.Name, StringComparison.OrdinalIgnoreCase);

                ImGui.TableNextRow();
                ImGui.PushID(folder.Name);

                ImGui.TableNextColumn();
                var displayName = _names.GetName(folder.Name);
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    if (isCurrent)
                    {
                        ImGui.TextColored(CurrentCharacterColor, displayName + "  （当前）");
                    }
                    else
                    {
                        ImGui.TextUnformatted(displayName);
                    }
                }
                else if (isCurrent)
                {
                    ImGui.TextDisabled("（当前）");
                }

                ImGui.TableNextColumn();
                ImGui.TextDisabled(folder.Name);

                ImGui.TableNextColumn();
                CenterCheckbox();
                if (ImGui.Checkbox("##source", ref eligible))
                {
                    if (eligible)
                    {
                        _registry.MarkEligible(folder);
                    }
                    else
                    {
                        _registry.MarkIneligible(folder);
                    }
                }

                ImGui.TableNextColumn();
                var receives = !_config.IsCharacterExcluded(folder.Name);
                CenterCheckbox();
                if (ImGui.Checkbox("##target", ref receives))
                {
                    if (receives)
                    {
                        _config.ExcludedCharacters.RemoveAll(x =>
                            string.Equals(x, folder.Name, StringComparison.OrdinalIgnoreCase));
                    }
                    else
                    {
                        _config.ExcludedCharacters.Add(folder.Name);
                    }

                    _config.Save();
                }

                ImGui.TableNextColumn();
                // 「不具备来源资格」比「没记录到角色名」更该被先说：它直接决定这个角色要不要初始化，
                // 而名字多半只是因为插件还没见过它，属于同一种状态的下游表现。
                if (!eligible)
                {
                    ImGui.TextColored(new Vector4(0.92f, 0.78f, 0.35f, 1f), "需用下方拷入初始化");
                }
                else if (string.IsNullOrWhiteSpace(displayName))
                {
                    ImGui.TextDisabled("未记录角色名");
                }
                else if (!receives)
                {
                    ImGui.TextDisabled("已排除");
                }
                else
                {
                    ImGui.TextColored(new Vector4(0.55f, 0.85f, 0.60f, 1f), "双向同步");
                }

                // 只要能定位到目录就允许删：没有角色名的目录往往正是要清理的残留，
                // 但"不知道是谁的"这件事必须写进确认弹窗，不能只靠按钮默默放行。
                // 正在登录中的目录不给删，客户端还占着里面的文件。
                ImGui.TableNextColumn();
                const float deleteButtonWidth = 48f;
                if (isCurrent)
                {
                    CenterItem(ImGui.CalcTextSize("登录中").X);
                    ImGui.TextDisabled("登录中");
                }
                else
                {
                    CenterItem(deleteButtonWidth);
                    if (ImGui.Button("删除", new Vector2(deleteButtonWidth, ImGui.GetFrameHeight())))
                    {
                        _pendingDeleteFolder = folder;
                    }
                }

                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        DrawDeleteConfirmPopup();

        ImGui.Spacing();
        ImGui.TextUnformatted("定向拷入（把来源角色的配置写进目标角色）");
        ImGui.TextColored(new Vector4(0.95f, 0.76f, 0.30f, 1f),
            "目标角色正在登录中时，要先退出到角色选择界面；刚创建的角色要先登录进游戏一次，插件才能记下它的名字。");

        var names = folders.Select(LabelFor).ToArray();
        if (names.Length < 2)
        {
            ImGui.TextDisabled("角色目录不足两个，暂不可用。");
            return;
        }

        if (_pullSourceIndex < 0 || _pullSourceIndex >= names.Length)
        {
            _pullSourceIndex = FindDefaultSourceIndex(folders);
        }

        if (_pullTargetIndex < 0 || _pullTargetIndex >= names.Length)
        {
            _pullTargetIndex = FindDefaultTargetIndex(folders);
        }

        // 两个下拉等宽、按钮固定宽度，全部按行首绝对坐标排布，避免 SameLine 累积误差把宽度带歪。
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        const float pullButtonWidth = 88f;
        const float scopeComboWidth = 132f;
        var arrowWidth = ImGui.CalcTextSize("→").X;
        var controlHeight = ImGui.GetFrameHeight();
        var rowStart = ImGui.GetCursorPosX();
        var comboWidth = Math.Max(140f,
            (ImGui.GetContentRegionAvail().X - arrowWidth - spacing * 2f) / 2f);

        ImGui.SetNextItemWidth(comboWidth);
        ImGui.Combo("##pullSource", ref _pullSourceIndex, names, names.Length);

        ImGui.SameLine(rowStart + comboWidth + spacing);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("→");

        ImGui.SameLine(rowStart + comboWidth + spacing * 2f + arrowWidth);
        ImGui.SetNextItemWidth(comboWidth);
        ImGui.Combo("##pullTarget", ref _pullTargetIndex, names, names.Length);

        // 按钮单独一行：后面要跟范围下拉，挤在同一行会把两个角色下拉压得看不到名字。
        var copyAll = _pullScopeIndex == 1;
        if (ImGui.Button("执行拷入", new Vector2(pullButtonWidth, controlHeight)))
        {
            var source = folders[_pullSourceIndex];
            var target = folders[_pullTargetIndex];

            if (!_registry.IsEligibleSource(source))
            {
                _status = "来源角色没有同步来源资格，请先在上面勾选「作为来源」";
            }
            else if (current is not null &&
                     string.Equals(current.Name, target.Name, StringComparison.OrdinalIgnoreCase))
            {
                _status = "目标角色正在登录中，请先退出到登录界面再拷入";
            }
            else
            {
                _sync.PullFrom(source, target, copyAll);
                _status = copyAll
                    ? $"已提交（全部文件）：{source.Name} → {target.Name}"
                    : $"已提交（仅同步项）：{source.Name} → {target.Name}";
            }
        }

        ImGui.SameLine(rowStart + pullButtonWidth + spacing);
        ImGui.SetNextItemWidth(scopeComboWidth);
        ImGui.Combo("##pullScope", ref _pullScopeIndex, PullScopeLabels, PullScopeLabels.Length);

        if (copyAll)
        {
            ImGui.TextDisabled("全部文件会连套装、物品栏、界面存档等角色私有数据一起覆盖，只在初始化全新角色时使用。");
        }

        ImGui.TextDisabled("目标是登录中的角色时，客户端下次存盘会用内存里的旧配置覆盖拷入结果。");
        ImGui.TextDisabled($"当前共有 {folders.Count} 个角色目录，其中 {eligibleCount} 个具备来源资格。");
    }

    /// <summary>
    /// 删除角色文件夹的二次确认。删存档是不可逆动作（虽然进的是回收站），
    /// 所以必须显式点「删除」才执行，弹窗里把角色名和目录名都摆出来，避免删错行。
    /// </summary>
    private void DrawDeleteConfirmPopup()
    {
        if (_pendingDeleteFolder is null)
        {
            return;
        }

        // 弹窗 ID 在这里（角色表之外）打开，不会被行级 PushID 影响，全窗口只有一个。
        if (!ImGui.IsPopupOpen(DeletePopupId))
        {
            ImGui.OpenPopup(DeletePopupId);
        }

        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));

        var open = true;
        if (!ImGui.BeginPopupModal(DeletePopupId, ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (!open)
            {
                _pendingDeleteFolder = null;
            }

            return;
        }

        var folder = _pendingDeleteFolder;
        var characterName = _names.GetName(folder.Name);
        var identified = !string.IsNullOrWhiteSpace(characterName);

        ImGui.TextUnformatted(identified
            ? $"确定删除角色「{characterName}」的整个存档文件夹？"
            : "确定删除这个存档文件夹？");
        ImGui.Spacing();
        ImGui.TextDisabled(folder.Name);

        if (!identified)
        {
            // 没有角色名意味着插件没法替用户判断"这是谁的存档"，这件事必须在确认框里说清楚。
            ImGui.TextColored(new Vector4(0.95f, 0.76f, 0.30f, 1f),
                "这个目录没有角色名记录，可能是残留目录，也可能是从未被插件识别过的存档。");
        }

        ImGui.TextDisabled("该目录下的全部存档（界面布局、键位、套装、物品栏等）都会一起删除。");
        ImGui.TextDisabled("文件夹会移到回收站，误删可以从回收站还原。");
        ImGui.Spacing();

        const float buttonWidth = 96f;
        var buttonHeight = ImGui.GetFrameHeight();

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.62f, 0.22f, 0.20f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.74f, 0.28f, 0.25f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.52f, 0.18f, 0.17f, 1f));

        if (ImGui.Button("删除", new Vector2(buttonWidth, buttonHeight)))
        {
            _cleanup.TryDelete(folder, _names.GetName(folder.Name), out var message);
            _status = message;
            _pendingDeleteFolder = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.PopStyleColor(3);

        ImGui.SameLine();
        if (ImGui.Button("取消", new Vector2(buttonWidth, buttonHeight)))
        {
            _pendingDeleteFolder = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    /// <summary>下拉框里显示的文本：有名字就显示「名字·目录尾号」，否则退回目录名。</summary>
    private string LabelFor(CharacterFolder folder)
    {
        var name = _names.GetName(folder.Name);

        if (string.IsNullOrWhiteSpace(name))
        {
            return folder.Name;
        }

        var tail = folder.Name.Length > 6 ? folder.Name[^6..] : folder.Name;

        return $"{name}·{tail}";
    }

    private int FindDefaultSourceIndex(IReadOnlyList<CharacterFolder> folders)
    {
        for (var i = 0; i < folders.Count; i++)
        {
            if (_registry.IsEligibleSource(folders[i]))
            {
                return i;
            }
        }

        return 0;
    }

    private int FindDefaultTargetIndex(IReadOnlyList<CharacterFolder> folders)
    {
        var current = _folders.Current;

        if (current is not null)
        {
            for (var i = 0; i < folders.Count; i++)
            {
                if (string.Equals(folders[i].Name, current.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        for (var i = 0; i < folders.Count; i++)
        {
            if (!_registry.IsEligibleSource(folders[i]))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>
    /// 角色页顶部一行：当前角色与目录总数，右侧是「立即同步全部」。
    /// 同步动作的作用对象是整批角色目录，所以入口放在角色页而不是窗口顶部常驻栏。
    /// </summary>
    private void DrawCharacterHeader()
    {
        const float syncButtonWidth = 108f;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var current = _folders.Current;
        var folderCount = _folders.Folders.Count;

        var rowStart = ImGui.GetCursorPosX();
        var available = ImGui.GetContentRegionAvail().X;

        // 角色名单独用强调色，标签与统计信息保持弱化，一行里只有「当前是谁」是亮的。
        string name;
        string tail;
        if (current is null)
        {
            name = "未登录（进入游戏后插件自动接管）";
            tail = $"  ·  共 {folderCount} 个角色目录";
            ImGui.TextDisabled("当前角色：");
            ImGui.SameLine();
            ImGui.TextDisabled(name);
            ImGui.SameLine();
            ImGui.TextDisabled(tail);
        }
        else
        {
            name = _names.GetName(current.Name) ?? _folders.CurrentCharacterName ?? string.Empty;
            if (string.IsNullOrEmpty(name))
            {
                name = current.Name;
            }

            tail = $"（{current.Name}）  ·  共 {folderCount} 个角色目录";
            ImGui.TextDisabled("当前角色：");
            ImGui.SameLine();
            ImGui.TextColored(CurrentCharacterColor, name);
            ImGui.SameLine();
            ImGui.TextDisabled(tail);
        }

        // 按钮贴内容区右边缘：文字放得下就同一行，放不下（字体调得很大）就落到下一行右对齐。
        var textWidth = ImGui.CalcTextSize("当前角色：").X + spacing
                        + ImGui.CalcTextSize(name).X + spacing
                        + ImGui.CalcTextSize(tail).X;
        var buttonX = rowStart + available - syncButtonWidth;

        if (rowStart + textWidth + spacing < buttonX)
        {
            ImGui.SameLine(buttonX);
        }
        else
        {
            ImGui.NewLine();
            ImGui.SetCursorPosX(buttonX);
        }

        if (ImGui.Button("立即同步全部", new Vector2(syncButtonWidth, ImGui.GetFrameHeight())))
        {
            if (current is null)
            {
                _status = "未登录，无法同步";
            }
            else
            {
                _sync.SyncAll(current);
                _status = "已提交同步任务";
            }
        }

        var hints = new List<string>();
        if (_status is not null)
        {
            hints.Add(_status);
        }

        if (_sync.LastSummary is { } summary)
        {
            hints.Add("最近一次：" + summary);
        }

        if (hints.Count > 0)
        {
            ImGui.TextDisabled(string.Join("  ·  ", hints));
        }
    }

    private void DrawLogSection()
    {
        var entries = _log.Snapshot();

        if (ImGui.Button("清空", new Vector2(60f, ImGui.GetFrameHeight())))
        {
            _log.Clear();
            entries = _log.Snapshot();
        }

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.Checkbox("跟随最新", ref _autoScroll);

        ImGui.SameLine();
        ImGui.TextDisabled("日志同时写入 _FfxivDataSync\\sync.log，重启后仍在；右键表格可重置列宽");

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders
                                      | ImGuiTableFlags.RowBg
                                      | ImGuiTableFlags.Resizable
                                      | ImGuiTableFlags.ContextMenuInBody
                                      | ImGuiTableFlags.ScrollY;

        const float timeWidth = 104f;

        var logWidth = Cached(ref _logContentWidth, timeWidth, columnCount: 2, hasVerticalScrollbar: true);
        var logHeight = Math.Max(120f, ImGui.GetContentRegionAvail().Y - 8f);

        if (!ImGui.BeginTable("##log", 2, flags, new Vector2(0, logHeight)))
        {
            return;
        }

        ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, timeWidth);
        ImGui.TableSetupColumn("内容", ImGuiTableColumnFlags.WidthFixed, logWidth);

        // 没有表头行就没有可拖动的竖线，这张表也要有。
        ImGui.TableHeadersRow();

        // 日志跨天也要能分辨，所以时间带日期；最新的排最上面，"跟随"就是贴住表格顶部。
        if (_autoScroll && entries.Count > 0)
        {
            ImGui.SetScrollHereY(0f);
        }

        for (var index = entries.Count - 1; index >= 0; index--)
        {
            var entry = entries[index];

            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextDisabled($"{entry.Time:MM-dd HH:mm:ss}");

            ImGui.TableNextColumn();
            var color = entry.Level switch
            {
                SyncLogLevel.Warn => new Vector4(0.95f, 0.76f, 0.30f, 1f),
                SyncLogLevel.Error => new Vector4(0.94f, 0.42f, 0.38f, 1f),
                _ => new Vector4(0.86f, 0.86f, 0.86f, 1f),
            };

            // 长条目按列宽折行显示，不要让它横着溢出到下一列。
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
            ImGui.TextColored(color, entry.Message);
            ImGui.PopTextWrapPos();
        }

        ImGui.EndTable();
    }

    /// <summary>把当前格内的勾选框水平居中（复选框边长等于一个行高）。</summary>
    private static void CenterCheckbox()
    {
        var box = ImGui.GetFrameHeight();
        var available = ImGui.GetContentRegionAvail().X;

        if (available > box)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (available - box) * 0.5f);
        }
    }

    /// <summary>把已知宽度的控件在当前格内水平居中（列宽由用户拖动改变，不能写死偏移）。</summary>
    private static void CenterItem(float width)
    {
        var available = ImGui.GetContentRegionAvail().X;

        if (available > width)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (available - width) * 0.5f);
        }
    }

    /// <summary>按 alignment（0=左、0.5=居中、1=右）在当前格内绘制列标题，保留表头自身的高亮与右键交互。</summary>
    private static void DrawAlignedHeader(string label, float alignment)
    {
        var width = ImGui.CalcTextSize(label).X;
        var available = ImGui.GetContentRegionAvail().X;

        if (alignment > 0f && available > width)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (available - width) * alignment);
        }

        ImGui.TableHeader(label);
    }

    /// <summary>按 alignment（0=左、0.5=居中、1=右）在当前格内绘制一段文字。</summary>
    private static void DrawAlignedText(string text, float alignment)
    {
        var width = ImGui.CalcTextSize(text).X;
        var available = ImGui.GetContentRegionAvail().X;

        if (alignment > 0f && available > width)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (available - width) * alignment);
        }

        ImGui.TextUnformatted(text);
    }

    /// <summary>弹性列宽只算一次并缓存，之后不再随可用宽度逐帧变化，免得把用户拖出来的宽度顶掉。</summary>
    private static float Cached(ref float cache, float fixedWidths, int columnCount, bool hasVerticalScrollbar = false)
    {
        if (cache <= 0f)
        {
            cache = TableLayout.FlexWidth(fixedWidths, columnCount, hasVerticalScrollbar);
        }

        return cache;
    }

    private void SetAllRules(Func<string, bool> selector)
    {
        foreach (var file in _files)
        {
            _config.SetSyncEnabled(file.FileName, selector(file.FileName));
        }

        _config.RulesReviewed = true;
        _config.Save();
    }

    private void RefreshFiles()
    {
        _folders.Refresh();
        _registry.RegisterBaseline(_folders.Folders, _folders.BaseDirectory);
        _files = [.. _folders.CollectSyncableFiles()];
        EnsureRulesInitialized();
    }

    /// <summary>首次启动（或出现新文件）时，把扫描到的文件补进配置，并按默认策略给初值。</summary>
    private void EnsureRulesInitialized()
    {
        var changed = false;

        // 清掉历史遗留的非法键（早期版本没做扩展名白名单，.rar / .old 之类也被记进来过）。
        foreach (var stale in _config.SyncRules.Keys
                     .Where(key => !key.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            _config.SyncRules.Remove(stale);
            changed = true;
        }

        foreach (var file in _files)
        {
            var key = file.FileName.ToUpperInvariant();
            if (_config.SyncRules.ContainsKey(key))
            {
                continue;
            }

            _config.SyncRules[key] = FileCatalog.DefaultEnabled(file.FileName);
            changed = true;
        }

        if (changed)
        {
            _config.Save();
        }
    }

    private void OpenDirectory()
    {
        var directory = _locator.BaseDirectory;
        if (string.IsNullOrEmpty(directory))
        {
            _status = "还没有找到存档目录";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _status = "打开目录失败：" + ex.Message;
        }
    }

    private static string FormatSizes(IReadOnlyList<long> sizes)
    {
        if (sizes.Count == 0)
        {
            return "-";
        }

        var shown = string.Join(" / ", sizes.Take(2).Select(FormatSize));

        return sizes.Count > 2 ? $"{shown} +{sizes.Count - 2}" : shown;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.##} MB",
    };
}
