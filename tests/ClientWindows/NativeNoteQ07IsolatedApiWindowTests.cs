using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Sdk;
using Button = System.Windows.Controls.Button;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

/// <summary>
/// Q07 / F03 / F09 的 Windows 真实窗口取证。
///
/// <para>
/// 一个用例覆盖普通 <c>Uploaded</c> 的精确版本清理、索引保留、按版本和文件指纹恢复，
/// 以及独占文件保留后重试；另一个用例覆盖完整 <c>Conflict</c> 回执清理本机原件、
/// 同账号第二客户端会话按既有 <c>promote</c> 选边、原窗口从「核对并重试清理」入口
/// 按精确版本回执清理，并验证云端两版在 head 再次变化后仍可按固定身份读回。
/// 另一个用例点击真实窗口的两个冲突选边按钮，验证服务器内容自动加载、冲突后设备新编辑上传，
/// 以及本机清理失败提示在云端状态刷新后仍保留。
/// </para>
///
/// <para>
/// 服务是同一 Windows job 内的一次性回环 API（<see cref="IsolatedApiEnvironment"/>）；
/// 这里不是测试替身，也不冒充真实跨设备或 #633 的 <c>resolve-conflict</c> 契约。
/// </para>
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteQ07IsolatedApiWindowTests(WpfApplicationFixture wpf) : IAsyncLifetime
{
    private const string UploadedBody = "Q07 普通上传：材料随固定版本进入云端。";
    private const string ConflictBody = "Q07 冲突原件：本机先写下的固定版本。";
    private const string ConflictSecondBody = "Q07 冲突原件：同账号第二客户端会话写入的当前版。";
    private const string ConflictThirdBody = "Q07 冲突原件：选边后当前版再次变化。";

    private static readonly byte[] OnePixelPng =
    [
        0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
        0x00, 0x00, 0x00, 0x0d, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1f, 0x15, 0xc4,
        0x89, 0x00, 0x00, 0x00, 0x0a, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9c, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0d, 0x0a, 0x2d, 0xb4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4e, 0x44, 0xae,
        0x42, 0x60, 0x82,
    ];
    private static readonly byte[] ExclusivePhotoBytes =
        [.. OnePixelPng, 0x00];

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-windows75-q07-" + Guid.NewGuid().ToString("N"));
    private readonly CompleteGate _gate = new();
    private readonly List<ServiceProvider> _providers = [];
    private readonly List<NativeNotesWindow> _windows = [];

    private IsolatedApiEnvironment _isolated = null!;
    private ApiClient _mainApi = null!;
    private AuthService _mainAuth = null!;
    private LocalNoteStore _mainStore = null!;
    private ServiceProvider _mainServices = null!;
    private IServiceProvider? _previousServices;
    private string _mainAccountId = string.Empty;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _isolated = await IsolatedApiEnvironment.StartAsync(
            IsolatedApiMode.EmptyAdmin);

        _mainApi = new ApiClient(() => new GatedHandler(_gate));
        _mainApi.SetBaseUrl(_isolated.ApiBaseUrl);
        _mainAuth = new AuthService(
            _mainApi,
            Path.Combine(_root, "main-token.json"));
        _mainAuth.ServerUrl = _isolated.ApiBaseUrl;
        Assert.True(
            await _mainAuth.LoginAsync(_isolated.AdminUsername, _isolated.AdminPassword),
            "主窗口会话无法登录同一隔离管理员账号。");
        _mainAccountId = CanonicalAccountId(_mainAuth);

        _mainStore = new LocalNoteStore(Path.Combine(_root, "main-notes"));
        await _mainStore.EnsureInitializedAsync();
        _mainServices = BuildServices(_mainStore, _mainApi, _mainAuth);
        _previousServices = SwapServices(_mainServices);
    }

    public async Task DisposeAsync()
    {
        if (_windows.Count > 0)
        {
            await wpf.RunAsync(() =>
            {
                foreach (var window in _windows)
                {
                    CloseWindow(window);
                }

                return Task.CompletedTask;
            });
        }

        if (_previousServices is not null)
        {
            SwapServices(_previousServices);
        }

        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        if (_isolated is not null)
        {
            await _isolated.DisposeAsync();
        }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task UploadedWindowReceiptDeletesOnlyItsOwnPayloadAndRetainsARestorableIndex()
    {
        const string title = "Q07 Uploaded 普通回执";
        var (note, material) = await CreateMaterialNoteAsync(
            _mainStore,
            title,
            UploadedBody);
        var versionId = note.CurrentVersionId;
        var bundle = await new ServerNoteMaterialBundleBuilder(_mainStore)
            .BuildAsync(note.NoteId, versionId);
        var materialPath = Path.Combine(_mainStore.Root, material.RelativePath);
        var materialBytes = await File.ReadAllBytesAsync(materialPath);
        Assert.True(File.Exists(materialPath));
        Assert.Equal(material.ContentSha256, Sha256(materialBytes));

        CloudNoteMaterialSyncResult? uploaded = null;
        await wpf.RunAsync(async () =>
        {
            var window = await OpenWindowAsync(note.NoteId);
            try
            {
                Assert.Equal(
                    "核对并重试清理",
                    Assert.IsType<Button>(window.FindName("ReconcileCleanupButton")).Content);
                Assert.Contains(UploadedBody, BodyEditor(window).Text, StringComparison.Ordinal);
                uploaded = await window.UploadCurrentVersionForTestAsync();
            }
            finally
            {
                CloseWindow(window);
            }
        });

        var result = uploaded
            ?? throw new XunitException("窗口上传没有返回固定版本回执。");
        Assert.Equal("Uploaded", result.Upload.Phase);
        Assert.Equal(note.NoteId.ToString("D"), result.Upload.NoteId);
        Assert.Equal(versionId.ToString("D"), result.Upload.VersionId);
        Assert.Equal(versionId.ToString("D"), result.Upload.CurrentVersionId);
        Assert.True(result.Upload.IsCurrent);
        Assert.False(result.Upload.HasConflict);
        AssertUploadedPartsComplete(result.Upload);
        Assert.Equal("Uploaded", result.Binding.Phase);
        Assert.False(result.Binding.HasConflict);

        var cleanup = result.Cleanup
            ?? throw new XunitException("Uploaded 回执没有返回本机清理结果。");
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, cleanup.Outcome);
        var receipt = cleanup.Receipt
            ?? throw new XunitException("Cleaned 结果没有持久化整版回执。");
        Assert.Equal(note.NoteId, receipt.NoteId);
        Assert.Equal(versionId, receipt.VersionId);
        Assert.Equal("Uploaded", receipt.Phase);
        Assert.True(receipt.IsCurrent);
        Assert.False(receipt.HasConflict);
        Assert.Equal(versionId.ToString("D"), receipt.CurrentVersionId?.ToString("D"));
        Assert.Equal(Sha256(bundle.ManifestJson), receipt.ManifestSha256);
        Assert.Equal(bundle.Files.Count, receipt.Files.Count);
        Assert.Equal(
            MainAccountScopeHash,
            receipt.AccountScopeHash);
        Assert.True(cleanup.ReleasedBytes > 0);
        Assert.False(File.Exists(materialPath));

        Assert.True(File.Exists(NotePath(_mainStore.Root, note.NoteId)));
        Assert.True(File.Exists(VersionPath(_mainStore.Root, note.NoteId, versionId)));
        Assert.True(File.Exists(Path.Combine(_mainStore.Root, "cloud-bindings.json")));

        var reopened = new LocalNoteStore(_mainStore.Root);
        var loaded = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(versionId, loaded.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, loaded.PayloadState);
        Assert.Equal(material.MaterialId, Assert.Single(loaded.Materials).MaterialId);
        var reloadedVersion = await reopened.LoadVersionAsync(note.NoteId, versionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, reloadedVersion.PayloadState);
        Assert.NotNull(reloadedVersion.LastCleanup);
        Assert.Equal(receipt.ReceiptSha256, reloadedVersion.LastCleanup!.ReceiptSha256);
        var binding = await reopened.LoadCloudBindingAsync(
            note.NoteId,
            MainServerUrl,
            _mainAccountId);
        Assert.NotNull(binding);
        Assert.Equal(versionId, binding!.LastVersionId);
        Assert.Equal("Uploaded", binding.Phase);
        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            reopened.ResolveVersionMaterialsAsync(note.NoteId, versionId));

        var server = await ReadServerVersionAsync(_mainApi, versionId);
        Assert.Equal("Uploaded", server.Version.Upload.Phase);
        Assert.True(server.Version.Upload.IsCurrent);
        Assert.False(server.Version.Upload.HasConflict);
        AssertVersionMatchesBundle(bundle, server);

        var (restoreStore, restored) = await RestoreIntoFreshStoreAsync(versionId);
        Assert.Equal(note.NoteId, restored.Import.SourceNoteId);
        Assert.Equal(versionId, restored.Import.SourceVersionId);
        var restoredNote = await restoreStore.LoadAsync(restored.Import.NoteId);
        Assert.Contains(UploadedBody, restoredNote.Markdown, StringComparison.Ordinal);
        var restoredMaterial = Assert.Single(restored.Import.Materials);
        Assert.Equal(LocalNoteMaterialKind.Photo, restoredMaterial.Kind);
        Assert.Equal(material.ContentSha256, restoredMaterial.ContentSha256);
        Assert.Equal(
            materialBytes,
            await File.ReadAllBytesAsync(
                Path.Combine(restoreStore.Root, restoredMaterial.RelativePath)));

        await AssertExclusiveFileRetryAsync();

        TraceReceipt(
            "uploaded",
            new
            {
                noteId = note.NoteId,
                versionId,
                currentVersionId = result.Upload.CurrentVersionId,
                phase = result.Upload.Phase,
                manifestSha256 = receipt.ManifestSha256,
                receiptSha256 = receipt.ReceiptSha256,
                files = server.Files,
                localDeleted = !File.Exists(materialPath),
                localIndexRetained = true,
                releasedBytes = cleanup.ReleasedBytes,
                restoredSha256 = restoredMaterial.ContentSha256,
            });
    }

    [Fact]
    public async Task ConflictWindowReceiptCleansOriginalsWithoutChangingSelection()
    {
        const string title = "Q07 Conflict 选边清理";
        var (note, material) = await CreateMaterialNoteAsync(
            _mainStore,
            title,
            ConflictBody);
        var candidateVersionId = note.CurrentVersionId;
        var candidateBundle = await new ServerNoteMaterialBundleBuilder(_mainStore)
            .BuildAsync(note.NoteId, candidateVersionId);
        var candidatePath = Path.Combine(_mainStore.Root, material.RelativePath);
        var candidateBytes = await File.ReadAllBytesAsync(candidatePath);
        Assert.True(File.Exists(candidatePath));
        Assert.Equal(material.ContentSha256, Sha256(candidateBytes));

        var secondRoot = Path.Combine(_root, "second-notes");
        CopyDirectory(_mainStore.Root, secondRoot);

        var secondApi = new ApiClient();
        secondApi.SetBaseUrl(_isolated.ApiBaseUrl);
        var secondAuth = new AuthService(
            secondApi,
            Path.Combine(_root, "second-token.json"));
        secondAuth.ServerUrl = _isolated.ApiBaseUrl;
        Assert.True(
            await secondAuth.LoginAsync(_isolated.AdminUsername, _isolated.AdminPassword),
            "同账号第二客户端会话无法独立登录隔离 API。");
        Assert.Equal(_mainAccountId, CanonicalAccountId(secondAuth));

        var secondStore = new LocalNoteStore(secondRoot);
        await secondStore.EnsureInitializedAsync();
        var secondCloud = new CloudNoteMaterialService(secondApi, secondAuth, secondStore);

        var gateSession = _gate.Arm();
        NativeNotesWindow? mainWindow = null;
        CloudNoteMaterialSyncResult? conflicted = null;
        LocalNoteDocument? secondNoteAfterConflict = null;
        ServerNoteMaterialBundle? secondBundle = null;
        NoteMaterialUploadDto? secondUpload = null;
        try
        {
            await wpf.RunAsync(async () =>
            {
                mainWindow = await OpenWindowAsync(note.NoteId);
                Assert.Equal(
                    "核对并重试清理",
                    Assert.IsType<Button>(mainWindow.FindName("ReconcileCleanupButton")).Content);
                Assert.Contains(ConflictBody, BodyEditor(mainWindow).Text, StringComparison.Ordinal);

                var uploadTask = mainWindow.UploadCurrentVersionForTestAsync();
                await gateSession.WaitReachedAsync(TimeSpan.FromMinutes(3));

                var secondCopy = await secondStore.LoadAsync(note.NoteId);
                secondNoteAfterConflict = await secondStore.SaveAsync(
                    note.NoteId,
                    secondCopy.Title,
                    ConflictSecondBody);
                secondBundle = await new ServerNoteMaterialBundleBuilder(secondStore)
                    .BuildAsync(note.NoteId, secondNoteAfterConflict.CurrentVersionId);
                secondUpload = await UploadDirectAsync(secondApi, secondBundle);
                Assert.Equal("Uploaded", secondUpload.Phase);
                Assert.True(secondUpload.IsCurrent);
                Assert.False(secondUpload.HasConflict);
                AssertUploadedPartsComplete(secondUpload);

                gateSession.Release();
                conflicted = await uploadTask;
            });
        }
        finally
        {
            gateSession.Release();
            _gate.Disarm(gateSession);
        }

        var conflict = conflicted
            ?? throw new XunitException("冲突窗口没有返回固定版本回执。");
        Assert.Equal("Conflict", conflict.Upload.Phase);
        Assert.True(conflict.Upload.HasConflict);
        Assert.False(conflict.Upload.IsCurrent);
        Assert.Equal(note.NoteId.ToString("D"), conflict.Upload.NoteId);
        Assert.Equal(candidateVersionId.ToString("D"), conflict.Upload.VersionId);
        Assert.Equal(
            secondNoteAfterConflict!.CurrentVersionId.ToString("D"),
            conflict.Upload.CurrentVersionId);
        AssertUploadedPartsComplete(conflict.Upload);
        var conflictCleanup = conflict.Cleanup
            ?? throw new XunitException("Conflict 回执没有返回本机清理结果。");
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, conflictCleanup.Outcome);
        Assert.False(File.Exists(candidatePath));

        var candidateConflict = await ReadServerVersionAsync(_mainApi, candidateVersionId);
        var currentConflict = await ReadServerVersionAsync(
            _mainApi,
            secondNoteAfterConflict.CurrentVersionId);
        Assert.Equal("Conflict", candidateConflict.Version.Upload.Phase);
        Assert.True(candidateConflict.Version.Upload.HasConflict);
        Assert.False(candidateConflict.Version.Upload.IsCurrent);
        Assert.Equal("Uploaded", currentConflict.Version.Upload.Phase);
        Assert.True(currentConflict.Version.Upload.IsCurrent);
        Assert.False(currentConflict.Version.Upload.HasConflict);
        AssertVersionMatchesBundle(candidateBundle, candidateConflict);
        AssertVersionMatchesBundle(secondBundle!, currentConflict);

        var (candidateRestoreStore, candidateRestore) =
            await RestoreIntoFreshStoreAsync(candidateVersionId);
        Assert.Equal(note.NoteId, candidateRestore.Import.SourceNoteId);
        Assert.Equal(candidateVersionId, candidateRestore.Import.SourceVersionId);
        var candidateRestoredNote = await candidateRestoreStore.LoadAsync(
            candidateRestore.Import.NoteId);
        Assert.Contains(
            ConflictBody,
            candidateRestoredNote.Markdown,
            StringComparison.Ordinal);
        var candidateRestoreMaterial = Assert.Single(candidateRestore.Import.Materials);
        Assert.Equal(material.ContentSha256, candidateRestoreMaterial.ContentSha256);
        Assert.Equal(
            candidateBytes,
            await File.ReadAllBytesAsync(
                Path.Combine(candidateRestoreStore.Root, candidateRestoreMaterial.RelativePath)));

        var (currentRestoreStore, currentRestore) =
            await RestoreIntoFreshStoreAsync(secondNoteAfterConflict.CurrentVersionId);
        Assert.Equal(secondNoteAfterConflict.CurrentVersionId, currentRestore.Import.SourceVersionId);
        var currentRestoredNote = await currentRestoreStore.LoadAsync(
            currentRestore.Import.NoteId);
        Assert.Contains(
            ConflictSecondBody,
            currentRestoredNote.Markdown,
            StringComparison.Ordinal);
        var currentRestoreMaterial = Assert.Single(currentRestore.Import.Materials);
        Assert.Equal(material.ContentSha256, currentRestoreMaterial.ContentSha256);
        Assert.Equal(
            candidateBytes,
            await File.ReadAllBytesAsync(
                Path.Combine(currentRestoreStore.Root, currentRestoreMaterial.RelativePath)));

        var reopenedStore = new LocalNoteStore(_mainStore.Root);
        var reopenedProvider = BuildServices(reopenedStore, _mainApi, _mainAuth);
        await wpf.RunAsync(async () =>
        {
            SwapServices(reopenedProvider);
            try
            {
                var reopenedWindow = await OpenWindowAsync(note.NoteId);
                try
                {
                    var reopenedMaterials = Assert.IsType<ListBox>(
                        reopenedWindow.FindName("MaterialsList"));
                    Assert.Contains(
                        reopenedMaterials.Items.Cast<LocalNoteMaterial>(),
                        item => item.MaterialId == material.MaterialId);
                    var reopenedNote = await reopenedStore.LoadAsync(note.NoteId);
                    Assert.Equal(candidateVersionId, reopenedNote.CurrentVersionId);
                    Assert.Equal(LocalNotePayloadState.Cleaned, reopenedNote.PayloadState);
                    await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
                        reopenedStore.ResolveVersionMaterialsAsync(
                            note.NoteId,
                            candidateVersionId));
                }
                finally
                {
                    CloseWindow(reopenedWindow);
                }
            }
            finally
            {
                SwapServices(_mainServices);
            }
        });

        LocalNotePayloadCleanupResult? unresolved = null;
        await wpf.RunAsync(async () =>
        {
            unresolved = await mainWindow!.ReconcileCleanupFromRetryEntryForTestAsync();
        });
        var unresolvedCleanup = unresolved
            ?? throw new XunitException("冲突未解决时的清理核对没有返回结果。");
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, unresolvedCleanup.Outcome);
        Assert.NotNull(unresolvedCleanup.Receipt);
        Assert.False(File.Exists(candidatePath));

        var promoted = await secondCloud.PromoteVersionAsync(
            note.NoteId,
            candidateVersionId,
            secondNoteAfterConflict.CurrentVersionId);
        Assert.Equal(candidateVersionId.ToString("D"), promoted.VersionId);
        Assert.Equal("Uploaded", promoted.Phase);
        Assert.True(promoted.IsCurrent);
        Assert.False(promoted.HasConflict);
        Assert.Equal(candidateVersionId.ToString("D"), promoted.CurrentVersionId);

        var promotedCopy = await secondStore.LoadAsync(note.NoteId);
        var headChangeNote = await secondStore.SaveAsync(
            note.NoteId,
            promotedCopy.Title,
            ConflictThirdBody);
        var headChangeBundle = await new ServerNoteMaterialBundleBuilder(secondStore)
            .BuildAsync(note.NoteId, headChangeNote.CurrentVersionId);
        var headChangeUpload = await secondCloud.UploadVersionAsync(
            note.NoteId,
            headChangeNote.CurrentVersionId,
            userConfirmedStorage: true);
        Assert.Equal("Uploaded", headChangeUpload.Upload.Phase);
        Assert.True(headChangeUpload.Upload.IsCurrent);
        Assert.Equal(
            headChangeNote.CurrentVersionId.ToString("D"),
            headChangeUpload.Upload.CurrentVersionId);
        Assert.Equal(
            candidateVersionId.ToString("D"),
            headChangeUpload.Upload.BaseVersionId);

        var candidateAfterPromote = await ReadServerVersionAsync(_mainApi, candidateVersionId);
        var currentAfterPromote = await ReadServerVersionAsync(
            _mainApi,
            secondNoteAfterConflict.CurrentVersionId);
        Assert.Equal("Uploaded", candidateAfterPromote.Version.Upload.Phase);
        Assert.False(candidateAfterPromote.Version.Upload.IsCurrent);
        Assert.False(candidateAfterPromote.Version.Upload.HasConflict);
        Assert.Equal("Uploaded", currentAfterPromote.Version.Upload.Phase);
        Assert.False(currentAfterPromote.Version.Upload.IsCurrent);
        Assert.Equal(
            headChangeNote.CurrentVersionId.ToString("D"),
            candidateAfterPromote.Version.Upload.CurrentVersionId);
        AssertVersionMatchesBundle(candidateBundle, candidateAfterPromote);
        AssertVersionMatchesBundle(secondBundle!, currentAfterPromote);

        LocalNotePayloadCleanupResult? reconciled = null;
        await wpf.RunAsync(async () =>
        {
            reconciled = await mainWindow!.ReconcileCleanupFromRetryEntryForTestAsync();
        });
        var cleanup = reconciled
            ?? throw new XunitException("「核对并重试清理」入口没有返回结果。");
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, cleanup.Outcome);
        var receipt = cleanup.Receipt
            ?? throw new XunitException("已清理 Conflict 版本没有保留本机回执。");
        Assert.Equal(candidateVersionId, receipt.VersionId);
        Assert.Equal("Conflict", receipt.Phase);
        Assert.False(receipt.IsCurrent);
        Assert.True(receipt.HasConflict);
        Assert.False(File.Exists(candidatePath));

        var reopenedMain = new LocalNoteStore(_mainStore.Root);
        var cleanedNote = await reopenedMain.LoadAsync(note.NoteId);
        Assert.Equal(candidateVersionId, cleanedNote.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, cleanedNote.PayloadState);
        Assert.Equal(material.MaterialId, Assert.Single(cleanedNote.Materials).MaterialId);
        var cleanedVersion = await reopenedMain.LoadVersionAsync(note.NoteId, candidateVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, cleanedVersion.PayloadState);
        Assert.Equal(receipt.ReceiptSha256, cleanedVersion.LastCleanup!.ReceiptSha256);
        var retainedBinding = await reopenedMain.LoadCloudBindingAsync(
            note.NoteId,
            MainServerUrl,
            _mainAccountId);
        Assert.NotNull(retainedBinding);
        Assert.Equal(candidateVersionId, retainedBinding!.LastVersionId);
        Assert.True(retainedBinding.HasConflict);
        Assert.True(File.Exists(NotePath(_mainStore.Root, note.NoteId)));
        Assert.True(File.Exists(VersionPath(_mainStore.Root, note.NoteId, candidateVersionId)));

        LocalNotePayloadCleanupResult? repeated = null;
        await wpf.RunAsync(async () =>
        {
            repeated = await mainWindow!.ReconcileCleanupFromRetryEntryForTestAsync();
        });
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, repeated!.Outcome);
        Assert.Equal(receipt.ReceiptSha256, repeated.Receipt!.ReceiptSha256);

        var candidateFinal = await ReadServerVersionAsync(_mainApi, candidateVersionId);
        var currentFinal = await ReadServerVersionAsync(
            _mainApi,
            secondNoteAfterConflict.CurrentVersionId);
        AssertVersionMatchesBundle(candidateBundle, candidateFinal);
        AssertVersionMatchesBundle(secondBundle!, currentFinal);
        Assert.Equal(
            candidateConflict.Version.InputJson,
            candidateFinal.Version.InputJson);
        Assert.Equal(
            currentConflict.Version.ManifestJson,
            currentFinal.Version.ManifestJson);
        Assert.Equal(
            headChangeNote.CurrentVersionId.ToString("D"),
            candidateFinal.Version.Upload.CurrentVersionId);

        TraceReceipt(
            "conflict",
            new
            {
                noteId = note.NoteId,
                candidateVersionId,
                currentVersionIdAtConflict = secondNoteAfterConflict.CurrentVersionId,
                currentVersionIdAfterPromote = headChangeNote.CurrentVersionId,
                candidateManifestSha256 = Sha256(candidateBundle.ManifestJson),
                currentManifestSha256 = Sha256(secondBundle!.ManifestJson),
                headChangeManifestSha256 = Sha256(headChangeBundle.ManifestJson),
                candidateFiles = candidateConflict.Files,
                currentFiles = currentConflict.Files,
                conflictPhase = conflict.Upload.Phase,
                conflictCleanup = conflictCleanup.Outcome,
                promotedPhase = promoted.Phase,
                cleanupOutcome = cleanup.Outcome,
                cleanupReceiptSha256 = receipt.ReceiptSha256,
                cleanupReceiptAccountScopeHash = receipt.AccountScopeHash,
                cleanupReceiptPhase = receipt.Phase,
                cleanupReceiptIsCurrent = receipt.IsCurrent,
                cleanupReceiptCurrentVersionId = receipt.CurrentVersionId,
                localPayloadDeleted = !File.Exists(candidatePath),
                localIndexRetained = true,
                restoredCandidateSha256 = candidateRestoreMaterial.ContentSha256,
                restoredCurrentSha256 = currentRestoreMaterial.ContentSha256,
            });
    }

    [Fact]
    public async Task ConflictChoiceButtonsLoadServerContentAndKeepTheLatestDeviceEdit()
    {
        const string serverTitle = "Q07 真实冲突：采用服务器当前内容";
        const string serverLocalBody = "Q07 服务器选边：本机原先保存的正文。";
        const string serverCurrentBody = "Q07 服务器选边：另一客户端已保存的当前正文。";
        var serverScenario = await CreateConflictInteractionScenarioAsync(
            serverTitle,
            serverLocalBody,
            serverCurrentBody);

        await wpf.RunAsync(async () =>
        {
            Assert.True(serverScenario.Window.ConflictChoiceVisibleForTest);
            await serverScenario.Window.ClickConflictChoiceForTestAsync(
                keepDeviceChanges: false);
            Assert.Contains(
                serverCurrentBody,
                BodyEditor(serverScenario.Window).Text,
                StringComparison.Ordinal);
            Assert.Equal(
                "已采用服务器当前内容。此设备的改动仍保留在云端。",
                serverScenario.Window.CloudStatusForTest);
        });

        var loadedServerCopy = serverScenario.Window.CurrentNoteForTest
            ?? throw new XunitException("采用服务器内容后没有加载本机副本。");
        Assert.Contains(serverCurrentBody, loadedServerCopy.Markdown, StringComparison.Ordinal);
        await wpf.RunAsync(() =>
        {
            CloseWindow(serverScenario.Window);
            return Task.CompletedTask;
        });

        const string deviceTitle = "Q07 真实冲突：保留设备最新改动";
        const string deviceInitialBody = "Q07 设备选边：冲突前的本机正文。";
        const string deviceRemoteBody = "Q07 设备选边：另一客户端的服务器当前正文。";
        const string latestDeviceBody = "Q07 设备选边：冲突后再次编辑的最新正文。";
        var deviceScenario = await CreateConflictInteractionScenarioAsync(
            deviceTitle,
            deviceInitialBody,
            deviceRemoteBody,
            failLocalPayloadCleanup: true);

        Guid keptVersionId = Guid.Empty;
        try
        {
            await wpf.RunAsync(async () =>
            {
                Assert.True(deviceScenario.Window.ConflictChoiceVisibleForTest);
                BodyEditor(deviceScenario.Window).Text = latestDeviceBody;
                await deviceScenario.Window.ClickConflictChoiceForTestAsync(
                    keepDeviceChanges: true);

                var keptNote = deviceScenario.Window.CurrentNoteForTest
                    ?? throw new XunitException("保留设备改动后没有当前本机笔记。");
                keptVersionId = keptNote.CurrentVersionId;
                Assert.NotEqual(deviceScenario.LocalConflictVersionId, keptVersionId);
                Assert.Equal(
                    "已保留此设备的改动。本机原件仍保留或未全部清理，请稍后重试清理。",
                    deviceScenario.Window.CloudStatusForTest);
            });

            var keptVersion = await ReadServerVersionAsync(_mainApi, keptVersionId);
            Assert.Equal(keptVersionId.ToString("D"), keptVersion.Version.Upload.VersionId);
            Assert.Equal(keptVersionId.ToString("D"), keptVersion.Version.Upload.CurrentVersionId);
            Assert.True(keptVersion.Version.Upload.IsCurrent);
            Assert.False(keptVersion.Version.Upload.HasConflict);
            using var input = JsonDocument.Parse(keptVersion.Version.InputJson);
            var blocks = input.RootElement.GetProperty("note").GetProperty("blocks");
            Assert.Contains(
                blocks.EnumerateArray(),
                block => string.Equals(
                    block.GetProperty("text").GetString(),
                    latestDeviceBody,
                    StringComparison.Ordinal));
        }
        finally
        {
            _mainStore.MaterialDeleteFaultForTest = null;
        }
    }

    [Fact]
    public async Task ReceiptEntriesSaveTheTypedDraftAndFreezeEditingUntilTheyFinish()
    {
        const string uploadTitle = "Q07 上传在途编辑";
        const string typedUploadTitle = "Q07 上传在途编辑：已输入标题";
        const string typedUploadBody = "Q07 上传在途编辑：回执在途前已输入、尚未保存的正文。";
        const string unlockedTitle = "Q07 上传失败解锁：已保存标题";
        const string unlockedBody = "Q07 上传失败解锁：解锁后输入并保存的正文。";

        var (uploadNote, uploadMaterial) = await CreateMaterialNoteAsync(
            _mainStore,
            uploadTitle,
            "Q07 上传在途编辑：初始正文。");
        var uploadVersionId = uploadNote.CurrentVersionId;
        var uploadMaterialPath = Path.Combine(
            _mainStore.Root,
            uploadMaterial.RelativePath);
        var uploadBytes = await File.ReadAllBytesAsync(uploadMaterialPath);

        var uploadGate = _gate.Arm();
        CloudNoteMaterialSyncResult? uploaded = null;
        NativeNotesWindow? uploadWindow = null;
        try
        {
            await wpf.RunAsync(async () =>
            {
                uploadWindow = await OpenWindowAsync(uploadNote.NoteId);
                var titleBox = Assert.IsType<TextBox>(
                    uploadWindow.FindName("TitleBox"));
                var body = BodyEditor(uploadWindow);
                titleBox.Text = typedUploadTitle;
                body.Text = typedUploadBody;

                var uploadTask = uploadWindow.UploadCurrentVersionForTestAsync();
                await uploadGate.WaitReachedAsync(TimeSpan.FromMinutes(3));

                var duringReceiptStore = new LocalNoteStore(_mainStore.Root);
                var savedDraft = await duringReceiptStore.LoadAsync(uploadNote.NoteId);
                Assert.NotEqual(uploadVersionId, savedDraft.CurrentVersionId);
                Assert.Equal(typedUploadTitle, savedDraft.Title);
                Assert.Contains(typedUploadBody, savedDraft.Markdown, StringComparison.Ordinal);
                Assert.True(File.Exists(uploadMaterialPath));
                Assert.False(titleBox.IsEnabled);
                Assert.False(body.IsEnabled);
                Assert.True(body.IsReadOnly);
                Assert.False(
                    Assert.IsType<Button>(uploadWindow.FindName("FinishButton")).IsEnabled);

                uploadGate.Release();
                uploaded = await uploadTask;

                Assert.True(titleBox.IsEnabled);
                Assert.False(body.IsReadOnly);
                Assert.Equal(typedUploadBody, body.Text);
            });
        }
        finally
        {
            uploadGate.Release();
            _gate.Disarm(uploadGate);
            if (uploadWindow is not null)
            {
                await wpf.RunAsync(() =>
                {
                    CloseWindow(uploadWindow);
                    return Task.CompletedTask;
                });
            }
        }

        var uploadResult = uploaded
            ?? throw new XunitException("在途编辑上传没有返回固定版本回执。");
        Assert.Equal("Uploaded", uploadResult.Upload.Phase);
        var uploadCleanup = uploadResult.Cleanup
            ?? throw new XunitException("在途编辑上传没有返回本机清理结果。");
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, uploadCleanup.Outcome);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.SharedReference,
            Assert.Single(uploadCleanup.Materials).Outcome);
        Assert.True(File.Exists(uploadMaterialPath));
        Assert.Equal(uploadBytes, await File.ReadAllBytesAsync(uploadMaterialPath));

        var afterUploadStore = new LocalNoteStore(_mainStore.Root);
        var uploadedNote = await afterUploadStore.LoadAsync(uploadNote.NoteId);
        var uploadedVersionId = uploadedNote.CurrentVersionId;
        Assert.Equal(
            uploadResult.Upload.VersionId,
            uploadedVersionId.ToString("D"));
        Assert.NotEqual(uploadVersionId, uploadedVersionId);
        Assert.Equal(typedUploadTitle, uploadedNote.Title);
        Assert.Contains(typedUploadBody, uploadedNote.Markdown, StringComparison.Ordinal);
        Assert.Equal(LocalNotePayloadState.Retained, uploadedNote.PayloadState);
        var uploadedVersion = await afterUploadStore.LoadVersionAsync(
            uploadNote.NoteId,
            uploadedVersionId);
        Assert.Equal(LocalNotePayloadState.Retained, uploadedVersion.PayloadState);
        Assert.Equal(
            uploadMaterial.MaterialId,
            Assert.Single(uploadedVersion.Materials).MaterialId);
        var oldVersion = await afterUploadStore.LoadVersionAsync(
            uploadNote.NoteId,
            uploadVersionId);
        Assert.Equal(LocalNotePayloadState.Present, oldVersion.PayloadState);
        var oldMaterialFiles = await afterUploadStore.ResolveVersionMaterialsAsync(
            uploadNote.NoteId,
            uploadVersionId);
        Assert.Equal(
            uploadBytes,
            await File.ReadAllBytesAsync(Assert.Single(oldMaterialFiles).AbsolutePath));
        var draftMaterialFiles = await afterUploadStore.ResolveVersionMaterialsAsync(
            uploadNote.NoteId,
            uploadedVersionId);
        Assert.Equal(
            uploadBytes,
            await File.ReadAllBytesAsync(Assert.Single(draftMaterialFiles).AbsolutePath));

        const string failedTitle = "Q07 上传失败解锁";
        var (failedNote, failedMaterial) = await CreateMaterialNoteAsync(
            _mainStore,
            failedTitle,
            "Q07 上传失败解锁：初始正文。",
            [.. OnePixelPng, 0x02]);
        var failedMaterialPath = Path.Combine(
            _mainStore.Root,
            failedMaterial.RelativePath);
        var failedBytes = await File.ReadAllBytesAsync(failedMaterialPath);
        var failureGate = _gate.Arm(failWith: HttpStatusCode.InternalServerError);
        NativeNotesWindow? failedWindow = null;
        try
        {
            await wpf.RunAsync(async () =>
            {
                failedWindow = await OpenWindowAsync(failedNote.NoteId);
                var titleBox = Assert.IsType<TextBox>(failedWindow.FindName("TitleBox"));
                var body = BodyEditor(failedWindow);
                titleBox.Text = "Q07 上传失败解锁：回执前标题";
                body.Text = "Q07 上传失败解锁：回执前正文";

                var uploadTask = failedWindow.UploadCurrentVersionForTestAsync();
                await failureGate.WaitReachedAsync(TimeSpan.FromMinutes(3));
                Assert.False(titleBox.IsEnabled);
                Assert.False(body.IsEnabled);

                failureGate.Release();
                await Assert.ThrowsAnyAsync<Exception>(() => uploadTask);

                Assert.True(titleBox.IsEnabled);
                Assert.False(body.IsReadOnly);
                titleBox.Text = unlockedTitle;
                body.Text = unlockedBody;
                Assert.True(await failedWindow.SavePendingForTestAsync());
            });
        }
        finally
        {
            failureGate.Release();
            _gate.Disarm(failureGate);
            if (failedWindow is not null)
            {
                await wpf.RunAsync(() =>
                {
                    CloseWindow(failedWindow);
                    return Task.CompletedTask;
                });
            }
        }

        Assert.True(File.Exists(failedMaterialPath));
        Assert.Equal(failedBytes, await File.ReadAllBytesAsync(failedMaterialPath));
        var afterFailureStore = new LocalNoteStore(_mainStore.Root);
        var savedAfterUnlock = await afterFailureStore.LoadAsync(failedNote.NoteId);
        Assert.Equal(unlockedTitle, savedAfterUnlock.Title);
        Assert.Contains(unlockedBody, savedAfterUnlock.Markdown, StringComparison.Ordinal);
        Assert.Equal(LocalNotePayloadState.Present, savedAfterUnlock.PayloadState);
        var savedMaterial = await afterFailureStore.ResolveMaterialFileAsync(
            failedNote.NoteId,
            failedMaterial.MaterialId);
        Assert.Equal(failedBytes, await File.ReadAllBytesAsync(savedMaterial.AbsolutePath));

        TraceReceipt(
            "upload-in-flight-edit",
            new
            {
                noteId = uploadNote.NoteId,
                originalVersionId = uploadVersionId,
                uploadedVersionId,
                typedTitle = typedUploadTitle,
                payloadRetained = File.Exists(uploadMaterialPath),
                payloadSha256 = Sha256(uploadBytes),
                cleanupOutcome = uploadCleanup.Outcome,
                cleanupMaterialOutcome = Assert.Single(uploadCleanup.Materials).Outcome,
                failedNoteId = failedNote.NoteId,
                failedTitle = unlockedTitle,
                failedPayloadRetained = File.Exists(failedMaterialPath),
                failedMaterialSha256 = Sha256(failedBytes),
            });
    }

    [Fact]
    public async Task ReconcileReceiptSavesTheTypedDraftAndKeepsMaterialsItStillReferences()
    {
        const string reconcileTitle = "Q07 重试清理在途编辑";
        const string reconcileTypedTitle = "Q07 重试清理在途编辑：已输入标题";
        const string reconcileTypedBody = "Q07 重试清理在途编辑：清理核对前已输入、尚未保存的正文。";
        var (reconcileNote, reconcileMaterial) = await CreateMaterialNoteAsync(
            _mainStore,
            reconcileTitle,
            "Q07 重试清理在途编辑：初始正文。",
            [.. OnePixelPng, 0x03]);
        var reconcileVersionId = reconcileNote.CurrentVersionId;
        var reconcileMaterialPath = Path.Combine(
            _mainStore.Root,
            reconcileMaterial.RelativePath);
        var reconcileBytes = await File.ReadAllBytesAsync(reconcileMaterialPath);

        var cloud = new CloudNoteMaterialService(_mainApi, _mainAuth, _mainStore);
        var uploadGate = _gate.Arm();
        CloudNoteMaterialSyncResult? retainedUploadResult = null;
        try
        {
            var uploadTask = cloud.UploadVersionAsync(
                reconcileNote.NoteId,
                reconcileVersionId,
                userConfirmedStorage: true);
            await uploadGate.WaitReachedAsync(TimeSpan.FromMinutes(3));
            using (new FileStream(
                       reconcileMaterialPath,
                       FileMode.Open,
                       FileAccess.ReadWrite,
                       FileShare.None))
            {
                uploadGate.Release();
                retainedUploadResult = await uploadTask;
            }
        }
        finally
        {
            uploadGate.Release();
            _gate.Disarm(uploadGate);
        }

        var retainedUpload = retainedUploadResult
            ?? throw new XunitException("独占文件上传没有返回固定版本回执。");
        Assert.Equal("Uploaded", retainedUpload.Upload.Phase);
        Assert.Equal(
            LocalNotePayloadCleanupOutcome.Retained,
            retainedUpload.Cleanup?.Outcome);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.InUseOrPermission,
            Assert.Single(retainedUpload.Cleanup!.Materials).Outcome);
        Assert.True(File.Exists(reconcileMaterialPath));

        using var openLock = new FileStream(
            reconcileMaterialPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);
        NativeNotesWindow? reconcileWindow = null;
        LocalNotePayloadCleanupResult? reconciled = null;
        try
        {
            await wpf.RunAsync(async () =>
            {
                reconcileWindow = await OpenWindowAsync(reconcileNote.NoteId);
                openLock.Dispose();
                var titleBox = Assert.IsType<TextBox>(
                    reconcileWindow.FindName("TitleBox"));
                var body = BodyEditor(reconcileWindow);
                titleBox.Text = reconcileTypedTitle;
                body.Text = reconcileTypedBody;

                var reconcileGate = _gate.Arm(
                    request => IsExactVersionRead(request, reconcileVersionId));
                try
                {
                    var reconcileTask =
                        reconcileWindow.ReconcileCleanupFromRetryEntryForTestAsync();
                    await reconcileGate.WaitReachedAsync(TimeSpan.FromMinutes(3));

                    var duringReceiptStore = new LocalNoteStore(_mainStore.Root);
                    var savedDraft = await duringReceiptStore.LoadAsync(reconcileNote.NoteId);
                    Assert.NotEqual(reconcileVersionId, savedDraft.CurrentVersionId);
                    Assert.Equal(reconcileTypedTitle, savedDraft.Title);
                    Assert.Contains(
                        reconcileTypedBody,
                        savedDraft.Markdown,
                        StringComparison.Ordinal);
                    Assert.True(File.Exists(reconcileMaterialPath));
                    Assert.False(titleBox.IsEnabled);
                    Assert.False(body.IsEnabled);
                    Assert.True(body.IsReadOnly);

                    reconcileGate.Release();
                    reconciled = await reconcileTask;

                    Assert.True(titleBox.IsEnabled);
                    Assert.False(body.IsReadOnly);
                }
                finally
                {
                    reconcileGate.Release();
                    _gate.Disarm(reconcileGate);
                }
            });
        }
        finally
        {
            openLock.Dispose();
            if (reconcileWindow is not null)
            {
                await wpf.RunAsync(() =>
                {
                    CloseWindow(reconcileWindow);
                    return Task.CompletedTask;
                });
            }
        }

        var finalizedReconcile = reconciled
            ?? throw new XunitException("「核对并重试清理」入口没有返回结果。");
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, finalizedReconcile.Outcome);
        Assert.Contains("草稿", finalizedReconcile.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(reconcileMaterialPath));
        Assert.Equal(reconcileBytes, await File.ReadAllBytesAsync(reconcileMaterialPath));

        var afterReconcileStore = new LocalNoteStore(_mainStore.Root);
        var reconciledNote = await afterReconcileStore.LoadAsync(reconcileNote.NoteId);
        Assert.Equal(reconcileTypedTitle, reconciledNote.Title);
        Assert.Contains(
            reconcileTypedBody,
            reconciledNote.Markdown,
            StringComparison.Ordinal);
        Assert.NotEqual(reconcileVersionId, reconciledNote.CurrentVersionId);
        var reconciledMaterial = await afterReconcileStore.ResolveMaterialFileAsync(
            reconcileNote.NoteId,
            reconcileMaterial.MaterialId);
        Assert.Equal(
            reconcileBytes,
            await File.ReadAllBytesAsync(reconciledMaterial.AbsolutePath));

        var reopenedStore = new LocalNoteStore(_mainStore.Root);
        var reopenedProvider = BuildServices(reopenedStore, _mainApi, _mainAuth);
        try
        {
            await wpf.RunAsync(async () =>
            {
                SwapServices(reopenedProvider);
                try
                {
                    var reopenedWindow = await OpenWindowAsync(reconcileNote.NoteId);
                    try
                    {
                        Assert.Equal(
                            reconcileTypedTitle,
                            Assert.IsType<TextBox>(
                                reopenedWindow.FindName("TitleBox")).Text);
                        Assert.Contains(
                            reconcileTypedBody,
                            BodyEditor(reopenedWindow).Text,
                            StringComparison.Ordinal);
                        var materials = Assert.IsType<ListBox>(
                            reopenedWindow.FindName("MaterialsList"));
                        Assert.Contains(
                            materials.Items.Cast<LocalNoteMaterial>(),
                            item => item.MaterialId == reconcileMaterial.MaterialId);
                    }
                    finally
                    {
                        CloseWindow(reopenedWindow);
                    }
                }
                finally
                {
                    SwapServices(_mainServices);
                }
            });
        }
        finally
        {
            await reopenedProvider.DisposeAsync();
        }

        TraceReceipt(
            "reconcile-in-flight-edit",
            new
            {
                reconcileNoteId = reconcileNote.NoteId,
                reconcileCandidateVersionId = reconcileVersionId,
                reconcileDraftVersionId = reconciledNote.CurrentVersionId,
                reconcileTypedTitle,
                reconcileCleanup = finalizedReconcile.Outcome,
                reconcilePayloadRetained = File.Exists(reconcileMaterialPath),
                reconcileMaterialSha256 = Sha256(reconcileBytes),
            });
    }

    [Fact]
    public async Task AutomaticReconcileSavesTheTypedDraftBeforeReadingTheExactReceipt()
    {
        const string title = "Q07 自动核对在途编辑";
        const string typedTitle = "Q07 自动核对在途编辑：已输入标题";
        const string typedBody = "Q07 自动核对在途编辑：刷新前已输入、尚未保存的正文。";
        const string otherTitle = "Q07 自动核对切换目标";

        var (note, material) = await CreateMaterialNoteAsync(
            _mainStore,
            title,
            "Q07 自动核对在途编辑：初始正文。",
            [.. OnePixelPng, 0x04]);
        var versionId = note.CurrentVersionId;
        var materialPath = Path.Combine(_mainStore.Root, material.RelativePath);
        var materialBytes = await File.ReadAllBytesAsync(materialPath);
        var otherNote = await _mainStore.CreateAsync(otherTitle);

        var cloud = new CloudNoteMaterialService(_mainApi, _mainAuth, _mainStore);
        var uploadGate = _gate.Arm();
        CloudNoteMaterialSyncResult? retainedUpload = null;
        try
        {
            var uploadTask = cloud.UploadVersionAsync(
                note.NoteId,
                versionId,
                userConfirmedStorage: true);
            await uploadGate.WaitReachedAsync(TimeSpan.FromMinutes(3));
            using (new FileStream(
                       materialPath,
                       FileMode.Open,
                       FileAccess.ReadWrite,
                       FileShare.None))
            {
                uploadGate.Release();
                retainedUpload = await uploadTask;
            }
        }
        finally
        {
            uploadGate.Release();
            _gate.Disarm(uploadGate);
        }

        var blocked = retainedUpload
            ?? throw new XunitException("独占文件上传没有返回固定版本回执。");
        Assert.Equal("Uploaded", blocked.Upload.Phase);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.InUseOrPermission,
            Assert.Single(blocked.Cleanup!.Materials).Outcome);
        Assert.True(File.Exists(materialPath));

        var openLock = new FileStream(
            materialPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);
        NativeNotesWindow? window = null;
        Guid draftVersionId = Guid.Empty;
        try
        {
            await wpf.RunAsync(async () =>
            {
                window = await OpenWindowAsync(note.NoteId);
                openLock.Dispose();

                var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
                var body = BodyEditor(window);
                titleBox.Text = typedTitle;
                body.Text = typedBody;

                var receiptGate = _gate.Arm(
                    request => IsExactVersionRead(request, versionId));
                try
                {
                    var refreshTask = window.RefreshCloudForTestAsync();
                    await receiptGate.WaitReachedAsync(TimeSpan.FromMinutes(3));

                    var duringReceiptStore = new LocalNoteStore(_mainStore.Root);
                    var savedDraft = await duringReceiptStore.LoadAsync(note.NoteId);
                    draftVersionId = savedDraft.CurrentVersionId;
                    Assert.NotEqual(versionId, draftVersionId);
                    Assert.Equal(typedTitle, savedDraft.Title);
                    Assert.Contains(
                        typedBody,
                        savedDraft.Markdown,
                        StringComparison.Ordinal);
                    Assert.True(File.Exists(materialPath));
                    Assert.False(titleBox.IsEnabled);
                    Assert.False(body.IsEnabled);
                    Assert.True(body.IsReadOnly);

                    var notesList = Assert.IsType<ListBox>(
                        window.FindName("NotesList"));
                    notesList.SelectedItem = notesList.Items
                        .OfType<NativeNoteListRow>()
                        .Single(item => item.Note.NoteId == otherNote.NoteId);

                    receiptGate.Release();
                    await refreshTask;

                    Assert.True(titleBox.IsEnabled);
                    Assert.False(body.IsReadOnly);
                    Assert.True(
                        await WaitUntilAsync(
                            () => window.CurrentNoteIdForTest == otherNote.NoteId,
                            TimeSpan.FromSeconds(30)),
                        "选择另一篇笔记后，窗口没有完成串行保存与切换。");
                    Assert.Equal(
                        otherTitle,
                        Assert.IsType<TextBox>(
                            window.FindName("TitleBox")).Text);
                }
                finally
                {
                    receiptGate.Release();
                    _gate.Disarm(receiptGate);
                }
            });
        }
        finally
        {
            openLock.Dispose();
            if (window is not null)
            {
                await wpf.RunAsync(() =>
                {
                    CloseWindow(window);
                    return Task.CompletedTask;
                });
            }
        }

        Assert.NotEqual(Guid.Empty, draftVersionId);
        var afterRefreshStore = new LocalNoteStore(_mainStore.Root);
        var draftNote = await afterRefreshStore.LoadAsync(note.NoteId);
        Assert.Equal(draftVersionId, draftNote.CurrentVersionId);
        Assert.Equal(typedTitle, draftNote.Title);
        Assert.Contains(typedBody, draftNote.Markdown, StringComparison.Ordinal);
        var retainedVersion = await afterRefreshStore.LoadVersionAsync(
            note.NoteId,
            versionId);
        Assert.Equal(LocalNotePayloadState.Retained, retainedVersion.PayloadState);
        var retainedReceipt = retainedVersion.LastCleanup
            ?? throw new XunitException("自动核对没有为固定版本持久化保留回执。");
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.LocalDraftChanged,
            Assert.Single(retainedReceipt.Materials).Outcome);
        Assert.True(File.Exists(materialPath));
        Assert.Equal(materialBytes, await File.ReadAllBytesAsync(materialPath));
        var draftFiles = await afterRefreshStore.ResolveVersionMaterialsAsync(
            note.NoteId,
            draftVersionId);
        Assert.Equal(
            materialBytes,
            await File.ReadAllBytesAsync(Assert.Single(draftFiles).AbsolutePath));

        TraceReceipt(
            "auto-reconcile-in-flight-edit",
            new
            {
                noteId = note.NoteId,
                fixedVersionId = versionId,
                draftVersionId,
                typedTitle,
                cleanupOutcome = LocalNotePayloadCleanupOutcome.Retained,
                cleanupMaterialOutcome =
                    LocalNoteCleanupMaterialOutcome.LocalDraftChanged,
                payloadRetained = File.Exists(materialPath),
                materialSha256 = Sha256(materialBytes),
                selectionSwitched = true,
            });
    }

    [Fact]
    public async Task AutomaticOpenReconcileFreezesTheReceiptAndKeepsMaterialsAcrossSelectionChange()
    {
        const string title = "Q07 开窗自动核对";
        const string bodyText = "Q07 开窗自动核对：窗口打开时固定版本仍需可读。";
        const string otherTitle = "Q07 开窗自动核对切换目标";

        var (note, material) = await CreateMaterialNoteAsync(
            _mainStore,
            title,
            bodyText,
            [.. OnePixelPng, 0x05]);
        var versionId = note.CurrentVersionId;
        var materialPath = Path.Combine(_mainStore.Root, material.RelativePath);
        var materialBytes = await File.ReadAllBytesAsync(materialPath);
        var otherNote = await _mainStore.CreateAsync(otherTitle);

        var cloud = new CloudNoteMaterialService(_mainApi, _mainAuth, _mainStore);
        var uploadGate = _gate.Arm();
        CloudNoteMaterialSyncResult? retainedUpload = null;
        try
        {
            var uploadTask = cloud.UploadVersionAsync(
                note.NoteId,
                versionId,
                userConfirmedStorage: true);
            await uploadGate.WaitReachedAsync(TimeSpan.FromMinutes(3));
            using (new FileStream(
                       materialPath,
                       FileMode.Open,
                       FileAccess.ReadWrite,
                       FileShare.None))
            {
                uploadGate.Release();
                retainedUpload = await uploadTask;
            }
        }
        finally
        {
            uploadGate.Release();
            _gate.Disarm(uploadGate);
        }

        var blocked = retainedUpload
            ?? throw new XunitException("独占文件上传没有返回固定版本回执。");
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.InUseOrPermission,
            Assert.Single(blocked.Cleanup!.Materials).Outcome);

        var openLock = new FileStream(
            materialPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);
        NativeNotesWindow? window = null;
        try
        {
            await wpf.RunAsync(async () =>
            {
                var receiptGate = _gate.Arm(
                    request => IsExactVersionRead(request, versionId));
                try
                {
                    var (openingWindow, openTask) =
                        await BeginOpenWindowAsync(note.NoteId);
                    window = openingWindow;
                    await receiptGate.WaitReachedAsync(TimeSpan.FromMinutes(3));

                    var titleBox = Assert.IsType<TextBox>(
                        openingWindow.FindName("TitleBox"));
                    var body = BodyEditor(openingWindow);
                    Assert.Equal(title, titleBox.Text);
                    Assert.Contains(bodyText, body.Text, StringComparison.Ordinal);
                    Assert.False(titleBox.IsEnabled);
                    Assert.False(body.IsEnabled);
                    Assert.True(body.IsReadOnly);

                    var notesList = Assert.IsType<ListBox>(
                        openingWindow.FindName("NotesList"));
                    notesList.SelectedItem = notesList.Items
                        .OfType<NativeNoteListRow>()
                        .Single(item => item.Note.NoteId == otherNote.NoteId);

                    receiptGate.Release();
                    Assert.True(await openTask);
                    Assert.True(
                        await WaitUntilAsync(
                            () => openingWindow.CurrentNoteIdForTest
                                == otherNote.NoteId,
                            TimeSpan.FromSeconds(30)),
                        "自动核对在途时切换笔记，没有完成串行保存与切换。");
                    Assert.Equal(
                        otherTitle,
                        Assert.IsType<TextBox>(
                            openingWindow.FindName("TitleBox")).Text);
                }
                finally
                {
                    receiptGate.Release();
                    _gate.Disarm(receiptGate);
                }
            });
        }
        finally
        {
            openLock.Dispose();
            if (window is not null)
            {
                await wpf.RunAsync(() =>
                {
                    CloseWindow(window);
                    return Task.CompletedTask;
                });
            }
        }

        var reopened = new LocalNoteStore(_mainStore.Root);
        var unchanged = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(versionId, unchanged.CurrentVersionId);
        Assert.Equal(title, unchanged.Title);
        Assert.Contains(bodyText, unchanged.Markdown, StringComparison.Ordinal);
        Assert.True(File.Exists(materialPath));
        Assert.Equal(materialBytes, await File.ReadAllBytesAsync(materialPath));
        var materials = await reopened.ResolveVersionMaterialsAsync(
            note.NoteId,
            versionId);
        Assert.Equal(
            materialBytes,
            await File.ReadAllBytesAsync(Assert.Single(materials).AbsolutePath));

        TraceReceipt(
            "auto-open-reconcile-in-flight",
            new
            {
                noteId = note.NoteId,
                versionId,
                frozenDuringReceipt = true,
                selectionSwitched = true,
                payloadRetained = File.Exists(materialPath),
                materialSha256 = Sha256(materialBytes),
            });
    }

    private static async Task<bool> WaitUntilAsync(
        Func<bool> predicate,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return predicate();
    }

    private static bool IsExactVersionRead(HttpRequestMessage request, Guid versionId)
        => request.Method == HttpMethod.Get
           && string.Equals(
               request.RequestUri?.AbsolutePath,
               $"/api/v1/native-notes/versions/{versionId:D}",
               StringComparison.OrdinalIgnoreCase);

    private async Task AssertExclusiveFileRetryAsync()
    {
        const string title = "Q07 Uploaded 独占文件保护";
        var (note, material) = await CreateMaterialNoteAsync(
            _mainStore,
            title,
            "Q07 独占文件：清理失败后必须保留并允许重试。",
            ExclusivePhotoBytes);
        var versionId = note.CurrentVersionId;
        var materialPath = Path.Combine(_mainStore.Root, material.RelativePath);
        var gateSession = _gate.Arm();
        NativeNotesWindow? window = null;
        CloudNoteMaterialSyncResult? blocked = null;
        LocalNotePayloadCleanupResult? retried = null;
        byte[]? retainedBytes = null;
        try
        {
            await wpf.RunAsync(async () =>
            {
                window = await OpenWindowAsync(note.NoteId);
                var uploadTask = window.UploadCurrentVersionForTestAsync();
                await gateSession.WaitReachedAsync(TimeSpan.FromMinutes(3));
                using (new FileStream(
                           materialPath,
                           FileMode.Open,
                           FileAccess.ReadWrite,
                           FileShare.None))
                {
                    gateSession.Release();
                    blocked = await uploadTask;
                }

                Assert.True(File.Exists(materialPath));
                retainedBytes = await File.ReadAllBytesAsync(materialPath);
                retried = await window.ReconcileCleanupFromRetryEntryForTestAsync();
            });
        }
        finally
        {
            gateSession.Release();
            _gate.Disarm(gateSession);
            if (window is not null)
            {
                await wpf.RunAsync(() =>
                {
                    CloseWindow(window);
                    return Task.CompletedTask;
                });
            }
        }

        Assert.NotNull(blocked);
        Assert.Equal("Uploaded", blocked!.Upload.Phase);
        var blockedCleanup = blocked.Cleanup
            ?? throw new XunitException("独占文件上传没有返回清理结果。");
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, blockedCleanup.Outcome);
        var blockedMaterial = Assert.Single(blockedCleanup.Materials);
        Assert.Equal(LocalNoteCleanupMaterialOutcome.InUseOrPermission, blockedMaterial.Outcome);
        Assert.NotNull(retainedBytes);
        Assert.Equal(material.ContentSha256, Sha256(retainedBytes!));

        Assert.NotNull(retried);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, retried!.Outcome);
        Assert.False(File.Exists(materialPath));
        var reopened = new LocalNoteStore(_mainStore.Root);
        var cleaned = await reopened.LoadVersionAsync(note.NoteId, versionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, cleaned.PayloadState);
        Assert.NotNull(cleaned.LastCleanup);

        TraceReceipt(
            "exclusive-file",
            new
            {
                noteId = note.NoteId,
                versionId,
                blockedOutcome = blockedCleanup.Outcome,
                blockedMaterial = blockedMaterial.Outcome,
                blockedReleasedBytes = blockedCleanup.ReleasedBytes,
                retriedOutcome = retried.Outcome,
                retriedReleasedBytes = retried.ReleasedBytes,
                fileDeletedAfterUnlock = !File.Exists(materialPath),
                indexRetained = true,
            });
    }

    private async Task<NativeNotesWindow> OpenWindowAsync(
        Guid noteId,
        bool autoConfirmConflictChoice = false)
    {
        var (window, openTask) = await BeginOpenWindowAsync(
            noteId,
            autoConfirmConflictChoice);
        Assert.True(
            await openTask,
            $"真实笔记窗口无法打开本机笔记 {noteId:D}。");
        return window;
    }

    private async Task<(NativeNotesWindow Window, Task<bool> OpenTask)>
        BeginOpenWindowAsync(Guid noteId, bool autoConfirmConflictChoice = false)
    {
        var window = autoConfirmConflictChoice
            ? new NativeNotesWindow(static (_, _, _) => true)
            : new NativeNotesWindow();
        _windows.Add(window);
        window.Show();
        await window.Dispatcher.InvokeAsync(
            () => { },
            DispatcherPriority.ApplicationIdle);
        Assert.True(window.IsLoaded, "真实笔记窗口没有加载完成。");
        return (window, window.OpenNoteForTestAsync(noteId));
    }

    private async Task<ConflictInteractionScenario> CreateConflictInteractionScenarioAsync(
        string title,
        string localBody,
        string serverBody,
        bool failLocalPayloadCleanup = false)
    {
        LocalNoteDocument note;
        if (failLocalPayloadCleanup)
        {
            (note, _) = await CreateMaterialNoteAsync(_mainStore, title, localBody);
            _mainStore.MaterialDeleteFaultForTest = _ =>
                throw new IOException("Q07 injected local payload cleanup failure.");
        }
        else
        {
            note = await _mainStore.CreateAsync(title);
            note = await _mainStore.SaveAsync(note.NoteId, title, localBody);
        }

        var secondRoot = Path.Combine(_root, "conflict-choice-" + Guid.NewGuid().ToString("N"));
        CopyDirectory(_mainStore.Root, secondRoot);
        var secondApi = new ApiClient();
        secondApi.SetBaseUrl(_isolated.ApiBaseUrl);
        var secondAuth = new AuthService(
            secondApi,
            Path.Combine(_root, "conflict-choice-token-" + Guid.NewGuid().ToString("N") + ".json"));
        secondAuth.ServerUrl = _isolated.ApiBaseUrl;
        Assert.True(
            await secondAuth.LoginAsync(_isolated.AdminUsername, _isolated.AdminPassword),
            "冲突选边的第二客户端会话无法登录隔离 API。");
        Assert.Equal(_mainAccountId, CanonicalAccountId(secondAuth));

        var secondStore = new LocalNoteStore(secondRoot);
        await secondStore.EnsureInitializedAsync();
        var secondCloud = new CloudNoteMaterialService(secondApi, secondAuth, secondStore);

        var gateSession = _gate.Arm();
        NativeNotesWindow? window = null;
        CloudNoteMaterialSyncResult? conflicted = null;
        LocalNoteDocument? serverNote = null;
        NoteMaterialUploadDto? serverUpload = null;
        try
        {
            await wpf.RunAsync(async () =>
            {
                window = await OpenWindowAsync(note.NoteId, autoConfirmConflictChoice: true);
                var localUploadTask = window.UploadCurrentVersionForTestAsync();
                await gateSession.WaitReachedAsync(TimeSpan.FromMinutes(3));

                var secondCopy = await secondStore.LoadAsync(note.NoteId);
                serverNote = await secondStore.SaveAsync(note.NoteId, secondCopy.Title, serverBody);
                var serverBundle = await new ServerNoteMaterialBundleBuilder(secondStore)
                    .BuildAsync(note.NoteId, serverNote.CurrentVersionId);
                serverUpload = await UploadDirectAsync(secondApi, serverBundle);
                Assert.Equal("Uploaded", serverUpload.Phase);
                Assert.True(serverUpload.IsCurrent);
                Assert.False(serverUpload.HasConflict);

                gateSession.Release();
                conflicted = await localUploadTask;
                Assert.True(window.ConflictChoiceVisibleForTest);
            });
        }
        finally
        {
            gateSession.Release();
            _gate.Disarm(gateSession);
        }

        var conflict = conflicted
            ?? throw new XunitException("第二客户端没有形成真实云端冲突。");
        Assert.Equal("Conflict", conflict.Upload.Phase);
        Assert.True(conflict.Upload.HasConflict);
        Assert.False(conflict.Upload.IsCurrent);
        Assert.Equal(note.CurrentVersionId.ToString("D"), conflict.Upload.VersionId);
        Assert.Equal(
            serverNote!.CurrentVersionId.ToString("D"),
            conflict.Upload.CurrentVersionId);
        Assert.Equal(
            serverNote.CurrentVersionId.ToString("D"),
            serverUpload!.VersionId);

        return new ConflictInteractionScenario(
            note.CurrentVersionId,
            window ?? throw new XunitException("冲突窗口没有保留到选边测试。"));
    }

    private ServiceProvider BuildServices(
        LocalNoteStore store,
        ApiClient api,
        AuthService auth)
    {
        var recording = new WindowsRecordingService(
            store,
            new NoopCaptureFactory(),
            Path.Combine(_root, "recordings", Guid.NewGuid().ToString("N")));
        var cloud = new CloudNoteMaterialService(api, auth, store);
        var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    private async Task<(LocalNoteDocument Note, LocalNoteMaterial Material)>
        CreateMaterialNoteAsync(
            LocalNoteStore store,
            string title,
            string markdown,
            byte[]? photoBytes = null)
    {
        photoBytes ??= OnePixelPng;
        var note = await store.CreateAsync(title);
        note = await store.SaveAsync(note.NoteId, title, markdown);
        await using (var photo = new MemoryStream(photoBytes, writable: false))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        photo,
                        "q07-window.png",
                        LocalNoteMaterialKind.Photo,
                        "image/png"),
                ]);
        }

        var material = Assert.Single(note.Materials);
        Assert.Equal(LocalNoteMaterialKind.Photo, material.Kind);
        Assert.Equal(Sha256(photoBytes), material.ContentSha256);
        return (note, material);
    }

    private async Task<ServerVersionEvidence> ReadServerVersionAsync(
        ApiClient api,
        Guid versionId)
    {
        var response = await api.GetNoteMaterialVersionAsync(versionId)
            ?? throw new XunitException($"读取固定版本 {versionId:D} 没有响应。");
        Assert.Equal(0, response.Code);
        var version = response.Data
            ?? throw new XunitException($"固定版本 {versionId:D} 没有 data。");
        Assert.Equal(versionId.ToString("D"), version.Upload.VersionId);

        var files = new List<DownloadedFileEvidence>();
        foreach (var file in version.Upload.Files.OrderBy(item => item.Index))
        {
            Assert.Equal(file.PartCount, file.UploadedParts.Count);
            await using var download = await api.DownloadNoteMaterialFileAsync(
                versionId,
                file.Index,
                Math.Max(1, file.SizeBytes))
                ?? throw new XunitException(
                    $"固定版本 {versionId:D} 下载文件 {file.Path} 没有响应。");
            Assert.Equal(file.Sha256, download.Headers.Sha256);
            var bytes = await ReadAllBytesAsync(download.Content);
            Assert.Equal(file.SizeBytes, bytes.LongLength);
            Assert.Equal(file.Sha256, Sha256(bytes));
            files.Add(new DownloadedFileEvidence(
                file.Index,
                file.Path,
                file.Kind,
                file.Sha256,
                file.SizeBytes));
        }

        return new ServerVersionEvidence(version, files);
    }

    /// <summary>
    /// The second client session uploads through the same generated begin/part/complete
    /// operations without taking the first device's local cleanup state. This keeps the
    /// second local store editable for the subsequent head-change fixture.
    /// </summary>
    private static async Task<NoteMaterialUploadDto> UploadDirectAsync(
        ApiClient api,
        ServerNoteMaterialBundle bundle)
    {
        var beginResponse = await api.BeginNoteMaterialUploadAsync(
            new BeginNoteMaterialUploadRequest
            {
                BaseVersionId = null,
                InputJson = bundle.InputJson,
                ManifestJson = bundle.ManifestJson,
                NoteId = bundle.NoteId.ToString("D"),
                StorageConsent = true,
                VersionId = bundle.VersionId.ToString("D"),
            })
            ?? throw new XunitException("第二客户端会话 begin 没有响应。");
        Assert.Equal(0, beginResponse.Code);
        var upload = beginResponse.Data
            ?? throw new XunitException("第二客户端会话 begin 没有 data。");
        Assert.Equal("Uploading", upload.Phase);
        Assert.Equal(bundle.Files.Count, upload.Files.Count);

        var partSize = upload.Limits.PartSizeBytes;
        Assert.InRange(partSize, 1, 1_048_576);
        for (var index = 0; index < bundle.Files.Count; index++)
        {
            var localFile = bundle.Files[index];
            var serverFile = upload.Files.Single(file => file.Index == index);
            Assert.Equal(localFile.Path, serverFile.Path);
            Assert.Equal(localFile.Kind, serverFile.Kind);
            Assert.Equal(localFile.Sha256, serverFile.Sha256);
            Assert.Equal(localFile.SizeBytes, serverFile.SizeBytes);
            var expectedParts = localFile.SizeBytes == 0
                ? 0
                : checked((int)((localFile.SizeBytes + partSize - 1) / partSize));
            Assert.Equal(expectedParts, serverFile.PartCount);
            for (var part = 0; part < expectedParts; part++)
            {
                var offset = checked((long)part * partSize);
                var length = checked((int)Math.Min(
                    partSize,
                    localFile.SizeBytes - offset));
                await using var source = localFile.OpenRead();
                source.Position = offset;
                var bytes = new byte[length];
                await source.ReadExactlyAsync(bytes);
                var digest = Sha256(bytes);
                await using var partStream = new MemoryStream(bytes, writable: false);
                var partResponse = await api.UploadNoteMaterialPartAsync(
                    bundle.VersionId,
                    index,
                    part,
                    digest,
                    partStream)
                    ?? throw new XunitException(
                        $"第二客户端会话上传分片 {index}/{part} 没有响应。");
                Assert.Equal(0, partResponse.Code);
            }
        }

        var completeResponse = await api.CompleteNoteMaterialUploadAsync(bundle.VersionId)
            ?? throw new XunitException("第二客户端会话 complete 没有响应。");
        Assert.Equal(0, completeResponse.Code);
        return completeResponse.Data
            ?? throw new XunitException("第二客户端会话 complete 没有 data。");
    }

    private static void AssertVersionMatchesBundle(
        ServerNoteMaterialBundle bundle,
        ServerVersionEvidence evidence)
    {
        Assert.Equal(bundle.InputJson, evidence.Version.InputJson);
        Assert.Equal(bundle.ManifestJson, evidence.Version.ManifestJson);
        var serverFiles = evidence.Version.Upload.Files
            .OrderBy(file => file.Index)
            .ToArray();
        Assert.Equal(bundle.Files.Count, serverFiles.Length);
        for (var index = 0; index < bundle.Files.Count; index++)
        {
            var local = bundle.Files[index];
            var server = serverFiles[index];
            Assert.Equal(index, server.Index);
            Assert.Equal(local.Path, server.Path);
            Assert.Equal(local.Kind, server.Kind);
            Assert.Equal(local.Sha256, server.Sha256);
            Assert.Equal(local.SizeBytes, server.SizeBytes);
            var downloaded = evidence.Files.Single(file => file.Index == index);
            Assert.Equal(local.Path, downloaded.Path);
            Assert.Equal(local.Kind, downloaded.Kind);
            Assert.Equal(local.Sha256, downloaded.Sha256);
            Assert.Equal(local.SizeBytes, downloaded.SizeBytes);
        }
    }

    private async Task<(LocalNoteStore Store, CloudNoteMaterialRestoreResult Result)>
        RestoreIntoFreshStoreAsync(Guid versionId)
    {
        var store = new LocalNoteStore(
            Path.Combine(_root, "restore-" + Guid.NewGuid().ToString("N")));
        var cloud = new CloudNoteMaterialService(_mainApi, _mainAuth, store);
        var result = await cloud.RestoreVersionAsync(
            versionId,
            userConfirmedLocalCopy: true);
        return (store, result);
    }

    private static void AssertUploadedPartsComplete(NoteMaterialUploadDto upload)
    {
        Assert.NotEmpty(upload.Files);
        Assert.All(
            upload.Files,
            file => Assert.Equal(file.PartCount, file.UploadedParts.Count));
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private static string CanonicalAccountId(AuthService auth)
    {
        var userId = auth.CurrentUserId
            ?? throw new XunitException("登录会话没有返回 userId。");
        return Guid.Parse(userId).ToString("D");
    }

    private string MainServerUrl => ApiClient.NormalizeServerUrl(_mainAuth.ServerUrl);

    private string MainAccountScopeHash
        => LocalNotePayloadCleanupAuthorization.ComputeScopeHash(
            MainServerUrl,
            _mainAccountId);

    private static string Sha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Sha256(string text)
        => Sha256(Encoding.UTF8.GetBytes(text));

    private static string NotePath(string root, Guid noteId)
        => Path.Combine(root, "notes", noteId.ToString("N"), "note.json");

    private static string VersionPath(string root, Guid noteId, Guid versionId)
        => Path.Combine(
            root,
            "notes",
            noteId.ToString("N"),
            "versions",
            versionId.ToString("N") + ".json");

    private static TextBox BodyEditor(Window window)
    {
        var flow = Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel"));
        return Assert.IsType<TextBox>(flow.Children.OfType<TextBox>().First());
    }

    private static void CloseWindow(Window window)
    {
        try
        {
            typeof(NativeNotesWindow)
                .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var sourceFile in Directory.EnumerateFiles(
                     source,
                     "*",
                     SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, sourceFile);
            var targetFile = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            File.Copy(sourceFile, targetFile, overwrite: true);
        }
    }

    private static IServiceProvider? SwapServices(IServiceProvider? provider)
    {
        var property = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)property.GetValue(null);
        property.SetValue(null, provider);
        return previous;
    }

    private static void TraceReceipt(string name, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        IsolatedApiEnvironment.Trace($"[Q07-RECEIPT] {name} {json}");
        AppendStepSummary(
            Environment.NewLine
            + $"### Q07 Windows `{name}`"
            + Environment.NewLine
            + "```json"
            + Environment.NewLine
            + json
            + Environment.NewLine
            + "```"
            + Environment.NewLine);
    }

    private static void AppendStepSummary(string markdown)
    {
        var path = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            File.AppendAllText(path, markdown, Encoding.UTF8);
        }
        catch
        {
        }
    }

    private sealed record DownloadedFileEvidence(
        int Index,
        string Path,
        string Kind,
        string Sha256,
        long SizeBytes);

    private sealed record ServerVersionEvidence(
        NoteMaterialVersionDto Version,
        IReadOnlyList<DownloadedFileEvidence> Files);

    private sealed record ConflictInteractionScenario(
        Guid LocalConflictVersionId,
        NativeNotesWindow Window);

    private sealed class CompleteGate
    {
        private readonly object _sync = new();
        private GateSession? _current;

        public GateSession Arm(
            Func<HttpRequestMessage, bool>? matches = null,
            HttpStatusCode? failWith = null)
        {
            var session = new GateSession(
                matches ?? IsUploadComplete,
                failWith);
            lock (_sync)
            {
                _current = session;
            }

            return session;
        }

        private static bool IsUploadComplete(HttpRequestMessage request)
            => request.Method == HttpMethod.Post
               && request.RequestUri?.AbsolutePath.EndsWith(
                   "/complete",
                   StringComparison.Ordinal) == true;

        public void Disarm(GateSession session)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_current, session))
                {
                    _current = null;
                }
            }
        }

        public GateSession? Current
        {
            get
            {
                lock (_sync)
                {
                    return _current;
                }
            }
        }
    }

    private sealed class GateSession(
        Func<HttpRequestMessage, bool> matches,
        HttpStatusCode? failWith)
    {
        private readonly TaskCompletionSource _reached =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<HttpRequestMessage, bool> Matches => matches;

        public HttpStatusCode? FailWith => failWith;

        public Task WaitReachedAsync(TimeSpan timeout)
            => _reached.Task.WaitAsync(timeout);

        public void SignalReached()
            => _reached.TrySetResult();

        public Task WaitReleasedAsync(CancellationToken cancellationToken)
            => _released.Task.WaitAsync(cancellationToken);

        public void Release()
            => _released.TrySetResult();
    }

    private sealed class GatedHandler : DelegatingHandler
    {
        private readonly CompleteGate _gate;

        public GatedHandler(CompleteGate gate)
            : base(new HttpClientHandler { UseProxy = false })
        {
            _gate = gate;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var session = _gate.Current;
            if (session is not null && session.Matches(request))
            {
                session.SignalReached();
                await session.WaitReleasedAsync(cancellationToken);
                if (session.FailWith is { } status)
                {
                    return new HttpResponseMessage(status)
                    {
                        Content = new StringContent(
                            "{\"code\":500,\"message\":\"injected failure\",\"data\":null}",
                            Encoding.UTF8,
                            "application/json"),
                    };
                }
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class NoopCaptureFactory : IAudioCaptureBackendFactory
    {
        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
            => new NoopCapture();
    }

    private sealed class NoopCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }
}
