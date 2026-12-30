using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

/// <summary>
/// Locks the review-confirmed wiring of the native note editor. These are
/// deliberately source-level assertions for WPF event handlers: the project
/// runs on Linux, while the handlers themselves need a Windows WPF toolchain.
/// </summary>
public sealed class NativeNoteReviewGapTests
{
    [Fact]
    public void BodyRendersOneEditableFlowInsteadOfMarkdownSourceAndPreview()
    {
        var xaml = Read("src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml");

        Assert.Contains("x:Name=\"DocumentFlowPanel\"", xaml);
        Assert.DoesNotContain("x:Name=\"MarkdownBox\"", xaml);
        Assert.DoesNotContain("连续文档预览", xaml);
        Assert.DoesNotContain("Markdown 源文", xaml);
        Assert.Contains("文字可直接编辑", xaml);
    }

    [Fact]
    public void HandwritingEntryPointsStayInsideTheBody()
    {
        var code = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var xaml = Read("src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml");

        Assert.DoesNotContain("new HandwritingWindow", code);
        Assert.Contains("new InlineHandwritingEditor", code);
        Assert.Contains("FindInlineHandwritingHost", code);
        Assert.Contains("RunInlineHandwritingOperationAsync", code);
        Assert.Contains("OnAddHandwriting", xaml);
        Assert.Contains("OnEditHandwriting", xaml);
        Assert.Contains("在正文中编辑笔迹", code);
    }

    [Fact]
    public void RejectedInlineHandwritingSaveKeepsTheEditorOpen()
    {
        var code = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var replace = MethodBody(code, "ReplaceFlowBlockWithEditor");
        var save = MethodBody(code, "SaveInlineHandwritingAsync");

        Assert.Contains("if (await SaveInlineHandwritingAsync", replace);
        Assert.Contains("host.Content = previousContent", replace);
        Assert.Contains("InlineHandwritingNotSavedMessage", replace);
        Assert.Contains("return started && saved", save);
    }

    [Fact]
    public void InlineHandwritingCapturesBodyPositionAndAuthoredCanvasSize()
    {
        var code = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var add = MethodBody(code, "OnAddHandwriting");
        var begin = MethodBody(code, "BeginInsertInlineHandwriting");
        var saveNew = MethodBody(code, "SaveNewInlineHandwritingAsync");
        var saveExisting = MethodBody(code, "SaveInlineHandwritingAsync");
        var resize = MethodBody(code, "ResizeInlineHandwritingAsync");
        var persist = MethodBody(code, "PersistInlineHandwritingCanvasAsync");

        Assert.True(
            add.IndexOf("CaptureInlineInsertionPoint", StringComparison.Ordinal)
            < add.IndexOf(
                "BeginInsertInlineHandwriting",
                StringComparison.Ordinal));
        Assert.Contains(
            "PrepareInlineHandwritingDraftPlacement",
            begin);
        Assert.Contains("InsertInlineHandwritingHost", begin);
        Assert.Contains("insertMarkerAtIndex: insertionOffset", saveNew);
        Assert.Contains("markerWidth: displaySize.Width", saveNew);
        Assert.Contains("markerHeight: displaySize.Height", saveNew);
        Assert.Contains("replaceHandwritingMaterialId", saveExisting);
        Assert.Contains("markerWidth: capture.Width", saveExisting);
        Assert.Contains("markerHeight: capture.Height", saveExisting);
        Assert.DoesNotContain("RemoveHandwritingAsync", saveExisting);
        Assert.DoesNotContain("SetMarkdownWithInsertedMarkers", saveExisting);
        Assert.DoesNotContain("缩小", code);
        Assert.DoesNotContain("放大", code);
        Assert.DoesNotContain("原始尺寸", code);
        Assert.DoesNotContain("SetHandwritingDisplaySizeAsync", code);
        Assert.Contains("PersistInlineHandwritingCanvasAsync(", resize);
        Assert.Contains("editor.ResizeCanvas(", resize);
        Assert.Contains("ResizeHandwritingAsync(", persist);
        Assert.Contains("InlineHandwritingEditor.TryCapture(", persist);
        Assert.Contains("OnDocumentTextLostFocus", code);
        Assert.Contains("UpdateActiveFlowCaret", MethodBody(code, "OnDocumentTextLostFocus"));
        Assert.Contains("HandwritingResizeHandle", code);
        Assert.Contains("InlineHandwritingCardResizeBinding", code);
        Assert.Contains("重试预览", code);
        Assert.Contains("ApplyInlineHandwritingPreviewSize", code);
    }

