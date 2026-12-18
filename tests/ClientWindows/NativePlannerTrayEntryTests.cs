using System;
using System.IO;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public sealed class NativePlannerTrayEntryTests
{
    [Fact]
    public void TrayMenu_ExposesNativePlannerWithoutDroppingExistingCommands()
    {
        var trayCode = ReadTrayIcon();

        Assert.Contains(
            "menu.Items.Add(\"原生工作台\", null, (_, _) => OpenNativeWorkbenchWindow());",
            trayCode,
            StringComparison.Ordinal);
        Assert.Contains(
            "menu.Items.Add(\"原生今日\", null, (_, _) => OpenNativeTodayWindow());",
            trayCode,
            StringComparison.Ordinal);
        Assert.Contains(
            "menu.Items.Add(\"原生日历与任务\", null, (_, _) => OpenNativePlannerWindow());",
            trayCode,
            StringComparison.Ordinal);
        foreach (var command in new[]
                 {
                     "原生工作台",
                     "原生今日",
                     "原生日历与任务",
                     "打开笔记",
                     "新建笔记",
                     "返回正在录音的笔记",
                     "暂停笔记录音",
                     "继续笔记录音",
                     "停止并保存本次录音",
                     "打开状态中心",
                     "立即同步",
                     "Web 兼容：打开 Web 工作台",
                     "登录...",
                     "退出",
                 })
        {
            Assert.Contains($"\"{command}\"", trayCode, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpenNativeTodayWindow_UsesNativeSingletonAndDoesNotFallBackToBrowser()
    {
        var method = ExtractMethod(ReadTrayIcon(), "private static void OpenNativeTodayWindow()");

        Assert.Contains("App.ShowTodayWindow()", method, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenWebWorkbench", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Process.Start", method, StringComparison.Ordinal);
        Assert.DoesNotContain("WebView", method, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenNativePlannerWindow_UsesNativeSingletonAndDoesNotFallBackToBrowser()
    {
        var method = ExtractMethod(ReadTrayIcon(), "private static void OpenNativePlannerWindow()");

        Assert.Contains("App.ShowPlannerWindow()", method, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenWebWorkbench", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Process.Start", method, StringComparison.Ordinal);
        Assert.DoesNotContain("WebView", method, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenNativeWorkbenchWindow_UsesNativeSingletonAndDoesNotFallBackToBrowser()
    {
        var method = ExtractMethod(ReadTrayIcon(), "private static void OpenNativeWorkbenchWindow()");

        Assert.Contains("App.ShowWorkbenchWindow()", method, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenWebWorkbench", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Process.Start", method, StringComparison.Ordinal);
        Assert.DoesNotContain("WebView", method, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitWebCompatibilityEntryUsesSystemBrowserOnly()
    {
        var method = ExtractMethod(ReadTrayIcon(), "private static void OpenWebWorkbench()");

        Assert.Contains("WebCompatibilityLinks.Open", method, StringComparison.Ordinal);
        Assert.DoesNotContain("WebView", method, StringComparison.Ordinal);
        Assert.DoesNotContain("accessToken", method, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadTrayIcon()
    {
        var path = RepoPath("src", "client-windows", "Pim.Client.App", "TrayIcon.cs");
        return File.ReadAllText(path);
    }

    private static string ExtractMethod(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
        {
            throw new InvalidOperationException($"Could not find method {signature}.");
        }

        var end = source.IndexOf("\n    private static", start + signature.Length, StringComparison.Ordinal);
        return end < 0 ? source[start..] : source[start..end];
    }

    private static string RepoPath(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new FileNotFoundException($"Could not find repository file {Path.Combine(parts)}.");
    }
}
