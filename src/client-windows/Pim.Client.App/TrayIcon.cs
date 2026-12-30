using System.Drawing;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App.Services;
using Pim.Client.Core;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

internal readonly record struct ExitRecordingConfirmation(Guid? RecordingId);

internal sealed class ExitRecordingConfirmationRequiredException(Guid recordingId)
    : Exception("检测到尚未取得本次退出确认的新录音；已保留录音、窗口与输入。")
{
    public Guid RecordingId { get; } = recordingId;
}

public partial class TrayIcon : IDisposable
{
    private System.Windows.Forms.NotifyIcon? _notifyIcon;
    private WindowsRecordingService? _recording;
    private AppearanceThemeService? _appearanceTheme;
    private bool _exitInProgress;
    private bool _exitConfirmed;
    private Guid? _exitConfirmedRecordingId;
    private System.Windows.Forms.ToolStripMenuItem? _returnToRecordingItem;
    private System.Windows.Forms.ToolStripMenuItem? _pauseRecordingItem;
    private System.Windows.Forms.ToolStripMenuItem? _continueRecordingItem;
    private System.Windows.Forms.ToolStripMenuItem? _storageManagementItem;
    private System.Windows.Forms.ToolStripMenuItem? _stopRecordingItem;
    private System.Windows.Forms.ToolStripMenuItem? _addRecordingMarkerItem;
    private System.Windows.Forms.ToolStripMenuItem? _recordingStatusItem;
    private EndpointNotificationActionRequest? _pendingNotificationAction;
    private Func<Task>? _pendingUploadAttentionAction;
    private Func<EndpointNotificationActionRequest, CancellationToken, Task<NotificationActionRoute>>?
        _notificationRouteHandler;
    private Action<string>? _detailLinkOpener;
    private Action<string>? _balloonTextPresenter;

    private sealed record RecordingMarkerTarget(
        Guid NoteId,
        Guid RecordingId,
        long OffsetSamples);

    // Q06 narrow slice (review 6345915106, path B): this tray-side route is a
    // click consumer only. There is currently no production producer that
    // constructs EndpointNotificationActionRequest and passes it here: all
    // production NotifyWarning callers pass text only, so the click route
    // stays dormant until a real notification producer exists. This PR makes
    // no production-entry claim. Endpoint-action routing stays separate from
    // local automatic-upload attention. Upload notifications use the
    // dedicated callback below and never carry upstream notification
    // identifiers.

    /// <summary>安全告警气泡（登录凭据保存失败等）。NotifyIcon 未就绪时静默，由调用方日志兜底。</summary>
    public void NotifyWarning(string text, EndpointNotificationActionRequest? notificationAction = null)
    {
        _pendingUploadAttentionAction = null;
        _pendingNotificationAction = notificationAction;
        _notifyIcon?.ShowBalloonTip(
            timeout: 5000,
            tipTitle: "PIM 守护程序",
            text,
            System.Windows.Forms.ToolTipIcon.Warning);
    }

    internal void NotifyUploadAttention(string text, Func<Task> openUploadHistory)
    {
        ArgumentNullException.ThrowIfNull(openUploadHistory);
        _pendingNotificationAction = null;
        _pendingUploadAttentionAction = openUploadHistory;
        _notifyIcon?.ShowBalloonTip(
            timeout: 5000,
            tipTitle: "PIM 守护程序",
            text,
            System.Windows.Forms.ToolTipIcon.Warning);
    }

    internal void SetNotificationRouteHandlerForTests(
        Func<EndpointNotificationActionRequest, CancellationToken, Task<NotificationActionRoute>> handler)
        => _notificationRouteHandler = handler;

    internal void SetDetailLinkOpenerForTests(Action<string> opener)
        => _detailLinkOpener = opener;

    internal void SetBalloonTextPresenterForTests(Action<string> presenter)
        => _balloonTextPresenter = presenter;

    internal void QueuePendingNotificationActionForTests(EndpointNotificationActionRequest? request)
        => _pendingNotificationAction = request;