    [Fact]
    public void InstallerAndLaunchEntryForwardTheNotesCommand()
    {
        var program = Read(
            "src", "client-windows", "Pim.Client.App", "Program.cs");
        var app = Read(
            "src", "client-windows", "Pim.Client.App", "App.xaml.cs");
        var channel = Read(
            "src", "client-windows", "Pim.Client.App", "Services", "SingleInstanceCommandChannel.cs");
        var installer = Read("installer", "pim-setup.iss");
        var installScript = Read("publish", "install.ps1");

        Assert.Contains("AppLaunchCommand.Parse(args)", program);
        Assert.Contains("SingleInstanceCommandChannel.TrySendOpenNotes()", program);
        Assert.Contains("SingleInstanceCommandChannel.StartServer", app);
        Assert.Contains("AppLaunchAction.OpenNotes", app);
        Assert.Contains("Dispatcher.Invoke", app);
        Assert.Contains("PipeOptions.CurrentUserOnly", channel);
        Assert.Contains("TimeSpan.FromSeconds(5)", channel);
        Assert.Contains("OpenNotesCommand", channel);
        Assert.Contains("Parameters: \"--notes\"", installer);
        Assert.Contains("PIM 笔记", installer);
        Assert.Contains("PIM 笔记.lnk", installScript);
        Assert.Contains("$NotesShortcut.Arguments = \"--notes\"", installScript);
    }

    [Fact]
    public void FinishCannotDiscardAnOpenInlineHandwritingEditor()
    {
        var code = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var finish = MethodBody(code, "FinishCurrentNoteAsync");

        Assert.Contains("HasOpenInlineHandwritingEditor", finish);
        Assert.Contains("请先保存或取消", finish);
    }

    [Fact]
    public void OpenInlineHandwritingDraftBlocksNoteSwitchAndWindowClose()
    {
        var code = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var load = MethodBody(code, "LoadNoteThroughBarrierAsync");
        var close = MethodBody(code, "OnClosing");

        Assert.Contains("HasOpenInlineHandwritingEditor", load);
        Assert.Contains("请先保存或取消", load);
        Assert.Contains("HasOpenInlineHandwritingEditor", close);
        Assert.Contains("请先保存或取消", close);
    }

    [Fact]
    public void CloudResultSaveUsesTheFinishBarrierAndVersionSelectionIsHidden()
    {
        var code = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var xaml = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml");
        var save = MethodBody(code, "OnSaveCloudRevision");
        Assert.Contains("TryRunNoteOperationAsync", save);
        Assert.Contains("SaveManualRevisionAsync", save);
        Assert.DoesNotContain("SelectDerivedVersionAsync", code);
        Assert.DoesNotContain("OnSelectCloudResultVersion", code);
        Assert.DoesNotContain("x:Name=\"CloudArtifactsList\"", xaml);
        Assert.DoesNotContain("设为结果当前版本", xaml);
        Assert.DoesNotContain("x:Name=\"CloudVersionsList\"", xaml);
        Assert.DoesNotContain("x:Name=\"VersionsBox\"", xaml);
        Assert.Contains("UseServerContentButton", xaml);
        Assert.Contains("KeepDeviceChangesButton", xaml);
        Assert.True(
            save.IndexOf("TryRunNoteOperationAsync", StringComparison.Ordinal)
                < save.IndexOf("SaveManualRevisionAsync", StringComparison.Ordinal),
            "The save request must start inside the note operation barrier.");
    }

    [Fact]
    public void KeepDeviceChangesUsesTheLatestLocalContentAndPreservesCleanupWarnings()
    {
        var code = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var keep = MethodBody(code, "KeepDeviceChangesAsync");
        var useServer = MethodBody(code, "UseServerContentAsync");

        Assert.Contains("_current.CurrentVersionId != conflictVersionId", keep);
        Assert.Contains("UploadVersionAsync", keep);
        Assert.Contains("uploaded.Upload.HasConflict", keep);
        Assert.Contains("EnsureResolvedVersionIsCurrent", keep);
        Assert.Contains("LocalNotePayloadCleanupOutcome.Retained", keep);
        Assert.Contains("LocalNotePayloadCleanupOutcome.PartlyCleaned", keep);
        Assert.Contains("cloudRefreshSucceeded", keep);
        Assert.Contains("IsResolvedVersionCurrent(refreshedCurrent, resolvedVersionId)", keep);
        Assert.Contains("cleanupWarning = true", keep);
        Assert.Contains("CloudStatusText.Text = cleanupWarning", keep);
        Assert.Contains("RefreshCloudVersionsAsync(showErrors: true)", keep);
        Assert.Contains("OpenNoteFromEntryCoreAsync", useServer);
        Assert.Contains("await RefreshCloudVersionsAsync(showErrors: true)", useServer);
        Assert.DoesNotContain("USER 人工修订", code, StringComparison.Ordinal);
    }

