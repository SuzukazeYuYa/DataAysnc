using System;
using Dalamud.Bindings.ImGui;

namespace FF14DataAysnc.UI;

/// <summary>
/// 表格列宽计算。表格统一用 <see cref="ImGuiTableFlags.SizingFixedFit"/>，这样写死的像素列宽
/// 才不会被 stretch 策略按内容比例摊平；弹性列的宽度在这里按可用宽度算出来。
/// </summary>
internal static class TableLayout
{
    private const float MinimumFlexWidth = 140f;

    /// <summary>
    /// 弹性列该占多宽：可用宽度扣掉固定列、单元格内边距、边框，以及有竖向滚动条时的滚动条宽度。
    /// </summary>
    public static float FlexWidth(float fixedWidths, int columnCount, bool hasVerticalScrollbar = false)
    {
        var style = ImGui.GetStyle();
        var reserved = style.CellPadding.X * 2f * columnCount + 4f;

        if (hasVerticalScrollbar)
        {
            reserved += style.ScrollbarSize;
        }

        return Math.Max(MinimumFlexWidth, ImGui.GetContentRegionAvail().X - fixedWidths - reserved);
    }
}