    internal bool TryConsumePendingNotificationActionForTests(
        out EndpointNotificationActionRequest? request)
        => TryConsumePendingNotificationAction(out request);

    private bool TryConsumePendingNotificationAction(
        out EndpointNotificationActionRequest? request)
    {
        request = _pendingNotificationAction;
        _pendingNotificationAction = null;
        return request is not null;
    }

    internal async Task<NotificationActionRoute?> RoutePendingNotificationActionAsync(
        CancellationToken ct = default)
    {
        if (!TryConsumePendingNotificationAction(out var request) || request is null)
        {
            return null;
        }

        return await HandleNotificationActionAsync(request, ct);
    }

    internal static string DescribeNotificationRouteForTray(NotificationActionRoute route)
    {
        var detail = string.IsNullOrWhiteSpace(route.DetailUrl)
            ? "（无详情链接）"
            : route.DetailUrl;
        return $"{route.Kind} | 详情：{detail} | {route.Message}";
    }

    internal async Task<NotificationActionRoute> HandleNotificationActionAsync(
        EndpointNotificationActionRequest request,
        CancellationToken ct = default)
    {
        try
        {
            var route = _notificationRouteHandler is not null
                ? await _notificationRouteHandler(request, ct)
                : await App.Services.GetRequiredService<NotificationActionRouter>()
                    .RouteToastActionAsync(Environment.MachineName, request, ct);
            if (string.Equals(route.Kind, "OpenDetailRequired", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(route.DetailUrl))
            {
                if (_detailLinkOpener is not null)
                {
                    _detailLinkOpener(route.DetailUrl);
                }
                else
                {
                    WebCompatibilityLinks.Open(DaemonConfig.Load().ServerUrl, route.DetailUrl);
                }
            }
            else if (!string.Equals(route.Kind, "Executed", StringComparison.Ordinal))
            {
                PresentBalloonText(DescribeNotificationRouteForTray(route));
            }

            return route;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Notification action routing failed: {ex.GetType().Name}");
            PresentBalloonText("通知动作处理失败，请在 Web 工作台查看。");
            return new NotificationActionRoute(
                "Rejected", null, "通知动作处理失败，请在 Web 工作台查看。");
        }
    }

    private void PresentBalloonText(string text)
    {
        if (_balloonTextPresenter is not null)
        {
            _pendingNotificationAction = null;
            _balloonTextPresenter(text);
            return;
        }

        NotifyWarning(text);
    }

    public void Show()
    {
        if (_notifyIcon is { Visible: true })
        {
            return;
        }

        if (_recording is { } previousRecording)
        {
            previousRecording.StateChanged -= OnRecordingStateChanged;
            previousRecording.RecordingNotificationAvailability = () => false;
            _recording = null;
        }

        _notifyIcon?.Dispose();
        if (_appearanceTheme is not null)
        {
            _appearanceTheme.Changed -= OnAppearanceThemeChanged;
        }
        _appearanceTheme = App.AppearanceTheme;
        if (_appearanceTheme is not null)
        {
            _appearanceTheme.Changed += OnAppearanceThemeChanged;
        }
        var menu = new System.Windows.Forms.ContextMenuStrip();
        BuildContextMenu(menu);
        ApplyContextMenuTheme(menu, _appearanceTheme?.EffectiveMode ?? AppearanceMode.Light);
        _recording = App.Services.GetService<WindowsRecordingService>();
        WindowsRecordingState? recordingState = null;
        if (_recording is { } recording)
        {
            recording.StateChanged += OnRecordingStateChanged;
            recordingState = recording.CurrentState;
            ApplyRecordingState(recordingState);
        }

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = recordingState is { Phase: not WindowsRecordingPhase.Idle } state
                ? $"PIM - {RecordTrayStatus(state)}"
                : $"PIM 守护程序 - {GlobalHotKeyGesture.NativeNotes.DisplayName} 打开笔记",
            Visible = true,
            ContextMenuStrip = menu,
        };

        _notifyIcon.BalloonTipClicked += async (_, _) =>
        {
            var uploadAttentionAction = _pendingUploadAttentionAction;
            _pendingUploadAttentionAction = null;
            if (uploadAttentionAction is not null)
            {
                try
                {
                    await uploadAttentionAction();
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Open upload history from tray notification failed: {ex.GetType().Name}");
                }
                return;
            }

            await RoutePendingNotificationActionAsync();
        };
        _notifyIcon.DoubleClick += (_, _) =>
        {
            if (!_exitInProgress) OpenNativeWorkbenchWindow();
        };

        if (_recording is { } activeRecording)
        {
            activeRecording.RecordingNotificationAvailability = () => _notifyIcon is { Visible: true };
        }
    }