    [Fact]
    public void FailureNoticesKeepSafeSummariesAndAdministratorDiagnostics()
    {
        var code = Read(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var xaml = Read("src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml");
        var showFailure = MethodBody(code, "ShowFailure");
        var showNotice = MethodBody(code, "ShowNotice");
        var roleVisibility = MethodBody(code, "UpdateRoleRestrictedVisibility");
        var authSessionChanged = MethodBody(code, "OnAuthSessionChanged");
        var notesPresentation = MethodBody(code, "ApplyNotesPresentation");

        Assert.Contains("NativeNoteFailure.Describe", showFailure);
        Assert.Contains("NativeNoteFailure.Details", showFailure);
        Assert.Contains("Logger.Error", showFailure);
        Assert.Contains("retry", showFailure);
        Assert.Contains("NoticeDetailsExpander", xaml);
        Assert.Contains("IsAdministrator ? details ?? string.Empty : string.Empty", showNotice);
        Assert.Contains("NoticeDetailsExpander.Visibility = IsAdministrator &&", showNotice);
        Assert.Contains("private bool IsAdministrator => _auth?.IsAdministrator == true;", code);
        Assert.Contains("ServerDirectoryButton", roleVisibility);
        Assert.Contains("CloudDiagnosticsExpander", roleVisibility);
        Assert.Contains("CloudDiagnosticsText.Text = string.Empty", roleVisibility);
        Assert.Contains("NoticeDetailsText.Text = string.Empty", roleVisibility);
        Assert.Contains("RenderSearchErrorDetails()", roleVisibility);
        Assert.Contains("UpdateRoleRestrictedVisibility()", authSessionChanged);
        Assert.Contains("ApplyNotesPresentation()", authSessionChanged);
        Assert.Contains("var hasErrorDetails = IsAdministrator", notesPresentation);
        Assert.Contains("var detailsText = IsAdministrator", notesPresentation);
        Assert.Contains("var showHistoryDetails = IsAdministrator", notesPresentation);
        Assert.Contains("IsAdministrator && SearchFailed", code);
        Assert.Contains("NotesStateCreateButton", xaml);
        Assert.Contains("NotesStateClearSearchButton", xaml);
        Assert.Contains("NotesStateFeedback", xaml);
    }

    [Fact]
    public void FailureDescriptionIsStableAndTraceable()
    {
        var noteId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var exception = new IOException("固定版本写入失败");

        var summary = NativeNoteFailure.Describe("结束记录", exception, noteId);
        var details = NativeNoteFailure.Details(
            "结束记录",
            exception,
            noteId,
            DateTimeOffset.Parse("2026-11-29T08:00:00+08:00"));

        Assert.Contains("结束记录", summary);
        Assert.Contains("本机文件读写未完成", summary);
        Assert.DoesNotContain(nameof(IOException), summary);
        Assert.DoesNotContain(noteId.ToString("D"), summary);
        Assert.DoesNotContain("固定版本写入失败", summary);
        Assert.Contains(noteId.ToString("D"), details);
        Assert.Contains(nameof(IOException), details);
        Assert.Contains("固定版本写入失败", details);
        Assert.Contains("异常堆栈", details);
        Assert.Contains("2026-11-29 08:00:00 +08:00", details);
    }

    [Fact]
    public void Z01HistoryAndTechnicalIdentityAreAdministratorScoped()
    {
        var notesCode = Read("src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var notesXaml = Read("src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml");
        var cloudCode = Read("src", "client-windows", "Pim.Client.App", "CloudNoteSourcesWindow.xaml.cs");
        var suggestionsCode = Read("src", "client-windows", "Pim.Client.App", "NoteTaskSuggestionsWindow.xaml.cs");
        var suggestionsXaml = Read("src", "client-windows", "Pim.Client.App", "NoteTaskSuggestionsWindow.xaml");
        var organizationCode = Read("src", "client-windows", "Pim.Client.App", "NativeNotesWindow.LibraryOrganization.cs");
        var uploadHistory = Read("src", "client-windows", "Pim.Client.App", "NativeNotesWindow.UploadHistory.cs");
        var presentation = Read("src", "client-windows", "Pim.Client.Core", "Services", "Notes", "NativeNoteListPresentation.cs");
        var refresh = MethodBody(notesCode, "RefreshCloudVersionsAsync");
        var uploadNote = MethodBody(notesCode, "UploadNoteAsync");
        var keepChanges = MethodBody(notesCode, "OnKeepDeviceChanges");
        var cloudRoleChange = MethodBody(cloudCode, "OnAuthSessionChanged");
        var storageCode = Read("src", "client-windows", "Pim.Client.App", "StorageCacheWindow.xaml.cs");
        var storageRoleRefresh = MethodBody(storageCode, "RefreshForCurrentRole");

        Assert.Contains("GetService<AuthService>()", notesCode);
        Assert.Contains("private bool IsAdministrator => _auth?.IsAdministrator == true;", notesCode);
        Assert.Contains("if (!IsAdministrator)", MethodBody(notesCode, "OnOpenCloudSources"));
        Assert.Contains("ServerDirectoryButton", notesXaml);
        Assert.Contains("Visibility", notesXaml);
        Assert.Contains("GetService<AuthService>()", cloudCode);
        Assert.Contains("private bool IsAdministrator => _auth?.IsAdministrator == true;", cloudCode);
        Assert.Contains("if (!IsAdministrator)", MethodBody(cloudCode, "OnRestore"));
        Assert.Contains("if (!IsAdministrator)", MethodBody(cloudCode, "SelectCurrent"));
        Assert.Contains("cancellationToken: _authorizationLost.Token", MethodBody(cloudCode, "RestoreAsync"));
        Assert.Contains("_authorizationLost.Cancel()", MethodBody(cloudCode, "OnAuthSessionChanged"));
        Assert.Contains("SourcesList.ItemsSource = null", cloudRoleChange);
        Assert.DoesNotContain("ex.Message", cloudCode, StringComparison.Ordinal);
        Assert.Contains("SourceDiagnosticsExpander", suggestionsXaml);
        Assert.Contains("GetService<AuthService>()", suggestionsCode);
        Assert.Contains("if (_auth?.IsAdministrator == true)", suggestionsCode);
        Assert.Contains("DescribeUploadDiagnostics", uploadHistory);
        Assert.Contains("无标题笔记", uploadHistory);
        Assert.Contains("NoteUploadHistoryList.ItemsSource = null", MethodBody(uploadHistory, "RefreshOpenUploadHistory"));
        Assert.DoesNotContain("UploadCorrelationId", MethodBody(presentation, "DescribeUploadError"));
        Assert.DoesNotContain("binding.UploadError", MethodBody(presentation, "DescribeUploadError"));
        Assert.DoesNotContain("binding.UploadError", MethodBody(presentation, "BuildStatusSummary"));
        Assert.Contains("CloudDiagnosticsText.Text", uploadNote);
        Assert.DoesNotContain("message += $\" · 关联编号", uploadNote, StringComparison.Ordinal);
        Assert.DoesNotContain("CorrelationId", MethodBody(organizationCode, "DescribeOrganizationException"));
        Assert.DoesNotContain("ex.Message", keepChanges, StringComparison.Ordinal);
        Assert.Contains("本机清理核对未完成", refresh);
        Assert.Contains("RetainedItemsList.ItemsSource = Array.Empty<StorageRetentionRow>()", storageRoleRefresh);
        Assert.Contains("StorageStatusPanel.Details = string.Empty", storageRoleRefresh);
        Assert.Contains("CacheResultText.Text = string.Empty", storageRoleRefresh);
    }

    private static string Read(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new FileNotFoundException($"Could not find repository file {Path.Combine(parts)}.");
    }

    private static string MethodBody(string code, string methodName)
    {
        var declaration = System.Text.RegularExpressions.Regex.Match(
            code,
            $@"^[ \t]*(?:public|private|protected|internal)\b[^\r\n]*\b{System.Text.RegularExpressions.Regex.Escape(methodName)}\s*\(",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        Assert.True(declaration.Success, $"Method {methodName} was not found.");
        var bodyStart = code.IndexOf('{', declaration.Index + declaration.Length);
        Assert.True(bodyStart >= 0, $"Method {methodName} has no body.");

        var depth = 0;
        for (var index = bodyStart; index < code.Length; index++)
        {
            switch (code[index])
            {
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return code[bodyStart..(index + 1)];
                    }

                    break;
            }
        }

        throw new InvalidDataException($"Method {methodName} is not balanced.");
    }
}
