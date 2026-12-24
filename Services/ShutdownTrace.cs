using System;
using System.IO;

namespace FF14DataAysnc.Services;

/// <summary>
/// 退出阶段的独立取证日志，追加写入 &lt;存档根&gt;\_FfxivDataSync\shutdown.log。
///
/// 为什么不走卫月日志：客户端退出时 Dalamud 的日志管道会先一步停止写入，
/// 卸载阶段打的 Warning 根本落不了盘（实测 dalamud.log 在退出前就不再增长）。
/// 这里一次 AppendAllText 直接落定，用来事后判断三件事：
///   · 登出事件到底在第几毫秒触发、type/code 是什么；
///   · 卸载流程有没有被调用；
///   · 同步是在客户端写完存档之后跑的，还是被进程结束掐断的。
/// </summary>
internal static class ShutdownTrace
{
    public const string FileName = "shutdown.log";

    public static void Write(string? baseDirectory, string message)
    {
        if (string.IsNullOrEmpty(baseDirectory))
        {
            return;
        }

        try
        {
            var directory = Path.Combine(baseDirectory, "_FfxivDataSync");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, FileName),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 取证失败不能影响退出流程。
        }
    }
}
