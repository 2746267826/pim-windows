// A02-02 / A04-03 既有发行 EXE 旧笔记往返取证。
//
// 这个工具只做一件事：在 Windows 上把一个固定的已发行 ZIP 解出来，用其中的真实
// Pim.Client.App.exe 在隔离的 %LOCALAPPDATA%\PIM\Notes 里打开/编辑/保存/重开旧笔记，
// 再把每一步的窗口可见文本、note.json、versions/*.json 和散列记录下来。
//
// 它不是产品代码、也不参与门禁；由 release-legacy-roundtrip.yml 手动触发。
// 需要 UIAutomationClient 驱动真实 WPF 窗口，因此 TFM 为 net8.0-windows。

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;

namespace Pim.ReleaseRoundtrip;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly StringBuilder Log = new();
    private static readonly object LogSync = new();

    public static int Main(string[] args)
    {
        var options = Options.Parse(args);
        Directory.CreateDirectory(options.OutDir);
        var evidence = new JsonObject
        {
            ["tool"] = "Pim.ReleaseRoundtrip",
            ["startedUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["machine"] = Environment.MachineName,
            ["user"] = Environment.UserName,
            ["os"] = RuntimeInformation.OSDescription,
            ["dotnet"] = Environment.Version.ToString(),
            ["commandLine"] = Environment.CommandLine,
        };

        var exitCode = 0;
        try
        {
            VerifyRelease(options, evidence);
            VerifyCurrentSource(options, evidence);
            RunRoundtrips(options, evidence);
            if (evidence["scenarios"]!.AsObject().Any(pair =>
                    pair.Value is JsonObject scenario
                    && (scenario["blocked"] is not null
                        || scenario["error"] is not null
                        || scenario["assertions"] is not JsonArray assertions
                        || assertions.Count == 0
                        || assertions.Any(item => item?["result"]?.ToString() != "PASS"))))
            {
                exitCode = 1;
            }
        }
        catch (Exception ex)
        {
            exitCode = 2;
            evidence["fatal"] = new JsonObject
            {
                ["type"] = ex.GetType().FullName,
                ["message"] = ex.Message,
                ["stack"] = ex.ToString(),
            };
            Write("FATAL: " + ex);
        }
        finally
        {
            evidence["finishedUtc"] = DateTimeOffset.UtcNow.ToString("O");
            WriteReport(options, evidence);
        }

        return exitCode;
    }

    // ------------------------------------------------------------------ 发布资产

    private static void VerifyRelease(Options options, JsonObject evidence)
    {
        var release = new JsonObject
        {
            ["zipPath"] = options.ZipPath,
            ["tag"] = options.ReleaseTag,
            ["assetId"] = options.ReleaseAssetId,
            ["tagCommit"] = options.ReleaseCommit,
        };
        evidence["release"] = release;
        evidence["run"] = new JsonObject
        {
            ["url"] = options.RunUrl,
            ["runnerImage"] = options.RunnerImage,
            ["testedCurrentCommit"] = options.CurrentCommit,
        };

        if (!File.Exists(options.ZipPath))
        {
            throw new FileNotFoundException("发行 ZIP 不存在", options.ZipPath);
        }

        var zipInfo = new FileInfo(options.ZipPath);
        var zipSha = Sha256File(options.ZipPath);
        release["zipSize"] = zipInfo.Length;
        release["zipSha256"] = zipSha;
        release["zipShaMatchesPublishedDigest"] = string.Equals(
            zipSha,
            options.ExpectedZipSha256,
            StringComparison.OrdinalIgnoreCase);
        Check(
            evidence,
            "release.zip.sha256",
            options.ExpectedZipSha256,
            zipSha,
            string.Equals(zipSha, options.ExpectedZipSha256, StringComparison.OrdinalIgnoreCase));

        var entries = new JsonArray();
        string? packagedVersionText = null;
        using (var archive = ZipFile.OpenRead(options.ZipPath))
        {
            foreach (var entry in archive.Entries.OrderBy(entry => entry.FullName, StringComparer.Ordinal))
            {
                entries.Add(new JsonObject
                {
                    ["name"] = entry.FullName,
                    ["length"] = entry.Length,
                });

                if (string.Equals(entry.FullName, "VERSION", StringComparison.Ordinal)
                    && entry.Length <= 4096)
                {
                    using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                    packagedVersionText = reader.ReadToEnd().Trim();
                }
            }
        }

        release["entries"] = entries;
        release["entryCount"] = entries.Count;
        release["packagedVersion"] = packagedVersionText;
        Check(
            evidence,
            "release.zip.packagedVersion",
            "26.11.1262",
            packagedVersionText,
            string.Equals(packagedVersionText, "26.11.1262", StringComparison.Ordinal));
        var names = entries.Select(item => item!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        Check(
            evidence,
            "release.zip.containsPimClientAppExe",
            "Pim.Client.App.exe",
            names.Contains("Pim.Client.App.exe") ? "Pim.Client.App.exe" : "<missing>",
            names.Contains("Pim.Client.App.exe"));
        Check(
            evidence,
            "release.zip.containsPimClientCoreDll",
            "Pim.Client.Core.dll",
            names.Contains("Pim.Client.Core.dll") ? "Pim.Client.Core.dll" : "<missing>",
            names.Contains("Pim.Client.Core.dll"));

        if (Directory.Exists(options.ReleaseDir))
        {
            Directory.Delete(options.ReleaseDir, recursive: true);
        }

        ZipFile.ExtractToDirectory(options.ZipPath, options.ReleaseDir);
        var exePath = Path.Combine(options.ReleaseDir, "Pim.Client.App.exe");
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException("发行 ZIP 解压后缺少 Pim.Client.App.exe", exePath);
        }

        var exeVersion = FileVersionInfo.GetVersionInfo(exePath);
        release["exe"] = new JsonObject
        {
            ["path"] = exePath,
            ["sha256"] = Sha256File(exePath),
            ["fileVersion"] = exeVersion.FileVersion,
            ["productVersion"] = exeVersion.ProductVersion,
            ["productName"] = exeVersion.ProductName,
            ["originalFilename"] = exeVersion.OriginalFilename,
        };

        var coreDll = Path.Combine(options.ReleaseDir, "Pim.Client.Core.dll");
        if (File.Exists(coreDll))
        {
            var coreVersion = FileVersionInfo.GetVersionInfo(coreDll);
            release["coreDll"] = new JsonObject
            {
                ["path"] = coreDll,
                ["sha256"] = Sha256File(coreDll),
                ["fileVersion"] = coreVersion.FileVersion,
                ["productVersion"] = coreVersion.ProductVersion,
            };
        }

        var currentExe = Path.Combine(options.CurrentAppDir, "Pim.Client.App.exe");
        if (!File.Exists(currentExe))
        {
            throw new FileNotFoundException("当前分支发布目录缺少 Pim.Client.App.exe", currentExe);
        }

        var currentVersion = FileVersionInfo.GetVersionInfo(currentExe);
        evidence["current"] = new JsonObject
        {
            ["exePath"] = currentExe,
            ["sha256"] = Sha256File(currentExe),
            ["fileVersion"] = currentVersion.FileVersion,
            ["productVersion"] = currentVersion.ProductVersion,
            ["fileDescription"] = currentVersion.FileDescription,
            ["head"] = options.CurrentCommit,
            ["coreDllSha256"] = File.Exists(Path.Combine(options.CurrentAppDir, "Pim.Client.Core.dll"))
                ? Sha256File(Path.Combine(options.CurrentAppDir, "Pim.Client.Core.dll"))
                : null,
        };
        Write($"release zip sha256={zipSha} exe={exeVersion.FileVersion} current={currentVersion.FileVersion}");
    }

    private static void VerifyCurrentSource(Options options, JsonObject evidence)
    {
        var workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE");
        if (string.IsNullOrEmpty(workspace))
        {
            throw new InvalidOperationException("缺少 Windows 作业检出目录 GITHUB_WORKSPACE。");
        }

        var sourceHead = File.ReadAllText(Path.Combine(workspace, "tools", "ReleaseRoundtrip", "source-head.txt")).Trim();
        if (sourceHead.Length != 40 || !sourceHead.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException("source-head.txt 必须是 #70 的完整提交 SHA。");
        }

        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workspace,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[]
        {
            "diff", "--name-only", sourceHead, options.CurrentCommit, "--", ".",
            ":(exclude).github/workflows/release-legacy-roundtrip.yml",
            ":(exclude)docs/release-legacy-roundtrip-evidence.md",
            ":(exclude)tools/ReleaseRoundtrip/",
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var git = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 git 核验编译源码。");
        var difference = git.StandardOutput.ReadToEnd().Trim();
        git.WaitForExit();
        if (git.ExitCode != 0 || difference.Length != 0)
        {
            throw new InvalidOperationException($"发行取证作业源码与 #70 {sourceHead} 不一致：{difference}");
        }

        ((JsonObject)evidence["current"]!)["pr70SourceHead"] = sourceHead;
        Write($"verified Windows source head {sourceHead} against checkout {options.CurrentCommit}");
    }

    // ------------------------------------------------------------------ 隔离数据目录

    private static void RunRoundtrips(Options options, JsonObject evidence)
    {
        var isolation = new JsonObject();
        evidence["isolation"] = isolation;
        var originalLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        isolation["originalLocalAppData"] = originalLocalAppData;
        isolation["redirectTarget"] = options.AppDataDir;
        isolation["redirectProbe"] = RedirectLocalAppData(options.AppDataDir);
        isolation["redirectEffective"] = isolation["redirectProbe"]!["matches"]!.GetValue<bool>();
        isolation["notesRoot"] = Path.Combine(options.AppDataDir, "PIM", "Notes");
        isolation["originalNotesRoot"] = Path.Combine(originalLocalAppData, "PIM", "Notes");

        var scenarios = new JsonObject();
        evidence["scenarios"] = scenarios;
        try
        {
            var notesRoot = Path.Combine(options.AppDataDir, "PIM", "Notes");
            ResetDirectory(notesRoot);
            RunLegacyRoundtrip(options, notesRoot, scenarios);
            RunCurrentOnLegacy(options, notesRoot, scenarios);
            RunKnownFixture(options, notesRoot, scenarios);
            RunUnknownEditTimeFixture(options, notesRoot, scenarios);
            RunMixedLibraryFixture(options, notesRoot, scenarios);
        }
        finally
        {
            RestoreLocalAppData();
            isolation["originalNotesRootNoteCount"] = Directory.Exists(isolation["originalNotesRoot"]!.GetValue<string>())
                ? Directory.EnumerateFiles(isolation["originalNotesRoot"]!.GetValue<string>(), "note.json", SearchOption.AllDirectories).Count()
                : 0;
            evidence["appLogs"] = CopyAppLogs(options);
        }
    }

    private static JsonArray CopyAppLogs(Options options)
    {
        var copied = new JsonArray();
        var logDir = Path.Combine(options.AppDataDir, "PIM", "logs");
        if (!Directory.Exists(logDir))
        {
            return copied;
        }

        var targetDir = Path.Combine(options.OutDir, "app-logs");
        Directory.CreateDirectory(targetDir);
        foreach (var path in Directory.EnumerateFiles(logDir, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var target = Path.Combine(targetDir, Path.GetRelativePath(logDir, path));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(path, target, overwrite: true);
            copied.Add(new JsonObject
            {
                ["path"] = Path.GetRelativePath(logDir, path).Replace('\\', '/'),
                ["length"] = new FileInfo(path).Length,
                ["sha256"] = Sha256File(path),
            });
        }

        return copied;
    }

    private static JsonObject RedirectLocalAppData(string target)
    {
        var result = new JsonObject
        {
            ["target"] = target,
            ["matches"] = false,
        };
        Directory.CreateDirectory(target);
        try
        {
            using var userShell = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            using var shell = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders");
            result["previousUserShell"] = userShell?.GetValue("Local AppData")?.ToString();
            result["previousShell"] = shell?.GetValue("Local AppData")?.ToString();
            userShell?.SetValue("Local AppData", target, Microsoft.Win32.RegistryValueKind.ExpandString);
            shell?.SetValue("Local AppData", target, Microsoft.Win32.RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            result["registryError"] = ex.ToString();
        }

        // 新建进程才能看到 known-folder 改动，所以用一个 PowerShell 探针回读。
        try
        {
            var probe = RunProcess(
                "powershell.exe",
                "-NoProfile -NonInteractive -Command \"[Environment]::GetFolderPath('LocalApplicationData')\"",
                timeout: TimeSpan.FromSeconds(60));
            var value = (probe.StdOut ?? string.Empty).Trim();
            result["probeValue"] = value;
            result["probeExitCode"] = probe.ExitCode;
            result["matches"] = string.Equals(
                Path.GetFullPath(value).TrimEnd('\\'),
                Path.GetFullPath(target).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            result["probeError"] = ex.ToString();
        }

        return result;
    }

    private static void RestoreLocalAppData()
    {
        try
        {
            using var userShell = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
                writable: true);
            using var shell = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders",
                writable: true);
            var userShellValue = userShell?.GetValue("Local AppData")?.ToString();
            var shellValue = shell?.GetValue("Local AppData")?.ToString();
            if (userShellValue?.StartsWith("%", StringComparison.Ordinal) != true)
            {
                userShell?.SetValue(
                    "Local AppData",
                    @"%USERPROFILE%\AppData\Local",
                    Microsoft.Win32.RegistryValueKind.ExpandString);
            }

            if (shellValue?.StartsWith("%", StringComparison.Ordinal) != true)
            {
                shell?.SetValue(
                    "Local AppData",
                    @"%USERPROFILE%\AppData\Local",
                    Microsoft.Win32.RegistryValueKind.String);
            }

            Write("restored Local AppData known folder");
        }
        catch (Exception ex)
        {
            Write("restore Local AppData failed: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ 旧发行 EXE 往返

    private static void RunLegacyRoundtrip(Options options, string notesRoot, JsonObject scenarios)
    {
        var scenario = new JsonObject
        {
            ["description"] = "用已发行 windows-v26.11.1262 的真实 EXE 新建、编辑、保存、关闭、重开旧笔记。",
            ["notesRoot"] = notesRoot,
        };
        scenarios["legacy-create-edit-reopen"] = scenario;
        var steps = new JsonArray();
        scenario["steps"] = steps;
        var exe = Path.Combine(options.ReleaseDir, "Pim.Client.App.exe");
        scenario["releaseExe"] = exe;
        scenario["releaseExeVersion"] = FileVersionInfo.GetVersionInfo(exe).FileVersion;

        AppSession? session = null;
        try
        {
            session = AppSession.Launch(exe, options, "legacy-create");
            var window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "旧发行 EXE 未在超时内出现笔记窗口；详见 ui-dumps。";
                return;
            }

            steps.Add(SnapshotStep("legacy-start", notesRoot, options, CaptureUi(window), null));

            var newNote = FindNewNoteButton(window);
            if (newNote is null || !TryInvoke(newNote))
            {
                scenario["blocked"] = "找不到“＋ 新建笔记”按钮。";
                return;
            }

            // 仅创建：不输入任何文字，抓 CreateAsync 写出的 Initial 检查点。
            var initial = WaitForNoteState(
                notesRoot,
                TimeSpan.FromSeconds(40),
                note => string.Equals(note.Title, "未命名笔记", StringComparison.Ordinal)
                    && string.Equals(note.Markdown ?? string.Empty, string.Empty, StringComparison.Ordinal)
                    && note.Versions.Count == 1);
            steps.Add(SnapshotStep("legacy-created-only", notesRoot, options, CaptureUi(window), initial));
            if (initial?.Note is null)
            {
                scenario["blocked"] = "旧发行 EXE 新建后未在超时内写出完整 note.json。";
                return;
            }

            var noteId = Guid.Parse(initial.Note["noteId"]!.ToString());
            scenario["noteId"] = noteId.ToString("D");

            var titleBox = WaitForTitleBox(window, TimeSpan.FromSeconds(30));
            if (titleBox is null)
            {
                scenario["blocked"] = "找不到标题框 TitleBox。";
                return;
            }

            TrySetValue(titleBox, "旧发行·A02往返");
            var bodyEditor = WaitForBodyEditor(window, TimeSpan.FromSeconds(30));
            if (bodyEditor is null)
            {
                scenario["blocked"] = "找不到正文编辑框。";
                return;
            }

            var bodyTitle = WaitForTitleBox(window, TimeSpan.FromSeconds(10));
            TrySetValue(bodyEditor, "梯度下降 旧发行正文");
            var firstEdit = WaitForNoteState(
                notesRoot,
                TimeSpan.FromSeconds(40),
                note => (note.Markdown ?? string.Empty).Contains("旧发行正文", StringComparison.Ordinal));
            steps.Add(SnapshotStep("legacy-first-edit", notesRoot, options, CaptureUi(window), firstEdit));

            // 第二次编辑：编辑时间必须晚于创建检查点。
            bodyEditor = FindBodyEditor(window) ?? bodyEditor;
            TrySetValue(bodyEditor, "梯度下降 旧发行正文\n\n第二段 旧发行编辑");
            var secondEdit = WaitForNoteState(
                notesRoot,
                TimeSpan.FromSeconds(40),
                note => (note.Markdown ?? string.Empty).Contains("第二段 旧发行编辑", StringComparison.Ordinal));
            steps.Add(SnapshotStep("legacy-second-edit", notesRoot, options, CaptureUi(window), secondEdit));
            AddLegacyAssertions(ScenarioAssertions(scenario), initial, firstEdit, secondEdit);

            session.CloseNotesWindowAndStop();
            session = null;
            var closedState = ReadNoteState(notesRoot, noteId);
            steps.Add(SnapshotStep("legacy-closed", notesRoot, options, null, closedState));
            CompareFiles(
                ScenarioAssertions(scenario),
                "legacy.closeKeepsFiles",
                steps[^2] as JsonObject,
                steps[^1] as JsonObject);

            // 重开：真实 EXE 新进程再读一次，内容与身份必须保持。
            session = AppSession.Launch(exe, options, "legacy-reopen");
            window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "旧发行 EXE 重开时未出现笔记窗口。";
                return;
            }

            var reopened = WaitForNoteState(
                notesRoot,
                TimeSpan.FromSeconds(30),
                note => (note.Markdown ?? string.Empty).Contains("第二段 旧发行编辑", StringComparison.Ordinal));
            steps.Add(SnapshotStep("legacy-reopened", notesRoot, options, CaptureUi(window), reopened));
            var reopenAssertions = ScenarioAssertions(scenario);
            Assertion(
                reopenAssertions,
                "legacy.reopen.noteId",
                closedState.Note?["noteId"]?.ToString(),
                reopened?.Note?["noteId"]?.ToString(),
                string.Equals(
                    closedState.Note?["noteId"]?.ToString(),
                    reopened?.Note?["noteId"]?.ToString(),
                    StringComparison.OrdinalIgnoreCase));
            Assertion(
                reopenAssertions,
                "legacy.reopen.currentVersionId",
                closedState.Note?["currentVersionId"]?.ToString(),
                reopened?.Note?["currentVersionId"]?.ToString(),
                string.Equals(
                    closedState.Note?["currentVersionId"]?.ToString(),
                    reopened?.Note?["currentVersionId"]?.ToString(),
                    StringComparison.OrdinalIgnoreCase));
            Assertion(
                reopenAssertions,
                "legacy.reopen.createdAt",
                closedState.Note?["createdAt"]?.ToString(),
                reopened?.Note?["createdAt"]?.ToString(),
                string.Equals(
                    closedState.Note?["createdAt"]?.ToString(),
                    reopened?.Note?["createdAt"]?.ToString(),
                    StringComparison.Ordinal));
            Assertion(
                reopenAssertions,
                "legacy.reopen.updatedAt",
                closedState.Note?["updatedAt"]?.ToString(),
                reopened?.Note?["updatedAt"]?.ToString(),
                string.Equals(
                    closedState.Note?["updatedAt"]?.ToString(),
                    reopened?.Note?["updatedAt"]?.ToString(),
                    StringComparison.Ordinal));
            Assertion(
                reopenAssertions,
                "legacy.reopen.versionCount",
                closedState.Versions.Count.ToString(),
                reopened?.Versions.Count.ToString(),
                reopened is not null && reopened.Versions.Count == closedState.Versions.Count);
            session.CloseNotesWindowAndStop();
            session = null;
        }
        catch (Exception ex)
        {
            scenario["error"] = ex.ToString();
            Write("legacy scenario error: " + ex);
        }
        finally
        {
            session?.Dispose();
        }
    }

    private static void AddLegacyAssertions(
        JsonArray assertions,
        NoteState? initial,
        NoteState? firstEdit,
        NoteState? secondEdit)
    {
        if (initial?.Note is null || firstEdit?.Note is null || secondEdit?.Note is null)
        {
            Assertion(assertions, "legacy.statesReadable", "initial/firstEdit/secondEdit 均可读", "missing", false);
            return;
        }

        var initialNote = initial.Note!;
        var firstNote = firstEdit.Note!;
        var secondNote = secondEdit.Note!;
        var initialChain = InspectChain(initial);
        var firstChain = InspectChain(firstEdit);
        var secondChain = InspectChain(secondEdit);
        var sameNoteId = new[]
        {
            initialNote["noteId"]?.ToString(),
            firstNote["noteId"]?.ToString(),
            secondNote["noteId"]?.ToString(),
        }.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;

        Assertion(
            assertions,
            "legacy.sameNoteId",
            initialNote["noteId"]?.ToString(),
            $"{firstNote["noteId"]} / {secondNote["noteId"]}",
            sameNoteId);
        Assertion(
            assertions,
            "legacy.createdOnly.singleInitialVersion",
            "1 Initial，parent=null",
            $"initial={initialChain.InitialCount} chain={initialChain.ChainLength} reasons={initialChain.Reasons}",
            initialChain.InitialCount == 1
            && initialChain.ChainLength == 1
            && initial.Versions.Count == 1
            && initial.Versions[0]["parentVersionId"] is null);
        Assertion(
            assertions,
            "legacy.createdOnly.createdEqualsUpdated",
            initialNote["createdAt"]?.ToString(),
            initialNote["updatedAt"]?.ToString(),
            ParseTime(initialNote["createdAt"]?.ToString()) == ParseTime(initialNote["updatedAt"]?.ToString()));
        var initialKeys = initialNote["keys"]?.AsArray().Select(key => key?.ToString() ?? string.Empty).ToArray() ?? [];
        var expectedKeys = new[]
        {
            "schemaVersion", "noteId", "createdAt", "updatedAt",
            "currentVersionId", "title", "markdown", "materials", "serverSource",
        };
        Assertion(
            assertions,
            "legacy.createdOnly.noteFieldSet",
            string.Join("/", expectedKeys),
            string.Join("/", initialKeys),
            expectedKeys.All(key => initialKeys.Contains(key, StringComparer.Ordinal)));
        Assertion(
            assertions,
            "legacy.createdOnly.currentVersionIsInitial",
            initial.Versions[0]["versionId"]?.ToString(),
            initialNote["currentVersionId"]?.ToString(),
            string.Equals(
                initial.Versions[0]["versionId"]?.ToString(),
                initialNote["currentVersionId"]?.ToString(),
                StringComparison.OrdinalIgnoreCase));

        Assertion(
            assertions,
            "legacy.createdAtPreservedAcrossEdits",
            initialNote["createdAt"]?.ToString(),
            $"{firstNote["createdAt"]} -> {secondNote["createdAt"]}",
            ParseTime(initialNote["createdAt"]?.ToString()) == ParseTime(firstNote["createdAt"]?.ToString())
            && ParseTime(initialNote["createdAt"]?.ToString()) == ParseTime(secondNote["createdAt"]?.ToString()));
        Assertion(
            assertions,
            "legacy.updatedAtAdvancesPerEdit",
            $"{initialNote["updatedAt"]} -> {firstNote["updatedAt"]} -> {secondNote["updatedAt"]}",
            secondNote["updatedAt"]?.ToString(),
            ParseTime(firstNote["updatedAt"]?.ToString()) > ParseTime(initialNote["updatedAt"]?.ToString())
            && ParseTime(secondNote["updatedAt"]?.ToString()) > ParseTime(firstNote["updatedAt"]?.ToString()));
        Assertion(
            assertions,
            "legacy.markdownEdited",
            "包含 旧发行正文 与 第二段 旧发行编辑",
            secondNote["markdown"]?.ToString(),
            (secondNote["markdown"]?.ToString() ?? string.Empty).Contains("旧发行正文", StringComparison.Ordinal)
            && (secondNote["markdown"]?.ToString() ?? string.Empty).Contains("第二段 旧发行编辑", StringComparison.Ordinal));
        Assertion(
            assertions,
            "legacy.versionChain",
            "单一 Initial 起点、无孤儿、head=ManualSave 且与 note.currentVersionId 一致",
            $"first={firstChain} second={secondChain}",
            firstChain.InitialCount == 1
            && firstChain.OrphanCount == 0
            && firstChain.CurrentVersionIsHead
            && firstChain.ChainLength >= 2
            && string.Equals(firstChain.HeadReason, "ManualSave", StringComparison.Ordinal)
            && secondChain.InitialCount == 1
            && secondChain.OrphanCount == 0
            && secondChain.CurrentVersionIsHead
            && secondChain.ChainLength >= firstChain.ChainLength
            && string.Equals(secondChain.HeadReason, "ManualSave", StringComparison.Ordinal));
        Assertion(
            assertions,
            "legacy.noteUpdatedAtMatchesHeadVersionCreatedAt",
            secondChain.HeadCreatedAt?.ToString("O") ?? "<null>",
            secondNote["updatedAt"]?.ToString(),
            ParseTime(secondChain.HeadCreatedAt?.ToString("O")) == ParseTime(secondNote["updatedAt"]?.ToString()));
    }

    private sealed record VersionChain(
        int InitialCount,
        int OrphanCount,
        int ChainLength,
        bool CurrentVersionIsHead,
        string? HeadReason,
        DateTimeOffset? HeadCreatedAt,
        string Reasons)
    {
        public override string ToString()
            => $"initial={InitialCount} orphans={OrphanCount} chain={ChainLength} head={HeadReason} reasons={Reasons}";
    }

    private static VersionChain InspectChain(NoteState state)
    {
        var byId = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in state.Versions)
        {
            if (version["versionId"]?.ToString() is { Length: > 0 } id)
            {
                byId[id] = version;
            }
        }

        var initial = byId.Values
            .Where(version => string.Equals(version["reason"]?.ToString(), "Initial", StringComparison.Ordinal))
            .ToArray();
        var chainLength = 0;
        JsonObject? head = null;
        if (initial.Length == 1)
        {
            var current = initial[0];
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (current is not null)
            {
                var id = current["versionId"]!.ToString();
                if (!visited.Add(id))
                {
                    break;
                }

                chainLength++;
                head = current;
                var headId = id;
                current = byId.Values.FirstOrDefault(version => string.Equals(
                    version["parentVersionId"]?.ToString(),
                    headId,
                    StringComparison.OrdinalIgnoreCase));
            }
        }

        return new VersionChain(
            initial.Length,
            byId.Count - chainLength,
            chainLength,
            head is not null && string.Equals(
                head["versionId"]?.ToString(),
                state.Note?["currentVersionId"]?.ToString(),
                StringComparison.OrdinalIgnoreCase),
            head?["reason"]?.ToString(),
            head is null ? null : ParseTime(head["createdAt"]?.ToString()),
            string.Join(",", state.Versions.Select(version => version["reason"]?.ToString())));
    }

    private static void CompareFiles(JsonArray assertions, string id, JsonObject? beforeStep, JsonObject? afterStep)
    {
        var before = HashFiles(beforeStep);
        var after = HashFiles(afterStep);
        var same = before.Count == after.Count
            && before.All(pair => after.TryGetValue(pair.Key, out var sha) && string.Equals(sha, pair.Value, StringComparison.Ordinal));
        Assertion(
            assertions,
            id,
            $"文件集合与 SHA-256 不变（{before.Count} 个）",
            $"before={before.Count} after={after.Count} changed={before.Count(pair => !after.TryGetValue(pair.Key, out var sha) || !string.Equals(sha, pair.Value, StringComparison.Ordinal))}",
            same);
    }

    private static Dictionary<string, string> HashFiles(JsonObject? step)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (step?["files"] is JsonArray files)
        {
            foreach (var item in files.OfType<JsonObject>())
            {
                var path = item["path"]?.ToString();
                var sha = item["sha256"]?.ToString();
                if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(sha))
                {
                    result[path] = sha;
                }
            }
        }

        return result;
    }

    // ------------------------------------------------------------------ 当前版本打开旧数据

    private static void RunCurrentOnLegacy(Options options, string notesRoot, JsonObject scenarios)
    {
        var legacyRows = ReadNoteStates(notesRoot);
        var legacyNote = legacyRows.FirstOrDefault()?.Note;
        var scenario = new JsonObject
        {
            ["description"] = "当前 #70 head 打开旧发行 EXE 写出的数据，编辑保存并重开，核对身份/时间/内容。",
            ["notesRoot"] = notesRoot,
            ["noteId"] = legacyNote?["noteId"]?.ToString(),
        };
        scenarios["current-on-legacy"] = scenario;
        var steps = new JsonArray();
        scenario["steps"] = steps;
        var exe = Path.Combine(options.CurrentAppDir, "Pim.Client.App.exe");
        scenario["currentExe"] = exe;
        scenario["currentExeVersion"] = FileVersionInfo.GetVersionInfo(exe).FileVersion;

        if (legacyNote is null)
        {
            scenario["blocked"] = "旧发行场景没有留下可读的 note.json，无法验证当前版本读回。";
            Assertion(ScenarioAssertions(scenario), "current.prerequisite", "旧发行 note.json 存在", "missing", false);
            return;
        }

        AppSession? session = null;
        try
        {
            session = AppSession.Launch(exe, options, "current-open-legacy");
            var window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "当前版本未在超时内出现笔记窗口。";
                return;
            }

            if (!TryShowLibrary(window))
            {
                Write("current-on-legacy: library panel did not expand; rows may be unavailable");
            }

            var before = ReadNoteState(notesRoot, Guid.Parse(legacyNote["noteId"]!.ToString()));
            var uiBefore = CaptureUi(window);
            steps.Add(SnapshotStep("current-opened-legacy", notesRoot, options, uiBefore, before));
            var assertions = ScenarioAssertions(scenario);
            var createdText = FormatListTimestamp(before.Note?["createdAt"]?.ToString());
            var updatedText = FormatListTimestamp(before.Note?["updatedAt"]?.ToString());
            scenario["expectedRowTexts"] = new JsonObject
            {
                ["created"] = "创建 " + createdText,
                ["updated"] = "最后编辑 " + updatedText,
            };
            Assertion(
                assertions,
                "current.listShowsCreatedFromReleaseFile",
                "创建 " + createdText,
                string.Join(" | ", uiBefore.RowTexts),
                uiBefore.RowTexts.Any(text => text.Contains("创建 " + createdText, StringComparison.Ordinal)));
            Assertion(
                assertions,
                "current.listShowsUpdatedFromReleaseFile",
                "最后编辑 " + updatedText,
                string.Join(" | ", uiBefore.RowTexts),
                uiBefore.RowTexts.Any(text => text.Contains("最后编辑 " + updatedText, StringComparison.Ordinal)));

            var titleBox = WaitForTitleBox(window, TimeSpan.FromSeconds(20));
            var bodyEditor = FindBodyEditor(window);
            if (titleBox is null || bodyEditor is null)
            {
                scenario["blocked"] = "当前版本笔记窗口缺少标题或正文编辑框。";
                return;
            }

            var text = TryGetValue(bodyEditor) ?? string.Empty;
            scenario["textBeforeEdit"] = text;
            TrySetValue(bodyEditor, text + "\n\n当前版本编辑 梯度");
            var after = WaitForNoteState(
                notesRoot,
                TimeSpan.FromSeconds(40),
                note => (note.Markdown ?? string.Empty).Contains("当前版本编辑 梯度", StringComparison.Ordinal));
            steps.Add(SnapshotStep("current-edited-legacy", notesRoot, options, CaptureUi(window), after));
            if (after is null)
            {
                scenario["blocked"] = "当前版本编辑后未在超时内写出包含新内容的 note.json。";
                Assertion(assertions, "current.editPersisted", "note.json 含 当前版本编辑 梯度", "timeout", false);
                return;
            }

            var beforeChain = InspectChain(before);
            var afterChain = InspectChain(after);
            Assertion(
                assertions,
                "current.createdAtPreservedFromRelease",
                before.Note?["createdAt"]?.ToString(),
                after.Note?["createdAt"]?.ToString(),
                ParseTime(before.Note?["createdAt"]?.ToString()) == ParseTime(after.Note?["createdAt"]?.ToString()));
            Assertion(
                assertions,
                "current.updatedAtAdvanced",
                before.Note?["updatedAt"]?.ToString(),
                after.Note?["updatedAt"]?.ToString(),
                ParseTime(after.Note?["updatedAt"]?.ToString()) > ParseTime(before.Note?["updatedAt"]?.ToString()));
            Assertion(
                assertions,
                "current.markdownPreservesReleaseText",
                "旧发行两段正文都保留",
                after.Note?["markdown"]?.ToString(),
                (after.Note?["markdown"]?.ToString() ?? string.Empty).Contains("旧发行正文", StringComparison.Ordinal)
                && (after.Note?["markdown"]?.ToString() ?? string.Empty).Contains("第二段 旧发行编辑", StringComparison.Ordinal));
            Assertion(
                assertions,
                "current.versionChainExtendsByOne",
                $"old chain={beforeChain}",
                $"new chain={afterChain}",
                beforeChain.InitialCount == 1
                && afterChain.InitialCount == 1
                && afterChain.OrphanCount == 0
                && afterChain.ChainLength == beforeChain.ChainLength + 1
                && afterChain.CurrentVersionIsHead
                && string.Equals(afterChain.HeadReason, "ManualSave", StringComparison.Ordinal));
            Assertion(
                assertions,
                "current.noteJsonHasNoUpdatedAtMillis",
                "absent",
                after.Note?["keys"]?.ToJsonString() ?? string.Empty,
                !(after.Note?["keys"]?.AsArray().Any(item => string.Equals(item?.ToString(), "updatedAtMillis", StringComparison.Ordinal)) ?? true));
            Assertion(
                assertions,
                "current.noteJsonKeepsReleaseFields",
                "schemaVersion/noteId/createdAt/updatedAt/currentVersionId/title/markdown/materials/serverSource",
                after.Note?["keys"]?.ToJsonString() ?? string.Empty,
                new[] { "schemaVersion", "noteId", "createdAt", "updatedAt", "currentVersionId", "title", "markdown", "materials", "serverSource" }
                    .All(key => after.Note?["keys"]?.AsArray().Any(item => string.Equals(item?.ToString(), key, StringComparison.Ordinal)) == true));

            session.CloseNotesWindowAndStop();
            session = null;
            var closedState = ReadNoteState(notesRoot, Guid.Parse(legacyNote["noteId"]!.ToString()));
            steps.Add(SnapshotStep("current-closed", notesRoot, options, null, closedState));
            CompareFiles(assertions, "current.closeKeepsFiles", steps[^2] as JsonObject, steps[^1] as JsonObject);

            session = AppSession.Launch(exe, options, "current-reopen");
            window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "当前版本重开时未出现笔记窗口。";
                return;
            }

            var reopened = WaitForNoteState(
                notesRoot,
                TimeSpan.FromSeconds(30),
                note => (note.Markdown ?? string.Empty).Contains("当前版本编辑 梯度", StringComparison.Ordinal));
            steps.Add(SnapshotStep("current-reopened", notesRoot, options, CaptureUi(window), reopened));
            Assertion(
                assertions,
                "current.reopenKeepsContent",
                "当前版本编辑 梯度",
                reopened?.Note?["markdown"]?.ToString(),
                (reopened?.Note?["markdown"]?.ToString() ?? string.Empty).Contains("当前版本编辑 梯度", StringComparison.Ordinal));
            Assertion(
                assertions,
                "current.reopenKeepsIdentityAndTimes",
                closedState.Note?["noteId"] + " / " + closedState.Note?["updatedAt"],
                reopened?.Note?["noteId"] + " / " + reopened?.Note?["updatedAt"],
                string.Equals(
                    closedState.Note?["noteId"]?.ToString(),
                    reopened?.Note?["noteId"]?.ToString(),
                    StringComparison.OrdinalIgnoreCase)
                && ParseTime(closedState.Note?["updatedAt"]?.ToString()) == ParseTime(reopened?.Note?["updatedAt"]?.ToString()));
            session.CloseNotesWindowAndStop();
            session = null;

            // 第三段：旧发行 EXE 再读回当前候选写出的固定版本。只读打开并核对
            // 身份、正文、创建/编辑时间与版本链；关闭后文件哈希不得变化。
            var legacyExe = Path.Combine(options.ReleaseDir, "Pim.Client.App.exe");
            var noteId = Guid.Parse(legacyNote["noteId"]!.ToString());
            var expectedTitle = before.Note?["title"]?.ToString() ?? string.Empty;
            session = AppSession.Launch(legacyExe, options, "legacy-read-current");
            window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "旧发行 EXE 再读回时未出现笔记窗口。";
                Assertion(assertions, "legacyAfterCurrent.window", "旧发行笔记窗口", "missing", false);
                return;
            }

            TryShowLibrary(window);
            var legacyReadUi = CaptureUi(window);
            steps.Add(SnapshotStep("legacy-read-current-opened", notesRoot, options, legacyReadUi, ReadNoteState(notesRoot, noteId)));
            Assertion(
                assertions,
                "legacyAfterCurrent.listShowsCurrentNote",
                expectedTitle,
                string.Join(" | ", legacyReadUi.RowTexts),
                legacyReadUi.RowTexts.Any(text => text.Contains(expectedTitle, StringComparison.Ordinal)));
            Assertion(
                assertions,
                "legacyAfterCurrent.selectsCurrentNote",
                expectedTitle,
                legacyReadUi.RowTexts.FirstOrDefault(text => text.Contains(expectedTitle, StringComparison.Ordinal)) ?? "<missing>",
                !string.IsNullOrEmpty(expectedTitle) && TrySelectNoteRow(window, expectedTitle));

            var legacyRead = WaitForNoteState(
                notesRoot,
                TimeSpan.FromSeconds(30),
                note => (note.Markdown ?? string.Empty).Contains("当前版本编辑 梯度", StringComparison.Ordinal))
                ?? ReadNoteState(notesRoot, noteId);
            var legacyReadChain = InspectChain(legacyRead);
            Assertion(
                assertions,
                "legacyAfterCurrent.sameNoteId",
                noteId.ToString(),
                legacyRead.Note?["noteId"]?.ToString(),
                string.Equals(legacyRead.Note?["noteId"]?.ToString(), noteId.ToString(), StringComparison.OrdinalIgnoreCase));
            Assertion(
                assertions,
                "legacyAfterCurrent.readsCurrentMarkdown",
                "当前版本编辑 梯度 + 旧发行两段正文",
                legacyRead.Note?["markdown"]?.ToString(),
                (legacyRead.Note?["markdown"]?.ToString() ?? string.Empty).Contains("当前版本编辑 梯度", StringComparison.Ordinal)
                && (legacyRead.Note?["markdown"]?.ToString() ?? string.Empty).Contains("第二段 旧发行编辑", StringComparison.Ordinal));
            Assertion(
                assertions,
                "legacyAfterCurrent.keepsCreatedAndUpdated",
                closedState.Note?["createdAt"] + " / " + closedState.Note?["updatedAt"],
                legacyRead.Note?["createdAt"] + " / " + legacyRead.Note?["updatedAt"],
                ParseTime(legacyRead.Note?["createdAt"]?.ToString()) == ParseTime(closedState.Note?["createdAt"]?.ToString())
                && ParseTime(legacyRead.Note?["updatedAt"]?.ToString()) == ParseTime(closedState.Note?["updatedAt"]?.ToString()));
            Assertion(
                assertions,
                "legacyAfterCurrent.versionChainReadable",
                "initial=1 orphans=0 chain=4 head=ManualSave",
                legacyReadChain.ToString(),
                legacyReadChain.InitialCount == 1
                && legacyReadChain.OrphanCount == 0
                && legacyReadChain.ChainLength == 4
                && legacyReadChain.CurrentVersionIsHead
                && string.Equals(legacyReadChain.HeadReason, "ManualSave", StringComparison.Ordinal));
            var legacyTitleBox = WaitForTitleBox(window, TimeSpan.FromSeconds(20));
            Assertion(
                assertions,
                "legacyAfterCurrent.titleBox",
                expectedTitle,
                legacyTitleBox is null ? "<no TitleBox>" : TryGetValue(legacyTitleBox),
                legacyTitleBox is not null && string.Equals(TryGetValue(legacyTitleBox), expectedTitle, StringComparison.Ordinal));
            session.CloseNotesWindowAndStop();
            session = null;
            var legacyClosed = ReadNoteState(notesRoot, noteId);
            steps.Add(SnapshotStep("legacy-read-current-closed", notesRoot, options, null, legacyClosed));
            CompareFiles(assertions, "legacyAfterCurrent.closeKeepsFiles", steps[^2] as JsonObject, steps[^1] as JsonObject);
        }
        catch (Exception ex)
        {
            scenario["error"] = ex.ToString();
            Write("current scenario error: " + ex);
        }
        finally
        {
            session?.Dispose();
        }
    }

    // ------------------------------------------------------------------ #633 已知时间夹具

    private static void RunKnownFixture(Options options, string notesRoot, JsonObject scenarios)
    {
        var scenario = new JsonObject
        {
            ["description"] = "#633 已知编辑时间旧链：9/1 创建、9/12 最后编辑。用旧发行 EXE 打开、编辑、保存、重开。",
            ["provenance"] = "合成夹具，字段形状逐字取自 windows-v26.11.1262 实际写出的 note.json / version JSON（见 legacy-create-edit-reopen 的 files/ 快照）。",
        };
        scenarios["known-edit-time-fixture"] = scenario;
        var steps = new JsonArray();
        scenario["steps"] = steps;
        var assertions = ScenarioAssertions(scenario);
        var noteId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var versionId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var createdAt = "2026-09-01T08:00:00+00:00";
        var updatedAt = "2026-09-12T10:00:00+00:00";
        var title = "甲二·已知编辑时间";
        var exe = Path.Combine(options.ReleaseDir, "Pim.Client.App.exe");
        AppSession? session = null;
        try
        {
            WriteFixture(notesRoot, noteId, versionId, createdAt, updatedAt, title, "梯度下降 已知编辑", includeUpdatedAt: true);
            var seeded = ReadNoteState(notesRoot, noteId);
            steps.Add(SnapshotStep("known-seeded", notesRoot, options, null, seeded));

            session = AppSession.Launch(exe, options, "known-fixture");
            var window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "旧发行 EXE 未出现笔记窗口。";
                return;
            }

            TryShowLibrary(window);
            var ui = CaptureUi(window);
            steps.Add(SnapshotStep("known-opened", notesRoot, options, ui, ReadNoteState(notesRoot, noteId)));
            // windows-v26.11.1262 的 NativeNotesWindow.xaml 用 DisplayMemberPath="Title"，
            // 列表项只渲染标题；创建/编辑时间只存在于绑定对象与自动化 Name 里。
            // 因此这里断言“列表含该行 + 该行携带夹具两时间”，而不是断言界面模板文本。
            var summaryCreated = ParseTime(createdAt).ToString();
            var summaryUpdated = ParseTime(updatedAt).ToString();
            Assertion(
                assertions,
                "known.releaseListsFixtureRow",
                title,
                string.Join(" | ", ui.AllTexts),
                ui.AllTexts.Any(text => string.Equals(text, title, StringComparison.Ordinal)));
            Assertion(
                assertions,
                "known.releaseRowExposesFixtureTimes",
                $"CreatedAt = {summaryCreated} / UpdatedAt = {summaryUpdated}",
                string.Join(" | ", ui.RowTexts),
                ui.RowTexts.Any(row => row.Contains(title, StringComparison.Ordinal)
                    && row.Contains("CreatedAt = " + summaryCreated, StringComparison.Ordinal)
                    && row.Contains("UpdatedAt = " + summaryUpdated, StringComparison.Ordinal)));
            Assertion(
                assertions,
                "known.releaseListRendersTitlesOnly",
                "旧发行列表不出现“创建/最后编辑”模板文本（DisplayMemberPath=Title）",
                string.Join(" | ", ui.AllTexts),
                !ui.AllTexts.Any(text => text.Contains("创建 ", StringComparison.Ordinal)
                    || text.Contains("最后编辑 ", StringComparison.Ordinal)));

            // 库里有真实旧笔记，默认选中 updatedAt 最新的那条；必须显式选中夹具行，
            // 否则会把编辑写到真实旧笔记上。
            Assertion(
                assertions,
                "known.releaseSelectsFixtureRow",
                title,
                ui.RowTexts.FirstOrDefault(row => row.Contains(title, StringComparison.Ordinal)) ?? "<missing>",
                TrySelectNoteRow(window, title));
            var titleBox = WaitForTitleBox(window, TimeSpan.FromSeconds(15));
            var titleValueDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < titleValueDeadline
                   && (titleBox is null || !string.Equals(TryGetValue(titleBox), title, StringComparison.Ordinal)))
            {
                Thread.Sleep(200);
            }

            Assertion(
                assertions,
                "known.titleBoxShowsFixture",
                title,
                titleBox is null ? "<no TitleBox>" : TryGetValue(titleBox),
                titleBox is not null && string.Equals(TryGetValue(titleBox), title, StringComparison.Ordinal));

            var bodyEditor = WaitForBodyEditor(window, TimeSpan.FromSeconds(20));
            if (bodyEditor is null)
            {
                scenario["blocked"] = "旧发行窗口缺少正文编辑框。";
                return;
            }

            TrySetValue(bodyEditor, (TryGetValue(bodyEditor) ?? string.Empty) + "\n\n已知夹具编辑");
            var after = WaitForNoteState(
                notesRoot,
                TimeSpan.FromSeconds(40),
                note => (note.Markdown ?? string.Empty).Contains("已知夹具编辑", StringComparison.Ordinal));
            if (after is null)
            {
                scenario["blocked"] = "旧发行编辑已写入但 note.json 未在超时内落地。";
                Assertion(assertions, "known.editPersisted", "note.json 含 已知夹具编辑", "timeout", false);
                return;
            }

            steps.Add(SnapshotStep("known-edited", notesRoot, options, CaptureUi(window), after));
            Assertion(
                assertions,
                "known.createdAtKept",
                createdAt,
                after.Note?["createdAt"]?.ToString(),
                ParseTime(after.Note?["createdAt"]?.ToString()) == ParseTime(createdAt));
            Assertion(
                assertions,
                "known.updatedAtReplacedByEdit",
                ">" + updatedAt,
                after.Note?["updatedAt"]?.ToString(),
                ParseTime(after.Note?["updatedAt"]?.ToString()) > ParseTime(updatedAt));
            // 编辑后列表会被收起；重新展开再读，确认列表数据里的编辑时间就是 note.json 的值。
            TryShowLibrary(window);
            var expectedEdited = ParseTime(after.Note?["updatedAt"]?.ToString()).ToString();
            string? editedRow = null;
            var editedDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < editedDeadline)
            {
                editedRow = CaptureUi(window).RowTexts
                    .FirstOrDefault(row => row.Contains(title, StringComparison.Ordinal));
                if (editedRow is not null
                    && editedRow.Contains("UpdatedAt = " + expectedEdited, StringComparison.Ordinal))
                {
                    break;
                }

                Thread.Sleep(250);
            }

            Assertion(
                assertions,
                "known.afterEditRowExposesSourceUpdatedAt",
                "UpdatedAt = " + expectedEdited,
                editedRow ?? "<no fixture row>",
                editedRow is not null
                && editedRow.Contains("UpdatedAt = " + expectedEdited, StringComparison.Ordinal));
            var seededKeys = seeded.Note?["keys"]?.AsArray().Select(key => key?.ToString() ?? string.Empty).ToArray() ?? [];
            var rewrittenKeys = after.Note?["keys"]?.AsArray().Select(key => key?.ToString() ?? string.Empty).ToArray() ?? [];
            Assertion(
                assertions,
                "known.releaseAddsServerSourceOnRewrite",
                "改写前缺 serverSource，改写后 note.json 增加 serverSource（null）",
                $"before=[{string.Join(",", seededKeys)}] after=[{string.Join(",", rewrittenKeys)}]",
                !seededKeys.Contains("serverSource", StringComparer.Ordinal)
                && rewrittenKeys.Contains("serverSource", StringComparer.Ordinal));
            // 夹具没有 Initial 检查点（标签源码的 CreateAsync 才会写 Initial）；
            // 这里只要求：唯一的根版本 + 新 ManualSave 接在它后面。
            var parentless = after.Versions.Count(version => version["parentVersionId"] is null);
            var newVersion = after.Versions.FirstOrDefault(version => string.Equals(
                version["versionId"]?.ToString(),
                after.Note?["currentVersionId"]?.ToString(),
                StringComparison.OrdinalIgnoreCase));
            Assertion(
                assertions,
                "known.versionChain",
                $"根版本=1，head=ManualSave 且 parent={versionId:D}",
                $"versions={after.Versions.Count} parentless={parentless} head={newVersion?["versionId"]} parent={newVersion?["parentVersionId"]}",
                after.Versions.Count == 2
                && parentless == 1
                && newVersion is not null
                && string.Equals(newVersion["reason"]?.ToString(), "ManualSave", StringComparison.Ordinal)
                && string.Equals(newVersion["parentVersionId"]?.ToString(), versionId.ToString("D"), StringComparison.OrdinalIgnoreCase));

            session.CloseNotesWindowAndStop();
            session = null;

            session = AppSession.Launch(exe, options, "known-reopen");
            window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "旧发行 EXE 重开夹具时未出现笔记窗口。";
                return;
            }

            var reopenedState = ReadNoteState(notesRoot, noteId);
            steps.Add(SnapshotStep("known-reopened", notesRoot, options, CaptureUi(window), reopenedState));
            Assertion(
                assertions,
                "known.reopenKeepsCreatedAndEditTime",
                createdAt + " / " + after.Note?["updatedAt"],
                reopenedState.Note?["createdAt"] + " / " + reopenedState.Note?["updatedAt"],
                ParseTime(reopenedState.Note?["createdAt"]?.ToString()) == ParseTime(createdAt)
                && ParseTime(reopenedState.Note?["updatedAt"]?.ToString()) == ParseTime(after.Note?["updatedAt"]?.ToString()));
            session.CloseNotesWindowAndStop();
            session = null;
        }
        catch (Exception ex)
        {
            scenario["error"] = ex.ToString();
            Write("known fixture error: " + ex);
        }
        finally
        {
            session?.Dispose();
        }
    }

    // ------------------------------------------------------------------ 缺字段（编辑时间不可查）

    private static void RunUnknownEditTimeFixture(Options options, string notesRoot, JsonObject scenarios)
    {
        var scenario = new JsonObject
        {
            ["description"] = "构造缺少 updatedAt 的旧记录，观察旧发行与当前版本分别如何呈现“编辑时间未知”。",
            ["provenance"] = "合成缺值夹具保留可信 createdAt 与一个固定版本。本轮旧发行 EXE 生成的实际笔记带有 updatedAt，见 legacy-create-edit-reopen。",
            ["releaseExe"] = Path.Combine(options.ReleaseDir, "Pim.Client.App.exe"),
            ["currentExe"] = Path.Combine(options.CurrentAppDir, "Pim.Client.App.exe"),
        };
        scenarios["unknown-edit-time-fixture"] = scenario;
        var steps = new JsonArray();
        scenario["steps"] = steps;
        var assertions = ScenarioAssertions(scenario);
        var noteId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var versionId = Guid.Parse("44444444-4444-4444-8444-444444444444");
        var title = "甲二·编辑时间不可查";
        var createdAt = "2026-09-14T00:00:00+00:00";
        AppSession? session = null;
        try
        {
            WriteFixture(notesRoot, noteId, versionId, createdAt, null, title, "梯度下降 未知编辑时间", includeUpdatedAt: false);
            var notePath = Path.Combine(notesRoot, "notes", noteId.ToString("N"), "note.json");
            var mtime = new DateTimeOffset(2026, 9, 15, 1, 2, 3, TimeSpan.Zero);
            File.SetLastWriteTimeUtc(notePath, mtime.UtcDateTime);
            var seeded = ReadNoteState(notesRoot, noteId);
            var keys = seeded.Note?["keys"]?.AsArray();
            Assertion(
                assertions,
                "unknown.fixtureLacksUpdatedAt",
                "note.json 无 updatedAt",
                keys?.ToJsonString() ?? "<none>",
                seeded.Note is not null
                && keys?.Any(item => string.Equals(item?.ToString(), "updatedAt", StringComparison.Ordinal)) == false);
            steps.Add(SnapshotStep("unknown-seeded", notesRoot, options, null, seeded));

            // 先跑旧发行：ListAsync 对无法反序列化的 note.json 是 catch 后 continue。
            session = AppSession.Launch(Path.Combine(options.ReleaseDir, "Pim.Client.App.exe"), options, "unknown-legacy");
            var window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "旧发行 EXE 未出现笔记窗口。";
                return;
            }

            TryShowLibrary(window);
            var legacyUi = CaptureUi(window);
            steps.Add(SnapshotStep("unknown-legacy-list", notesRoot, options, legacyUi, ReadNoteState(notesRoot, noteId)));
            Assertion(
                assertions,
                "unknown.legacyHidesUnreadable",
                "旧发行列表不显示该记录，也不显示读取失败提示",
                string.Join(" | ", legacyUi.RowTexts),
                !legacyUi.RowTexts.Any(text => text.Contains(title, StringComparison.Ordinal))
                && !legacyUi.AllTexts.Any(text => text.Contains("读取失败", StringComparison.Ordinal)));
            scenario["legacySourceNote"] = new JsonObject
            {
                ["listAsyncBehaviorAt92521e58"] = "catch (IOException or JsonException or LocalNoteStoreException) => continue",
                ["sourceLine"] = "src/client-windows/Pim.Client.Core/Services/Notes/LocalNoteStore.cs ListAsync",
            };
            session.CloseNotesWindowAndStop();
            session = null;

            session = AppSession.Launch(Path.Combine(options.CurrentAppDir, "Pim.Client.App.exe"), options, "unknown-current");
            var currentWindow = session.WaitForNotesWindow();
            if (currentWindow is null)
            {
                scenario["blocked"] = "当前版本未出现笔记窗口。";
                return;
            }

            TryShowLibrary(currentWindow);
            var currentUi = CaptureUi(currentWindow);
            steps.Add(SnapshotStep("unknown-current-list", notesRoot, options, currentUi, ReadNoteState(notesRoot, noteId)));
            var expectedCreated = FormatListTimestamp(createdAt);
            var actualRow = currentUi.RowTexts.SingleOrDefault(text => text.Contains(title, StringComparison.Ordinal));
            Assertion(
                assertions,
                "unknown.currentShowsReadableNote",
                title,
                string.Join(" | ", currentUi.RowTexts),
                actualRow is not null);
            Assertion(
                assertions,
                "unknown.currentShowsTrustedCreationTime",
                $"创建 {expectedCreated}",
                actualRow,
                actualRow?.Contains("创建 " + expectedCreated, StringComparison.Ordinal) == true);
            Assertion(
                assertions,
                "e139.currentShouldShowUnknownEditLabel",
                "编辑时间未知",
                actualRow,
                actualRow?.Contains("编辑时间未知", StringComparison.Ordinal) == true
                && !actualRow.Contains("最后编辑 ", StringComparison.Ordinal));
            Assertion(
                assertions,
                "unknown.currentOpensReadableNote",
                title,
                actualRow,
                TrySelectNoteRow(currentWindow, title));
            session.CloseNotesWindowAndStop();
            session = null;
            steps.Add(SnapshotStep("unknown-current-closed", notesRoot, options, null, ReadNoteState(notesRoot, noteId)));
            CompareFiles(assertions, "unknown.openAndCloseKeepsFiles", steps[0] as JsonObject, steps[^1] as JsonObject);
            Assertion(
                assertions,
                "unknown.openAndCloseKeepsFileTime",
                mtime.UtcDateTime.ToString("O"),
                File.GetLastWriteTimeUtc(notePath).ToString("O"),
                File.GetLastWriteTimeUtc(notePath) == mtime.UtcDateTime);
        }
        catch (Exception ex)
        {
            scenario["error"] = ex.ToString();
            Write("unknown fixture error: " + ex);
        }
        finally
        {
            session?.Dispose();
        }
    }

    // ------------------------------------------------------------------ 多记录的混排/搜索夹具

    private static void RunMixedLibraryFixture(Options options, string notesRoot, JsonObject scenarios)
    {
        var scenario = new JsonObject
        {
            ["description"] = "在同一个笔记库里混合：旧发行真实笔记、已知编辑时间夹具、缺 updatedAt 夹具，用当前版本列表与搜索混排测试。",
            ["provenance"] = "真实 EXE 数据 + 两类合成夹具同库；缺 updatedAt 样本单列为构造夹具。",
        };
        scenarios["mixed-library-fixture"] = scenario;
        var steps = new JsonArray();
        scenario["steps"] = steps;
        var assertions = ScenarioAssertions(scenario);
        AppSession? session = null;
        try
        {
            var damagedNoteId = Guid.Parse("55555555-5555-4555-8555-555555555555");
            var damagedDirectory = Path.Combine(notesRoot, "notes", damagedNoteId.ToString("N"));
            Directory.CreateDirectory(damagedDirectory);
            File.WriteAllText(Path.Combine(damagedDirectory, "note.json"), "{");

            session = AppSession.Launch(Path.Combine(options.CurrentAppDir, "Pim.Client.App.exe"), options, "mixed-list");
            var window = session.WaitForNotesWindow();
            if (window is null)
            {
                scenario["blocked"] = "当前版本未出现笔记窗口。";
                return;
            }

            TryShowLibrary(window);
            var listUi = CaptureUi(window);
            steps.Add(SnapshotStep("mixed-list-default", notesRoot, options, listUi, null));
            Assertion(
                assertions,
                "mixed.listKeepsRealAndKnownRows",
                "真实旧笔记 + 已知编辑时间夹具都在列表",
                string.Join(" | ", listUi.RowTexts),
                listUi.RowTexts.Any(text => text.Contains("旧发行·A02往返", StringComparison.Ordinal))
                && listUi.RowTexts.Any(text => text.Contains("甲二·已知编辑时间", StringComparison.Ordinal)));
            var knownState = ReadNoteState(notesRoot, Guid.Parse("11111111-1111-4111-8111-111111111111"));
            var knownCreatedText = FormatListTimestamp("2026-09-01T08:00:00+00:00");
            var knownUpdatedText = FormatListTimestamp(knownState.Note?["updatedAt"]?.ToString());
            Assertion(
                assertions,
                "mixed.listShowsKnownFixtureBothTimesFromSource",
                $"甲二·已知编辑时间 / 创建 {knownCreatedText} / 最后编辑 {knownUpdatedText}（夹具被旧发行编辑后的源值）",
                string.Join(" | ", listUi.RowTexts),
                listUi.RowTexts.Any(text => text.Contains("甲二·已知编辑时间", StringComparison.Ordinal)
                    && text.Contains("创建 " + knownCreatedText, StringComparison.Ordinal)
                    && text.Contains("最后编辑 " + knownUpdatedText, StringComparison.Ordinal)));
            Assertion(
                assertions,
                "mixed.listKeepsReadFailureRow",
                "确实损坏的笔记显示读取失败",
                string.Join(" | ", listUi.RowTexts),
                listUi.RowTexts.Any(text => text.Contains("无法读取的笔记 " + damagedNoteId.ToString("N")[..8], StringComparison.Ordinal)));
            Assertion(
                assertions,
                "mixed.reopenKeepsUnknownEditTime",
                "甲二·编辑时间不可查 / 编辑时间未知",
                string.Join(" | ", listUi.RowTexts),
                listUi.RowTexts.Any(text => text.Contains("甲二·编辑时间不可查", StringComparison.Ordinal)
                    && text.Contains("编辑时间未知", StringComparison.Ordinal)));

            var searchBox = WaitForSearchBox(window, TimeSpan.FromSeconds(20));
            if (searchBox is null)
            {
                scenario["blocked"] = "当前版本缺少 SearchBox。";
                return;
            }

            TrySetValue(searchBox, "旧发行");
            Thread.Sleep(2500);
            var searchUi = CaptureUi(window);
            steps.Add(SnapshotStep("mixed-search-旧发行", notesRoot, options, searchUi, null));
            Assertion(
                assertions,
                "mixed.searchFindsRealLegacyNote",
                "旧发行·A02往返",
                string.Join(" | ", searchUi.RowTexts),
                searchUi.RowTexts.Any(text => text.Contains("旧发行·A02往返", StringComparison.Ordinal)));
            Assertion(
                assertions,
                "mixed.searchExcludesKnownFixture",
                "甲二·已知编辑时间 不在结果里",
                string.Join(" | ", searchUi.RowTexts),
                !searchUi.RowTexts.Any(text => text.Contains("甲二·已知编辑时间", StringComparison.Ordinal)));

            TrySetValue(searchBox, "编辑时间不可查");
            Thread.Sleep(2500);
            var unknownSearchUi = CaptureUi(window);
            steps.Add(SnapshotStep("mixed-search-编辑时间不可查", notesRoot, options, unknownSearchUi, null));
            Assertion(
                assertions,
                "mixed.searchFindsReadableUnknownNote",
                "甲二·编辑时间不可查 / 编辑时间未知",
                string.Join(" | ", unknownSearchUi.RowTexts),
                unknownSearchUi.RowTexts.Any(text => text.Contains("甲二·编辑时间不可查", StringComparison.Ordinal)
                    && text.Contains("编辑时间未知", StringComparison.Ordinal)));
            session.CloseNotesWindowAndStop();
            session = null;
        }
        catch (Exception ex)
        {
            scenario["error"] = ex.ToString();
            Write("mixed fixture error: " + ex);
        }
        finally
        {
            session?.Dispose();
        }
    }

    // ------------------------------------------------------------------ 夹具与快照

    private static void WriteFixture(
        string notesRoot,
        Guid noteId,
        Guid versionId,
        string createdAt,
        string? updatedAt,
        string title,
        string markdown,
        bool includeUpdatedAt)
    {
        var dir = Path.Combine(notesRoot, "notes", noteId.ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "versions"));
        var note = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["noteId"] = noteId.ToString("D"),
            ["createdAt"] = createdAt,
        };
        if (includeUpdatedAt && updatedAt is not null)
        {
            note["updatedAt"] = updatedAt;
        }

        note["currentVersionId"] = versionId.ToString("D");
        note["title"] = title;
        note["markdown"] = markdown;
        note["materials"] = new JsonArray();
        File.WriteAllText(
            Path.Combine(dir, "note.json"),
            note.ToJsonString(JsonOptions),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var version = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["noteId"] = noteId.ToString("D"),
            ["versionId"] = versionId.ToString("D"),
            ["parentVersionId"] = null,
            ["createdAt"] = updatedAt ?? createdAt,
            ["reason"] = "ManualSave",
            ["title"] = title,
            ["markdown"] = markdown,
            ["documentSha256"] = Sha256Text(title + "\n" + markdown),
            ["materialIds"] = new JsonArray(),
            ["materials"] = new JsonArray(),
        };
        File.WriteAllText(
            Path.Combine(dir, "versions", versionId.ToString("N") + ".json"),
            version.ToJsonString(JsonOptions),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static JsonObject SnapshotStep(
        string name,
        string notesRoot,
        Options options,
        UiSnapshot? ui,
        NoteState? state)
    {
        var step = new JsonObject
        {
            ["name"] = name,
            ["utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["files"] = SnapshotFiles(notesRoot, Path.Combine(options.OutDir, "files", name)),
        };
        if (ui is not null)
        {
            step["ui"] = ui.ToJson();
        }

        if (state is not null)
        {
            step["note"] = state.Note;
            step["versions"] = new JsonArray(state.Versions.Select(version => (JsonNode?)version.DeepClone()).ToArray());
        }

        Write($"step {name}: files={((JsonArray)step["files"]!).Count}");
        return step;
    }

    private static NoteState? WaitForNoteState(
        string notesRoot,
        TimeSpan timeout,
        Func<NoteState, bool> predicate)
    {
        var deadline = DateTime.UtcNow + timeout;
        NoteState? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                foreach (var candidate in ReadNoteStates(notesRoot))
                {
                    last = candidate;
                    if (candidate.Note is not null && predicate(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // 写入过程里的临时不可读，重试。
            }

            Thread.Sleep(250);
        }

        Write($"wait for note state timed out after {timeout.TotalSeconds:0}s; last={(last?.Note?["noteId"]?.ToString() ?? "<none>")}");
        return null;
    }

    private static IReadOnlyList<NoteState> ReadNoteStates(string notesRoot)
    {
        var noteJsons = Directory.Exists(notesRoot)
            ? Directory.EnumerateFiles(notesRoot, "note.json", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray()
            : [];
        var states = new List<NoteState>();
        foreach (var notePath in noteJsons)
        {
            var dir = Path.GetDirectoryName(notePath)!;
            var parsed = ParseJsonObject(File.ReadAllText(notePath));
            if (parsed is null)
            {
                continue;
            }

            parsed["keys"] = new JsonArray(
                parsed.Select(pair => (JsonNode?)JsonValue.Create(pair.Key)).ToArray());
            var versions = new List<JsonObject>();
            var versionsDir = Path.Combine(dir, "versions");
            if (Directory.Exists(versionsDir))
            {
                foreach (var versionPath in Directory.EnumerateFiles(versionsDir, "*.json").OrderBy(path => path, StringComparer.Ordinal))
                {
                    var version = ParseJsonObject(File.ReadAllText(versionPath));
                    if (version is not null)
                    {
                        version["path"] = versionPath;
                        versions.Add(version);
                    }
                }
            }

            states.Add(new NoteState(
                parsed,
                versions,
                parsed["title"]?.ToString(),
                parsed["markdown"]?.ToString()));
        }

        return states;
    }

    private static NoteState ReadNoteState(string notesRoot, Guid? onlyNoteId = null)
    {
        var states = ReadNoteStates(notesRoot);
        if (onlyNoteId is { } wanted)
        {
            var match = states.FirstOrDefault(state => string.Equals(
                state.Note?["noteId"]?.ToString(),
                wanted.ToString("D"),
                StringComparison.OrdinalIgnoreCase));
            return match ?? new NoteState(null, [], null, null);
        }

        return states.FirstOrDefault() ?? new NoteState(null, [], null, null);
    }

    private static NoteState ReadNoteState(Guid noteId, string notesRoot)
        => ReadNoteState(notesRoot, noteId);

    private static JsonArray SnapshotFiles(string notesRoot, string outDir)
    {
        var files = new JsonArray();
        if (!Directory.Exists(notesRoot))
        {
            return files;
        }

        Directory.CreateDirectory(outDir);
        foreach (var path in Directory.EnumerateFiles(notesRoot, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(notesRoot, path);
            var target = Path.Combine(outDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(path, target, overwrite: true);
            files.Add(new JsonObject
            {
                ["path"] = relative.Replace('\\', '/'),
                ["length"] = new FileInfo(path).Length,
                ["sha256"] = Sha256File(path),
                ["lastWriteUtc"] = File.GetLastWriteTimeUtc(path).ToString("O"),
            });
        }

        return files;
    }

    // ------------------------------------------------------------------ UI 快照

    private static UiSnapshot CaptureUi(AutomationElement window)
    {
        var rowTexts = new List<string>();
        var list = FindNotesList(window);
        if (list is not null)
        {
            var items = SafeFindAll(list, TreeScope.Children, new PropertyCondition(
                AutomationElement.ControlTypeProperty,
                ControlType.ListItem));
            foreach (var item in items)
            {
                var texts = SafeFindAll(item, TreeScope.Subtree, Condition.TrueCondition)
                    .Select(element => SafeName(element))
                    .Where(text => !string.IsNullOrWhiteSpace(text))
                    .ToArray();
                rowTexts.Add(string.Join(" ¦ ", texts));
            }
        }

        var allTexts = SafeFindAll(window, TreeScope.Subtree, Condition.TrueCondition)
            .Select(SafeName)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var titleElement = FindTitleBox(window);
        var title = titleElement is null ? string.Empty : (TryGetValue(titleElement) ?? SafeName(titleElement));
        var saveState = SafeName(FindByAutomationId(window, "SaveStateText"));
        return new UiSnapshot(
            SafeName(window),
            title,
            saveState,
            rowTexts,
            allTexts);
    }

    private sealed record UiSnapshot(
        string WindowName,
        string Title,
        string SaveState,
        IReadOnlyList<string> RowTexts,
        IReadOnlyList<string> AllTexts)
    {
        public JsonObject ToJson() => new()
        {
            ["windowName"] = WindowName,
            ["titleBox"] = Title,
            ["saveStateText"] = SaveState,
            ["rowTexts"] = new JsonArray(RowTexts.Select(text => (JsonNode?)JsonValue.Create(text)).ToArray()),
            ["allTexts"] = new JsonArray(AllTexts.Select(text => (JsonNode?)JsonValue.Create(text)).ToArray()),
        };
    }

    private static AutomationElement? FindByAutomationId(AutomationElement root, string automationId)
        => SafeFindFirst(root, TreeScope.Descendants, new PropertyCondition(
            AutomationElement.AutomationIdProperty,
            automationId));

    // WPF 不会自动把 x:Name 暴露成 AutomationId（不同版本/主题下可能为空），
    // 因此所有关键控件都先按 AutomationId 找，找不到再按名称或几何位置回退。
    private static AutomationElement? FindNewNoteButton(AutomationElement window)
        => FindByAutomationId(window, "NewNoteButton")
           ?? SafeFindFirst(window, TreeScope.Descendants, new AndCondition(
               new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
               new PropertyCondition(AutomationElement.NameProperty, "＋ 新建笔记")))
           ?? SafeFindFirst(window, TreeScope.Descendants, new AndCondition(
               new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
               new PropertyCondition(AutomationElement.NameProperty, "新建笔记")));

    private static bool IsNotesWindow(AutomationElement window)
    {
        if (FindNewNoteButton(window) is not null)
        {
            return true;
        }

        if (FindByAutomationId(window, "NotesList") is not null)
        {
            return true;
        }

        var name = SafeName(window);
        return name.Contains("笔记", StringComparison.Ordinal)
            && !name.Contains("登录", StringComparison.Ordinal);
    }

    private static AutomationElement? FindNotesList(AutomationElement window)
    {
        var byId = FindByAutomationId(window, "NotesList");
        if (byId is not null)
        {
            return byId;
        }

        return SafeFindAll(window, TreeScope.Descendants, new PropertyCondition(
                AutomationElement.ControlTypeProperty,
                ControlType.List))
            .FirstOrDefault(list => SafeFindAll(list, TreeScope.Children, new PropertyCondition(
                AutomationElement.ControlTypeProperty,
                ControlType.ListItem)).Length > 0);
    }

    private static AutomationElement[] EditableEdits(AutomationElement window)
    {
        var edits = SafeFindAll(window, TreeScope.Descendants, new PropertyCondition(
            AutomationElement.ControlTypeProperty,
            ControlType.Edit));
        var result = new List<AutomationElement>();
        foreach (var edit in edits)
        {
            try
            {
                if (!edit.Current.IsEnabled)
                {
                    continue;
                }

                if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                    && !((ValuePattern)pattern).Current.IsReadOnly)
                {
                    result.Add(edit);
                }
            }
            catch (Exception)
            {
                // 元素在枚举时消失，跳过。
            }
        }

        return result.ToArray();
    }

    private static System.Windows.Rect GetRect(AutomationElement element)
    {
        try
        {
            return element.Current.BoundingRectangle;
        }
        catch (Exception)
        {
            return System.Windows.Rect.Empty;
        }
    }

    private static AutomationElement? FindTitleBox(AutomationElement window)
    {
        var byId = FindByAutomationId(window, "TitleBox");
        if (byId is not null)
        {
            return byId;
        }

        // 回退：主编辑区（左栏之后）最靠上的可编辑 Edit 就是标题框。
        return EditableEdits(window)
            .Where(edit => GetRect(edit).Left > 330)
            .OrderBy(edit => GetRect(edit).Top)
            .FirstOrDefault();
    }

    private static AutomationElement? FindSearchBox(AutomationElement window)
    {
        var byId = FindByAutomationId(window, "SearchBox");
        if (byId is not null)
        {
            return byId;
        }

        // 回退：必须位于笔记列表正上方且水平不出左栏，避免在左栏收起时
        // 把主编辑区的标题框误认成搜索框（会直接改写真实笔记）。
        var list = FindNotesList(window);
        var listRect = list is null ? System.Windows.Rect.Empty : GetRect(list);
        if (listRect.IsEmpty)
        {
            return null;
        }

        return EditableEdits(window)
            .Where(edit =>
            {
                var rect = GetRect(edit);
                return !rect.IsEmpty
                    && rect.Left >= listRect.Left - 6
                    && rect.Right <= listRect.Right + 6
                    && rect.Bottom <= listRect.Top;
            })
            .OrderBy(edit => GetRect(edit).Top)
            .FirstOrDefault();
    }

    private static AutomationElement? WaitForTitleBox(AutomationElement window, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var titleBox = FindTitleBox(window);
            if (titleBox is not null)
            {
                return titleBox;
            }

            Thread.Sleep(250);
        }

        return null;
    }

    private static bool TryShowLibrary(AutomationElement window)
    {
        if (FindNotesList(window) is not null)
        {
            return true;
        }

        var toggle = FindByAutomationId(window, "LibraryToggleButton")
            ?? SafeFindFirst(
                window,
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.NameProperty, "笔记列表")));
        if (toggle is null || !TryInvoke(toggle))
        {
            return false;
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (FindNotesList(window) is not null)
            {
                Write("library panel expanded");
                return true;
            }

            Thread.Sleep(250);
        }

        return false;
    }

    private static AutomationElement? WaitForSearchBox(AutomationElement window, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var searchBox = FindSearchBox(window);
            if (searchBox is not null)
            {
                return searchBox;
            }

            Thread.Sleep(250);
        }

        return null;
    }

    private static AutomationElement? FindBodyEditor(AutomationElement window)
    {
        var titleBox = FindTitleBox(window);
        var titleRect = titleBox is null ? System.Windows.Rect.Empty : GetRect(titleBox);
        var candidates = EditableEdits(window)
            .Where(edit =>
            {
                var rect = GetRect(edit);
                if (rect.IsEmpty)
                {
                    return false;
                }

                // 标题框下方的正文编辑区；窗口变窄时左栏会收成 overlay，
                // 文档区从 x≈75 开始，所以不能用左边界排除。
                return titleRect.Height > 0
                    ? rect.Top >= titleRect.Bottom
                    : rect.Top > 240;
            })
            .Select(edit => (Element: edit, Area: AreaOf(edit)))
            .OrderByDescending(pair => pair.Area)
            .ToArray();
        return candidates.FirstOrDefault().Element;
    }

    private static double AreaOf(AutomationElement element)
    {
        var rect = GetRect(element);
        return Math.Max(rect.Width, 0) * Math.Max(rect.Height, 0);
    }

    private static AutomationElement? WaitForBodyEditor(AutomationElement window, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var editor = FindBodyEditor(window);
            if (editor is not null)
            {
                return editor;
            }

            Thread.Sleep(250);
        }

        return null;
    }

    private static bool TrySelectNoteRow(AutomationElement window, string titleFragment)
    {
        var list = FindNotesList(window);
        if (list is null)
        {
            return false;
        }

        foreach (var item in SafeFindAll(list, TreeScope.Children, new PropertyCondition(
                     AutomationElement.ControlTypeProperty,
                     ControlType.ListItem)))
        {
            var texts = SafeFindAll(item, TreeScope.Subtree, Condition.TrueCondition)
                .Select(SafeName)
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .ToArray();
            if (!texts.Any(text => text.Contains(titleFragment, StringComparison.Ordinal)))
            {
                continue;
            }

            try
            {
                if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
                {
                    ((SelectionItemPattern)selection).Select();
                    Write($"selected note row containing '{titleFragment}'");
                    return true;
                }

                if (item.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
                {
                    ((InvokePattern)invoke).Invoke();
                    Write($"invoked note row containing '{titleFragment}'");
                    return true;
                }
            }
            catch (Exception ex)
            {
                Write($"select row failed: {ex.Message}");
            }
        }

        return false;
    }

    private static string FormatListTimestamp(string? iso)
        => ParseTime(iso).ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static AutomationElement? WaitForElement(
        AutomationElement window,
        string automationId,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var element = FindByAutomationId(window, automationId);
            if (element is not null)
            {
                return element;
            }

            Thread.Sleep(200);
        }

        return null;
    }

    private static AutomationElement? SafeFindFirst(AutomationElement root, TreeScope scope, Condition condition)
    {
        try
        {
            return root.FindFirst(scope, condition);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static AutomationElement[] SafeFindAll(AutomationElement root, TreeScope scope, Condition condition)
    {
        try
        {
            return root.FindAll(scope, condition).Cast<AutomationElement>().ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static string SafeName(AutomationElement? element)
    {
        try
        {
            return element?.Current.Name ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static bool TryInvoke(AutomationElement element)
    {
        try
        {
            if (!element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            {
                return false;
            }

            ((InvokePattern)pattern).Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Write("invoke failed: " + ex.Message);
            return false;
        }
    }

    private static bool TrySetValue(AutomationElement element, string value)
    {
        try
        {
            if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
            {
                return false;
            }

            ((ValuePattern)pattern).SetValue(value);
            return true;
        }
        catch (Exception ex)
        {
            Write("set value failed: " + ex.Message);
            return false;
        }
    }

    private static string? TryGetValue(AutomationElement element)
    {
        try
        {
            return element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                ? ((ValuePattern)pattern).Current.Value
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ 进程窗口

    private sealed class AppSession : IDisposable
    {
        private readonly Process _process;
        private readonly Options _options;
        private readonly string _label;

        private AppSession(Process process, Options options, string label)
        {
            _process = process;
            _options = options;
            _label = label;
        }

        public static AppSession Launch(string exe, Options options, string label)
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe),
            };
            psi.ArgumentList.Add("--notes");
            // 不连接任何真实服务；默认端口保持 127.0.0.1:5858，但用一个必然拒绝的
            // 本地端口可以尽快失败，避免真实或生产网络访问。
            psi.Environment["PIM_SERVER_URL"] = "http://127.0.0.1:59999";
            psi.Environment["AW_BASE_URL"] = "http://127.0.0.1:59998";
            psi.Environment["KEYSTATS_BASE_URL"] = "http://127.0.0.1:59997";
            // HKCU 已知文件夹重定向是主手段；同时让继承环境也一致，避免读取
            // 环境变量的组件仍指向真实用户目录。
            psi.Environment["LOCALAPPDATA"] = options.AppDataDir;
            var process = Process.Start(psi)
                ?? throw new InvalidOperationException("无法启动 " + exe);
            Write($"started {label}: pid={process.Id} exe={exe} LOCALAPPDATA={options.AppDataDir}");
            return new AppSession(process, options, label);
        }

        public AutomationElement? WaitForNotesWindow()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(150);
            while (DateTime.UtcNow < deadline)
            {
                if (_process.HasExited)
                {
                    Write($"{_label}: process exited early code={_process.ExitCode}");
                    DumpDiagnostics();
                    return null;
                }

                var login = FindWindow("PIM 登录");
                if (login is not null)
                {
                    var skip = FindButton(login, "跳过")
                        ?? SafeFindFirst(login, TreeScope.Descendants, new PropertyCondition(
                            AutomationElement.AutomationIdProperty,
                            "SkipButton"));
                    if (skip is not null)
                    {
                        Write($"{_label}: clicking login skip");
                        TryInvoke(skip);
                        Thread.Sleep(500);
                        continue;
                    }
                }

                foreach (var window in WindowsOfProcess())
                {
                    if (IsNotesWindow(window))
                    {
                        Write($"{_label}: notes window found name='{SafeName(window)}'");
                        DumpTree(window, _label + "-notes-window");
                        return window;
                    }
                }

                Thread.Sleep(400);
            }

            Write($"{_label}: timeout waiting for notes window");
            DumpDiagnostics();
            return null;
        }

        public void CloseNotesWindowAndStop()
        {
            var closedViaUi = false;
            try
            {
                var window = WindowsOfProcess()
                    .FirstOrDefault(IsNotesWindow);
                if (window is not null
                    && window.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern))
                {
                    Write($"{_label}: closing notes window");
                    ((WindowPattern)pattern).Close();
                    closedViaUi = true;
                }
            }
            catch (Exception ex)
            {
                Write($"{_label}: close failed: {ex.Message}");
            }

            // OnClosing 在有待保存内容时会先取消一次、异步保存后再 Close；
            // 所以等笔记窗口真正消失再结束进程。窗口关闭后应用仍在托盘运行
            // （ShutdownMode.OnExplicitShutdown），必须结束进程才能释放单实例互斥。
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTime.UtcNow < deadline
                   && WindowsOfProcess().Any(IsNotesWindow))
            {
                Thread.Sleep(200);
            }

            Thread.Sleep(800);
            try
            {
                if (!_process.HasExited)
                {
                    Write($"{_label}: notes window closed (ui={closedViaUi}); stopping tray process pid={_process.Id}");
                    _process.Kill(entireProcessTree: true);
                }

                _process.WaitForExit(15000);
                Write($"{_label}: process exit code={( _process.HasExited ? _process.ExitCode : -1 )}");
            }
            catch (Exception ex)
            {
                Write($"{_label}: stop failed: {ex.Message}");
            }

            _disposed = true;
        }

        private AutomationElement? FindWindow(string name)
            => WindowsOfProcess().FirstOrDefault(window =>
                string.Equals(SafeName(window), name, StringComparison.Ordinal));

        private IEnumerable<AutomationElement> WindowsOfProcess()
        {
            var condition = new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
            return SafeFindAll(AutomationElement.RootElement, TreeScope.Children, condition);
        }

        private static AutomationElement? FindButton(AutomationElement window, string name)
            => SafeFindFirst(
                window,
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.NameProperty, name)));

        private void DumpTree(AutomationElement window, string label)
        {
            try
            {
                var path = Path.Combine(_options.OutDir, "ui-dumps", label + "-tree.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, DescribeTree(window));
            }
            catch (Exception ex)
            {
                Write($"{label}: tree dump failed: {ex.Message}");
            }
        }

        private static string DescribeTree(AutomationElement window)
        {
            var walker = TreeWalker.ControlViewWalker;
            var builder = new StringBuilder();
            void Visit(AutomationElement element, int depth)
            {
                if (depth > 8)
                {
                    return;
                }

                try
                {
                    var controlType = element.Current.ControlType.ProgrammaticName;
                    var rect = element.Current.BoundingRectangle;
                    builder.AppendLine(
                        $"{new string(' ', depth * 2)}{controlType} id='{element.Current.AutomationId}' name='{element.Current.Name}' rect={rect.Left:0},{rect.Top:0},{rect.Width:0},{rect.Height:0}");
                }
                catch (Exception)
                {
                    return;
                }

                AutomationElement? child;
                try
                {
                    child = walker.GetFirstChild(element);
                }
                catch (Exception)
                {
                    return;
                }

                while (child is not null)
                {
                    Visit(child, depth + 1);
                    try
                    {
                        child = walker.GetNextSibling(child);
                    }
                    catch (Exception)
                    {
                        break;
                    }
                }
            }

            Visit(window, 0);
            return builder.ToString();
        }

        private void DumpDiagnostics()
        {
            try
            {
                var dump = new JsonObject
                {
                    ["label"] = _label,
                    ["pid"] = _process.Id,
                    ["hasExited"] = _process.HasExited,
                    ["windows"] = new JsonArray(WindowsOfProcess().Select(window => (JsonNode?)new JsonObject
                    {
                        ["name"] = SafeName(window),
                        ["tree"] = DescribeTree(window),
                        ["texts"] = new JsonArray(SafeFindAll(window, TreeScope.Subtree, Condition.TrueCondition)
                            .Select(SafeName)
                            .Where(text => !string.IsNullOrWhiteSpace(text))
                            .Distinct(StringComparer.Ordinal)
                            .Select(text => (JsonNode?)JsonValue.Create(text))
                            .ToArray()),
                    }).ToArray()),
                };
                var path = Path.Combine(_options.OutDir, "ui-dumps", _label + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, dump.ToJsonString(JsonOptions));
            }
            catch (Exception ex)
            {
                Write($"{_label}: diagnostics dump failed: {ex.Message}");
            }
        }

        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (!_process.HasExited)
                {
                    Write($"{_label}: killing pid={_process.Id}");
                    _process.Kill(entireProcessTree: true);
                }

                _process.WaitForExit(15000);
            }
            catch (Exception ex)
            {
                Write($"{_label}: kill failed: {ex.Message}");
            }
            finally
            {
                _process.Dispose();
            }
        }
    }

    // ------------------------------------------------------------------ 报告

    private sealed record NoteState(
        JsonObject? Note,
        List<JsonObject> Versions,
        string? Title,
        string? Markdown);

    private sealed class Options
    {
        public required string ZipPath { get; init; }
        public required string ExpectedZipSha256 { get; init; }
        public required string ReleaseDir { get; init; }
        public required string CurrentAppDir { get; init; }
        public required string AppDataDir { get; init; }
        public required string OutDir { get; init; }
        public required string CurrentCommit { get; init; }
        public string ReleaseTag { get; init; } = "unknown";
        public string ReleaseAssetId { get; init; } = "unknown";
        public string ReleaseCommit { get; init; } = "unknown";
        public string RunUrl { get; init; } = "unknown";
        public string RunnerImage { get; init; } = "unknown";

        public static Options Parse(string[] args)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < args.Length; index += 2)
            {
                if (!args[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= args.Length)
                {
                    throw new ArgumentException("参数必须为 --name value 形式：" + string.Join(' ', args));
                }

                map[args[index][2..]] = args[index + 1];
            }

            string Get(string name) => map.TryGetValue(name, out var value)
                ? value
                : throw new ArgumentException("缺少参数 --" + name);

            return new Options
            {
                ZipPath = Path.GetFullPath(Get("zip")),
                ExpectedZipSha256 = Get("expected-sha256"),
                ReleaseDir = Path.GetFullPath(Get("release-dir")),
                CurrentAppDir = Path.GetFullPath(Get("current-app-dir")),
                AppDataDir = Path.GetFullPath(Get("appdata-dir")),
                OutDir = Path.GetFullPath(Get("out")),
                CurrentCommit = map.TryGetValue("current-commit", out var commit) ? commit : "unknown",
                ReleaseTag = map.TryGetValue("release-tag", out var tag) ? tag : "unknown",
                ReleaseAssetId = map.TryGetValue("release-asset-id", out var assetId) ? assetId : "unknown",
                ReleaseCommit = map.TryGetValue("release-commit", out var releaseCommit) ? releaseCommit : "unknown",
                RunUrl = map.TryGetValue("run-url", out var runUrl) ? runUrl : "unknown",
                RunnerImage = map.TryGetValue("runner-image", out var runnerImage) ? runnerImage : "unknown",
            };
        }
    }

    private static JsonArray ScenarioAssertions(JsonObject scenario)
    {
        if (scenario["assertions"] is JsonArray existing)
        {
            return existing;
        }

        var created = new JsonArray();
        scenario["assertions"] = created;
        return created;
    }

    private static void Assertion(
        JsonArray assertions,
        string id,
        string expected,
        string? actual,
        bool passed)
    {
        assertions.Add(new JsonObject
        {
            ["id"] = id,
            ["expected"] = expected,
            ["actual"] = actual,
            ["result"] = passed ? "PASS" : "FAIL",
        });
        Write($"assertion {id}: {(passed ? "PASS" : "FAIL")} expected='{expected}' actual='{actual}'");
    }

    private static void Check(JsonObject evidence, string id, string expected, string? actual, bool passed)
    {
        var results = evidence["checks"] as JsonArray ?? [];
        evidence["checks"] = results;
        results.Add(new JsonObject
        {
            ["id"] = id,
            ["expected"] = expected,
            ["actual"] = actual,
            ["result"] = passed ? "PASS" : "FAIL",
        });
    }

    private static void WriteReport(Options options, JsonObject evidence)
    {
        var reportPath = Path.Combine(options.OutDir, "report.json");
        File.WriteAllText(reportPath, evidence.ToJsonString(JsonOptions), new UTF8Encoding(false));
        var markdownPath = Path.Combine(options.OutDir, "report.md");
        File.WriteAllText(markdownPath, BuildMarkdown(evidence), new UTF8Encoding(false));
        var logPath = Path.Combine(options.OutDir, "harness.log");
        lock (LogSync)
        {
            File.WriteAllText(logPath, Log.ToString(), new UTF8Encoding(false));
        }

        Console.WriteLine("report: " + reportPath);
        Console.WriteLine("markdown: " + markdownPath);
    }

    private static string BuildMarkdown(JsonObject evidence)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 既有发行 EXE 旧笔记往返取证");
        builder.AppendLine();
        builder.AppendLine($"> 工具：`{evidence["tool"]}` · 开始：{evidence["startedUtc"]} · 结束：{evidence["finishedUtc"]}");
        builder.AppendLine();
        if (evidence["release"] is JsonObject release)
        {
            builder.AppendLine("## 发布资产");
            builder.AppendLine();
            builder.AppendLine("| 项 | 值 |");
            builder.AppendLine("| --- | --- |");
            builder.AppendLine($"| ZIP | `{Path.GetFileName(release["zipPath"]?.ToString())}` |");
            builder.AppendLine($"| 标签 | `{release["tag"]}` |");
            builder.AppendLine($"| 资产 ID | `{release["assetId"]}` |");
            builder.AppendLine($"| 标签提交 | `{release["tagCommit"]}` |");
            builder.AppendLine($"| 包内 VERSION | `{release["packagedVersion"]}` |");
            builder.AppendLine($"| ZIP 大小 | {release["zipSize"]} |");
            builder.AppendLine($"| ZIP SHA-256 | `{release["zipSha256"]}` |");
            if (release["exe"] is JsonObject exe)
            {
                builder.AppendLine($"| EXE | `{Path.GetFileName(exe["path"]?.ToString())}` |");
                builder.AppendLine($"| EXE SHA-256 | `{exe["sha256"]}` |");
                builder.AppendLine($"| EXE FileVersion | `{exe["fileVersion"]}` |");
                builder.AppendLine($"| EXE ProductVersion | `{exe["productVersion"]}` |");
            }
        }

        if (evidence["current"] is JsonObject current)
        {
            builder.AppendLine();
            builder.AppendLine("## 当前版本");
            builder.AppendLine();
            builder.AppendLine("| 项 | 值 |");
            builder.AppendLine("| --- | --- |");
            builder.AppendLine($"| 作业检出 SHA | `{current["head"]}` |");
            builder.AppendLine($"| #70 源码 SHA | `{current["pr70SourceHead"]}` |");
            builder.AppendLine($"| EXE SHA-256 | `{current["sha256"]}` |");
            builder.AppendLine($"| FileVersion | `{current["fileVersion"]}` |");
        }

        if (evidence["run"] is JsonObject run)
        {
            builder.AppendLine();
            builder.AppendLine($"- Actions run：{run["url"]}");
            builder.AppendLine($"- runner：`{run["runnerImage"]}`");
        }

        if (evidence["scenarios"] is JsonObject summaryScenarios)
        {
            var pass = 0;
            var fail = 0;
            var failed = new List<string>();
            var blocked = new List<string>();
            foreach (var pair in summaryScenarios)
            {
                if (pair.Value is not JsonObject scenario)
                {
                    continue;
                }

                if (scenario["blocked"] is not null)
                {
                    blocked.Add(pair.Key);
                }

                if (scenario["assertions"] is not JsonArray assertions)
                {
                    continue;
                }

                foreach (var item in assertions.OfType<JsonObject>())
                {
                    if (string.Equals(item["result"]?.ToString(), "PASS", StringComparison.Ordinal))
                    {
                        pass++;
                    }
                    else
                    {
                        fail++;
                        failed.Add($"{pair.Key}/{item["id"]}");
                    }
                }
            }

            builder.AppendLine();
            builder.AppendLine("## 断言汇总");
            builder.AppendLine();
            builder.AppendLine($"- PASS：{pass}");
            builder.AppendLine($"- FAIL：{fail}");
            builder.AppendLine($"- 未完成场景（blocked）：{(blocked.Count == 0 ? "无" : string.Join(", ", blocked))}");
            if (failed.Count > 0)
            {
                builder.AppendLine($"- FAIL 列表：{string.Join(", ", failed)}");
            }
        }

        if (evidence["isolation"] is JsonObject isolation)
        {
            builder.AppendLine();
            builder.AppendLine("## 隔离数据目录");
            builder.AppendLine();
            builder.AppendLine($"- 原 `%LOCALAPPDATA%`：`{isolation["originalLocalAppData"]}`");
            builder.AppendLine($"- 重定向目标：`{isolation["redirectTarget"]}`");
            builder.AppendLine($"- 探针生效：`{isolation["redirectEffective"]}`");
            builder.AppendLine($"- 笔记根：`{isolation["notesRoot"]}`");
        }

        if (evidence["scenarios"] is JsonObject scenarios)
        {
            foreach (var pair in scenarios)
            {
                if (pair.Value is not JsonObject scenario)
                {
                    continue;
                }

                builder.AppendLine();
                builder.AppendLine("## " + pair.Key);
                builder.AppendLine();
                if (scenario["description"] is { } description)
                {
                    builder.AppendLine(description.ToString());
                    builder.AppendLine();
                }

                if (scenario["provenance"] is { } provenance)
                {
                    builder.AppendLine($"> 来源：{provenance}");
                    builder.AppendLine();
                }

                if (scenario["blocked"] is { } blocked)
                {
                    builder.AppendLine($"> BLOCKED：{blocked}");
                    builder.AppendLine();
                }

                if (scenario["assertions"] is JsonArray assertions && assertions.Count > 0)
                {
                    builder.AppendLine("| 断言 | 结果 | 期望 | 实际 |");
                    builder.AppendLine("| --- | --- | --- | --- |");
                    foreach (var item in assertions.OfType<JsonObject>())
                    {
                        builder.AppendLine(
                            $"| {item["id"]} | {item["result"]} | {Escape(item["expected"]?.ToString())} | {Escape(item["actual"]?.ToString())} |");
                    }

                    builder.AppendLine();
                }

                if (scenario["steps"] is JsonArray steps)
                {
                    foreach (var step in steps.OfType<JsonObject>())
                    {
                        builder.AppendLine($"### {step["name"]} · {step["utc"]}");
                        builder.AppendLine();
                        if (step["ui"] is JsonObject ui)
                        {
                            builder.AppendLine($"- 窗口：`{ui["windowName"]}`");
                            builder.AppendLine($"- 标题框：`{ui["titleBox"]}`");
                            builder.AppendLine($"- SaveState：`{ui["saveStateText"]}`");
                            if (ui["rowTexts"] is JsonArray rows)
                            {
                                builder.AppendLine($"- 列表行：{string.Join(" ⟂ ", rows.Select(row => Escape(row?.ToString())))}");
                            }
                        }

                        if (step["note"] is JsonObject note)
                        {
                            builder.AppendLine($"- createdAt：`{note["createdAt"]}`");
                            builder.AppendLine($"- updatedAt：`{note["updatedAt"]}`（键存在：{(note["updatedAt"] is not null)}）");
                            builder.AppendLine($"- title：`{note["title"]}`");
                            builder.AppendLine($"- markdown：`{Escape(note["markdown"]?.ToString())}`");
                            builder.AppendLine($"- fields：`{note["keys"]?.ToJsonString()}`");
                        }

                        if (step["versions"] is JsonArray versions)
                        {
                            builder.AppendLine($"- 版本：{string.Join("；", versions.OfType<JsonObject>().Select(version => $"{version["reason"]}@{version["createdAt"]} id={ShortId(version["versionId"]?.ToString())} parent={ShortId(version["parentVersionId"]?.ToString())}"))}");
                        }

                        if (step["files"] is JsonArray files)
                        {
                            builder.AppendLine($"- 文件：{string.Join("；", files.OfType<JsonObject>().Select(file => $"{file["path"]} ({file["length"]}B, {ShortId(file["sha256"]?.ToString())})"))}");
                        }

                        builder.AppendLine();
                    }
                }
            }
        }

        if (evidence["fatal"] is JsonObject fatal)
        {
            builder.AppendLine("## FATAL");
            builder.AppendLine();
            builder.AppendLine("```");
            builder.AppendLine(fatal["stack"]?.ToString());
            builder.AppendLine("```");
        }

        return builder.ToString();
    }

    private static string Escape(string? value)
        => (value ?? string.Empty).Replace("|", "\\|").Replace("\r", string.Empty).Replace("\n", " / ");

    private static string ShortId(string? value)
        => string.IsNullOrEmpty(value) ? "<null>" : value.Length > 12 ? value[..12] : value;

    // ------------------------------------------------------------------ 通用

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(
        string fileName,
        string arguments,
        TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 " + fileName);
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // ignore
            }

            throw new TimeoutException(fileName + " 超时");
        }

        return (process.ExitCode, stdout, stderr);
    }

    private static JsonObject? ParseJsonObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static DateTimeOffset ParseTime(string? value)
        => DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.MinValue;

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Sha256Text(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static void ResetDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }

        Directory.CreateDirectory(path);
    }

    private static void Write(string message)
    {
        var line = $"[{DateTimeOffset.UtcNow:O}] {message}";
        Console.WriteLine(line);
        lock (LogSync)
        {
            Log.AppendLine(line);
        }
    }
}