    internal void BuildContextMenu(
        System.Windows.Forms.ContextMenuStrip menu,
        Func<TrayHealthSnapshot>? readHealth = null)
    {
        menu.Items.Add("原生工作台", null, (_, _) => OpenNativeWorkbenchWindow());
        menu.Items.Add("原生今日", null, (_, _) => OpenNativeTodayWindow());
        menu.Items.Add("原生日历与任务", null, (_, _) => OpenNativePlannerWindow());
        menu.Items.Add("打开笔记", null, (_, _) => App.ShowNotesWindow());
        menu.Items.Add("新建笔记", null, async (_, _) => await App.CreateNoteAsync());
        _returnToRecordingItem = new System.Windows.Forms.ToolStripMenuItem(
            "返回正在录音的笔记",
            null,
            async (_, _) => await ReturnToRecordingNoteAsync(
                _returnToRecordingItem?.Tag is Guid recordingId ? recordingId : null))
        {
            Enabled = false,
        };
        menu.Items.Add(_returnToRecordingItem);
        _recordingStatusItem = new System.Windows.Forms.ToolStripMenuItem("录音：未开始")
        {
            Enabled = false,
        };
        menu.Items.Add(_recordingStatusItem);
        _pauseRecordingItem = new System.Windows.Forms.ToolStripMenuItem(
            "暂停笔记录音",
            null,
            (_, _) => PauseNoteRecording(
                _pauseRecordingItem?.Tag is Guid recordingId ? recordingId : null))
        {
            Enabled = false,
        };
        menu.Items.Add(_pauseRecordingItem);
        _addRecordingMarkerItem = new System.Windows.Forms.ToolStripMenuItem(
            "添加录音重点",
            null,
            async (_, _) =>
            {
                if (_addRecordingMarkerItem?.Tag is RecordingMarkerTarget target)
                {
                    await App.AddRecordingMarkerAsync(
                        target.NoteId,
                        target.RecordingId,
                        target.OffsetSamples);
                }
            })
        {
            Enabled = false,
        };
        menu.Items.Add(_addRecordingMarkerItem);
        _continueRecordingItem = new System.Windows.Forms.ToolStripMenuItem(
            "继续笔记录音",
            null,
            (_, _) => ContinueNoteRecording(
                _continueRecordingItem?.Tag is Guid recordingId ? recordingId : null))
        {
            Enabled = false,
        };
        menu.Items.Add(_continueRecordingItem);
        _storageManagementItem = new System.Windows.Forms.ToolStripMenuItem(
            "管理存储",
            null,
            (_, _) => OpenStorageManagement())
        {
            Enabled = false,
        };
        menu.Items.Add(_storageManagementItem);
        _stopRecordingItem = new System.Windows.Forms.ToolStripMenuItem(
            "停止并保存本次录音",
            null,
            async (_, _) => await StopNoteRecordingAsync(
                _stopRecordingItem?.Tag is Guid recordingId ? recordingId : null))
        {
            Enabled = false,
        };
        menu.Items.Add(_stopRecordingItem);
        var statusCenter = menu.Items.Add("打开状态中心", null, (_, _) => ShowStatusWindow());
        readHealth ??= TrayHealthSnapshot.Read;
        menu.Opening += (_, _) =>
        {
            var recordingState = _recording?.CurrentState;
            var recordingActionSessionId = recordingState is { IsRecording: true }
                ? recordingState.RecordingId
                : null;
            _returnToRecordingItem.Tag = recordingActionSessionId;
            _pauseRecordingItem.Tag = recordingActionSessionId;
            _continueRecordingItem.Tag = recordingActionSessionId;
            _stopRecordingItem.Tag = recordingActionSessionId;
            _addRecordingMarkerItem.Tag = recordingState is
                { IsRecording: true, NoteId: { } noteId, RecordingId: { } recordingId,
                    Phase: WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed }
                ? new RecordingMarkerTarget(noteId, recordingId, recordingState.RecordedSamples)
                : null;
            SetRecordingMenuItemEnabled(
                _addRecordingMarkerItem,
                recordingState is
                    { IsRecording: true, NoteId: not null, RecordingId: not null,
                        Phase: WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed });

            TrayHealthSnapshot snapshot;
            try
            {
                snapshot = readHealth();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Tray health snapshot unavailable: {ex.GetType().Name}");
                snapshot = default;
            }

            statusCenter.Text = $"打开状态中心（{snapshot.Label}）";
        };
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("立即同步", null, async (_, _) => await TriggerSyncAsync());
        menu.Items.Add("Web 兼容：打开 Web 工作台", null, (_, _) => OpenWebWorkbench());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        var version = GetVersion();
        var serverUrl = ResolveServerUrl(null);
        var trayMenu = BuildMenu(version, serverUrl);
        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(trayMenu.Items[0].Text, null, (_, _) => ShowAboutBox(version, serverUrl)));
        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(trayMenu.Items[1].Text, null, async (_, _) => await CheckUpdateAsync(version)));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("登录...", null, (_, _) => ShowLogin());
        menu.Items.Add("退出", null, async (_, _) => await ConfirmAndExitAsync());
        ApplyContextMenuTheme(menu, _appearanceTheme?.EffectiveMode ?? AppearanceMode.Light);
    }

    internal static void ApplyContextMenuTheme(
        System.Windows.Forms.ContextMenuStrip menu,
        AppearanceMode mode)
    {
        ArgumentNullException.ThrowIfNull(menu);

        var dark = mode == AppearanceMode.Dark;
        var surface = dark ? Color.Black : Color.White;
        var border = dark ? Color.FromArgb(0x33, 0x41, 0x55) : Color.FromArgb(0xDF, 0xE7, 0xF1);
        var focus = dark ? Color.FromArgb(0x60, 0xA5, 0xFA) : Color.FromArgb(0x25, 0x63, 0xEB);
        var hover = dark ? Color.Black : Color.FromArgb(0xDB, 0xEA, 0xFE);

        menu.BackColor = surface;
        menu.ForeColor = MenuItemTextColor(true, mode);
        menu.Renderer = new System.Windows.Forms.ToolStripProfessionalRenderer(
            new TrayMenuColorTable(surface, border, focus, hover));
        foreach (System.Windows.Forms.ToolStripItem item in menu.Items)
        {
            item.BackColor = surface;
            item.ForeColor = MenuItemTextColor(item.Enabled, mode);
        }
    }

    private static Color MenuItemTextColor(bool enabled, AppearanceMode mode)
    {
        var dark = mode == AppearanceMode.Dark;
        if (enabled)
        {
            return dark ? Color.FromArgb(0xF8, 0xFA, 0xFC) : Color.FromArgb(0x0F, 0x17, 0x2A);
        }

        return dark ? Color.FromArgb(0x64, 0x74, 0x8B) : Color.FromArgb(0x94, 0xA3, 0xB8);
    }

    private void OnAppearanceThemeChanged(
        object? sender,
        AppearanceThemeChangedEventArgs args)
    {
        var menu = _notifyIcon?.ContextMenuStrip;
        if (menu is null)
        {
            return;
        }

        ApplyContextMenuTheme(menu, args.EffectiveMode);
    }

    private sealed class TrayMenuColorTable(
        Color surface,
        Color border,
        Color focus,
        Color hover) : System.Windows.Forms.ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => surface;
        public override Color MenuBorder => border;
        public override Color MenuItemBorder => focus;
        public override Color MenuItemSelected => hover;
        public override Color SeparatorDark => border;
        public override Color SeparatorLight => surface;
        public override Color ImageMarginGradientBegin => surface;
        public override Color ImageMarginGradientMiddle => surface;
        public override Color ImageMarginGradientEnd => surface;
    }

    internal void ApplyRecordingState(WindowsRecordingState state)
    {
        SetRecordingMenuItemEnabled(
            _returnToRecordingItem,
            state.IsRecording && state.NoteId.HasValue);
        SetRecordingMenuItemEnabled(
            _pauseRecordingItem,
            state.Phase is WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed);
        SetRecordingMenuItemEnabled(
            _addRecordingMarkerItem,
            state.IsRecording
                && state.NoteId.HasValue
                && state.RecordingId.HasValue
                && state.Phase is WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed);
        SetRecordingMenuItemEnabled(
            _continueRecordingItem,
            state.IsRecording
                && state.Phase is WindowsRecordingPhase.Suspended or WindowsRecordingPhase.Interrupted);
        SetRecordingMenuItemEnabled(_storageManagementItem, IsStorageRefusal(state));
        SetRecordingMenuItemEnabled(
            _stopRecordingItem,
            state.IsRecording && state.Phase != WindowsRecordingPhase.Stopping);
        if (_stopRecordingItem is not null)
        {
            _stopRecordingItem.Text = state.Phase == WindowsRecordingPhase.StopFailed
                ? "重试保存本次录音"
                : "停止并保存本次录音";
        }

        var status = RecordTrayStatus(state);
        if (_recordingStatusItem is not null
            && !string.Equals(_recordingStatusItem.Text, status, StringComparison.Ordinal))
        {
            _recordingStatusItem.Text = status;
        }

        if (_notifyIcon is not null)
        {
            var text = state.Phase != WindowsRecordingPhase.Idle
                ? $"PIM - {RecordTrayStatus(state)}"
                : $"PIM 守护程序 - {GlobalHotKeyGesture.NativeNotes.DisplayName} 打开笔记";
            if (!string.Equals(_notifyIcon.Text, text, StringComparison.Ordinal))
            {
                _notifyIcon.Text = text;
            }
        }

        if (!string.IsNullOrWhiteSpace(state.Notice))
        {
            _pendingNotificationAction = null;
            _notifyIcon?.ShowBalloonTip(
                timeout: 5000,
                tipTitle: "PIM 录音",
                tipText: state.Notice,
                System.Windows.Forms.ToolTipIcon.Warning);
        }
    }

    private void SetRecordingMenuItemEnabled(
        System.Windows.Forms.ToolStripMenuItem? item,
        bool enabled)
    {
        if (item is null)
        {
            return;
        }

        item.Enabled = enabled;
        item.ForeColor = MenuItemTextColor(
            enabled,
            _appearanceTheme?.EffectiveMode ?? AppearanceMode.Light);
    }

    internal static string RecordTrayStatus(WindowsRecordingState state)
    {
        var label = state.SegmentNumber > 0
            ? $"录音 {state.SegmentNumber}"
            : "本次录音";
        var clock = NativeNotePresentation.RecordingClock(state.Elapsed);
        return state.Phase switch
        {
            WindowsRecordingPhase.Recording
                => $"录音中 · {label} · {clock}",
            WindowsRecordingPhase.Suspended
                => $"录音已暂停 · {label} · {clock}",
            WindowsRecordingPhase.Resumed
                => $"录音中（已自动续接） · {label} · {clock}",
            WindowsRecordingPhase.Interrupted
                => $"录音已中断 · {label} · {clock}",
            WindowsRecordingPhase.Stopping
                => $"正在保存录音 · {label} · {clock}",
            WindowsRecordingPhase.StopFailed
                => $"录音已停止，待重试保存 · {label} · {clock}",
            WindowsRecordingPhase.Completed
                => $"录音已结束 · {label} · {clock}",
            _ => state.IsRecording
                ? $"录音中 · {label} · {clock}"
                : "录音：未开始",
        };
    }

    private static Icon LoadIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Pim.Client.App;component/app.ico"));
            if (streamInfo?.Stream is not null)
            {
                return new Icon(streamInfo.Stream);
            }
        }
        catch (IOException)
        {
        }

        return SystemIcons.Application;
    }

    private static void ShowStatusWindow()
    {
        var existing = System.Windows.Application.Current.Windows.OfType<StatusWindow>().FirstOrDefault();
        if (existing is not null)
        {
            existing.Activate();
            return;
        }

        new StatusWindow().Show();
    }

    private static void OpenNativeTodayWindow()
        => App.ShowTodayWindow();

    private static void OpenNativePlannerWindow()
        => App.ShowPlannerWindow();

    private static void OpenNativeWorkbenchWindow()
        => App.ShowWorkbenchWindow();

    internal static bool ActivateOrCreateWindow<T>(
        IEnumerable<T> windows,
        Action<T> activate,
        Action create)
    {
        var existing = windows.FirstOrDefault();
        if (existing is not null)
        {
            activate(existing);
            return true;
        }

        create();
        return false;
    }

    private static void OpenWebWorkbench()
        => WebCompatibilityLinks.Open(DaemonConfig.Load().ServerUrl, "/");

    private static void ShowLogin()
    {
        new LoginWindow().ShowDialog();
    }

    private static async Task TriggerSyncAsync()
    {
        try
        {
            var keyStatsCollector = App.Services.GetRequiredService<KeyStatsCollectorService>();
            await keyStatsCollector.SyncNowAsync();

            var tracker = App.Services.GetService<NativeTrackerService>();
            var uploadErrors = BuildUploadErrorMessage(tracker?.LastError, keyStatsCollector.LastUploadError);
            if (uploadErrors is not null)
            {
                System.Windows.Forms.MessageBox.Show($"同步已执行，但上传仍有错误：\n{uploadErrors}", "PIM",
                    System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
            }
            else
            {
                System.Windows.Forms.MessageBox.Show("同步完成", "PIM",
                    System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            System.Windows.Forms.MessageBox.Show($"同步失败：{ex.Message}", "PIM",
                System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private static async Task ReturnToRecordingNoteAsync(Guid? expectedRecordingId)
    {
        var recording = App.Services.GetService<WindowsRecordingService>();
        if (expectedRecordingId is { } expected
            && recording?.CurrentState is { IsRecording: true, NoteId: { } noteId } state
            && state.RecordingId == expected)
        {
            await App.OpenNoteAsync(noteId);
        }
    }

    private void PauseNoteRecording(Guid? expectedRecordingId)
    {
        if (expectedRecordingId is { } expected
            && _recording?.Pause(expected) == true)
        {
            return;
        }

        System.Windows.Forms.MessageBox.Show(
            "当前录音无法暂停；已采集的音频仍会保留。",
            "PIM 录音",
            System.Windows.Forms.MessageBoxButtons.OK,
            System.Windows.Forms.MessageBoxIcon.Information);
    }

    private void ContinueNoteRecording(Guid? expectedRecordingId)
    {
        if (expectedRecordingId is not { } expected)
        {
            return;
        }

        var recording = _recording;
        if (recording is null || recording.CurrentState.RecordingId != expected)
        {
            return;
        }

        if (recording.TryContinue(expected))
        {
            return;
        }

        var state = recording.CurrentState;
        if (state.RecordingId == expected && IsStorageRefusal(state))
        {
            SetRecordingMenuItemEnabled(_storageManagementItem, enabled: true);

            return;
        }

        System.Windows.Forms.MessageBox.Show(
            "录音未能继续；已采集的音频仍会保留。",
            "PIM 录音",
            System.Windows.Forms.MessageBoxButtons.OK,
            System.Windows.Forms.MessageBoxIcon.Warning);
    }

    private void OpenStorageManagement()
        => _recording?.OpenStorageManagement();

    private static bool IsStorageRefusal(WindowsRecordingState state)
        => (state.Notice?.Contains("管理存储", StringComparison.Ordinal) ?? false)
            || (state.Error?.Contains("管理存储", StringComparison.Ordinal) ?? false);

    private async Task StopNoteRecordingAsync(Guid? expectedRecordingId)
    {
        if (expectedRecordingId is not { } expected)
        {
            return;
        }

        try
        {
            var recording = App.Services.GetRequiredService<WindowsRecordingService>();
            var result = await recording.StopSessionAsync(expected);
            if (result is null)
            {
                System.Windows.Forms.MessageBox.Show(
                    "录音会话已结束或状态已变化；当前录音未受影响。",
                    "PIM 笔记",
                    System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Information);
                return;
            }

            System.Windows.Forms.MessageBox.Show(
                $"录音已保存到本机笔记。\n时长：{NativeNotePresentation.RecordingClock(result.Wave.Duration)}\n"
                + "整篇结束后才会统一提交固定版本；云端尚未提交。",
                "PIM 笔记",
                System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            System.Windows.Forms.MessageBox.Show($"录音已保留，但未能写入笔记库：\n{ex.Message}", "PIM 笔记",
                System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private static string? BuildUploadErrorMessage(string? trackerError, string? keyStatsError)
    {
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(trackerError))
        {
            errors.Add($"Tracker: {trackerError}");
        }

        if (!string.IsNullOrWhiteSpace(keyStatsError))
        {
            errors.Add($"KeyStats: {keyStatsError}");
        }

        return errors.Count == 0 ? null : string.Join("\n", errors);
    }

    private async Task ConfirmAndExitAsync()
    {
        if (_exitInProgress) return;
        _exitInProgress = true;
        var menu = _notifyIcon?.ContextMenuStrip;
        try
        {
            var recording = _recording?.CurrentState;
            var activeRecordingId = recording is { IsRecording: true }
                ? recording.RecordingId
                : null;
            if (!_exitConfirmed
                || (activeRecordingId is not null
                    && activeRecordingId != _exitConfirmedRecordingId))
            {
                if (!ConfirmExit(newRecordingDetected: false)) return;
                _exitConfirmed = true;
                _exitConfirmedRecordingId = activeRecordingId;
            }
            if (menu is not null) menu.Enabled = false;
            if (System.Windows.Application.Current is not App app)
                throw new InvalidOperationException("无法连接本机退出服务。");

            var confirmation = new ExitRecordingConfirmation(
                _exitConfirmedRecordingId);
            for (var reconfirmations = 0; ; reconfirmations++)
            {
                try
                {
                    await app.PrepareExplicitExitAsync(confirmation);
                    app.Shutdown();
                    return;
                }
                catch (ExitRecordingConfirmationRequiredException required)
                {
                    if (reconfirmations >= 2)
                    {
                        throw new IOException(
                            "录音身份在退出过程中持续变化，未取得稳定的退出确认；已保留录音与窗口。",
                            required);
                    }

                    if (!ConfirmExit(newRecordingDetected: true)) return;
                    _exitConfirmed = true;
                    _exitConfirmedRecordingId = required.RecordingId;
                    confirmation = new ExitRecordingConfirmation(
                        required.RecordingId);
                }
            }
        }
        catch (Exception error)
        {
            Logger.Warn($"Explicit exit incomplete: {error.GetType().Name}");
            System.Windows.Forms.MessageBox.Show($"未退出 PIM。{error.Message}\n处理后再选托盘“退出”重试。",
                "PIM", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
        }
        finally
        {
            if (menu is not null && !menu.IsDisposed) menu.Enabled = true;
            _exitInProgress = false;
        }
    }

    private static bool ConfirmExit(bool newRecordingDetected)
        => System.Windows.Forms.MessageBox.Show(
            newRecordingDetected
                ? "退出过程中检测到尚未确认的新录音。继续退出会结束并保存该录音，确定吗？"
                : "确定退出 PIM 吗？将保存本机输入、结束并保存活动录音，待任务与采集安全收尾后退出。",
            "PIM",
            System.Windows.Forms.MessageBoxButtons.YesNo,
            System.Windows.Forms.MessageBoxIcon.Question,
            System.Windows.Forms.MessageBoxDefaultButton.Button2)
            == System.Windows.Forms.DialogResult.Yes;

    private static string ResolveServerUrl(string? serverUrl)
    {
        if (!string.IsNullOrWhiteSpace(serverUrl)) return serverUrl!.Trim();
        try
        {
            var persisted = DaemonConfig.Load().ServerUrl?.Trim();
            return string.IsNullOrWhiteSpace(persisted)
                ? ClientDefaults.DefaultServerUrl
                : persisted;
        }
        catch { return ClientDefaults.DefaultServerUrl; }
    }

    private static void ShowAboutBox(string version, string serverUrl)
    {
        var url = ResolveServerUrl(serverUrl);
        System.Windows.Forms.MessageBox.Show($"PIM Daemon v{version}\nAPI: {url}", "关于");
    }

    /// <summary>
    /// 检查更新（接口边界契约化后走 <see cref="ApiClient"/> 的显式方法：
    /// 路径来自契约生成物 <c>ContractOperation.GetClientShellLatest</c>，响应类型是生成的
    /// <c>ClientShellLatestResponse</c> —— 不再有手写路径与手写 <c>LatestDto</c>）。
    /// 服务器地址取自同一个 <see cref="ApiClient"/>（与守护程序其余请求同源、同样规范化）。
    /// </summary>
    private static async Task CheckUpdateAsync(string version)
    {
        try
        {
            var api = App.Services.GetRequiredService<ApiClient>();
            // 显式 5 秒超时（改造前那个独立 HttpClient 就是 5 秒；共享 ApiClient 默认是 100 秒，
            // 用户点「检查更新」不该在弱网下静默挂 100 秒）。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var latest = await api.GetClientShellLatestAsync(timeout.Token);

            if (latest?.Error != null)
            {
                Logger.Warn($"Daemon update check failed: {latest.Error} checkedAt={latest.CheckedAt}");
                System.Windows.Forms.MessageBox.Show($"检查失败：{latest.Error}", "PIM");
            }
            else if (latest?.WindowsVersion != null && UpdateChecker.IsNewer(version, latest.WindowsVersion))
            {
                System.Windows.Forms.MessageBox.Show($"发现新版 {latest.WindowsVersion}\n{latest.WindowsUrl}", "PIM");
            }
            else
            {
                System.Windows.Forms.MessageBox.Show("已是最新版本", "PIM");
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Daemon update check failed: {ex.Message}");
            System.Windows.Forms.MessageBox.Show($"检查失败：{ex.Message}", "PIM");
        }
    }

    public void Dispose()
    {
        _pendingNotificationAction = null;
        if (_appearanceTheme is not null)
        {
            _appearanceTheme.Changed -= OnAppearanceThemeChanged;
            _appearanceTheme = null;
        }
        if (_recording is not null)
        {
            _recording.StateChanged -= OnRecordingStateChanged;
            _recording.RecordingNotificationAvailability = () => false;
            _recording = null;
        }

        _notifyIcon?.Dispose();
        _notifyIcon = null;
    }

    private void OnRecordingStateChanged(object? sender, WindowsRecordingState state)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ApplyRecordingState(state));
            return;
        }

        ApplyRecordingState(state);
    }
}
