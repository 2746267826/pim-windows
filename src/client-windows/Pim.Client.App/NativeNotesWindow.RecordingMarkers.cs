using System.Windows;
using System.Windows.Controls;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public partial class NativeNotesWindow
{
    private readonly SemaphoreSlim _recordingLeaseGate = new(1, 1);
    private readonly Dictionary<Guid, RecordingMarkerCollection> _recordingMarkerCollections = [];
    private Guid? _recordingLeaseNoteId;
    private Guid? _recordingLeaseId;
    private bool _recordingLeaseActive;

    private sealed record RecordingMarkerCollection(
        int SampleRateHz,
        IReadOnlyList<NativeNoteRecordingMarkerDto> Items);

    private async Task<bool> EnsureRecordingLeaseAsync(
        Guid noteId,
        Guid recordingId,
        bool showFailure)
    {
        if (noteId == Guid.Empty || recordingId == Guid.Empty)
        {
            return false;
        }

        await _recordingLeaseGate.WaitAsync();
        try
        {
            if (_recordingLeaseActive
                && _recordingLeaseNoteId == noteId
                && _recordingLeaseId == recordingId)
            {
                return true;
            }

            var response = await _api.SetNativeNoteRecordingLeaseAsync(
                noteId,
                new SetNativeNoteRecordingLeaseRequest
                {
                    SessionId = recordingId.ToString("D"),
                    Active = true,
                    DeviceName = Environment.MachineName,
                });
            if (response?.Data is not { Active: true } data
                || !Guid.TryParse(data.SessionId, out var sessionId)
                || sessionId != recordingId)
            {
                throw new InvalidOperationException(
                    response?.Message ?? "服务器没有确认录音 lease。");
            }

            _recordingLeaseNoteId = noteId;
            _recordingLeaseId = recordingId;
            _recordingLeaseActive = true;
            ApplyRecordingMarkerState(_recording.CurrentState);
            return true;
        }
        catch (Exception ex)
        {
            _recordingLeaseActive = false;
            _recordingLeaseNoteId = null;
            _recordingLeaseId = null;
            Services.Logger.Warn($"Native recording lease unavailable: {ex.GetType().Name}");
            if (showFailure)
            {
                RecordingStatusText.Text = "录音继续进行，但当前无法在线保存录音重点。";
                ShowNotice("录音 lease 未取得，录音重点入口暂不可用。");
            }

            ApplyRecordingMarkerState(_recording.CurrentState);
            return false;
        }
        finally
        {
            _recordingLeaseGate.Release();
        }
    }

    private async Task ReleaseRecordingLeaseAsync(Guid noteId, Guid recordingId)
    {
        await _recordingLeaseGate.WaitAsync();
        try
        {
            if (!_recordingLeaseActive
                || _recordingLeaseNoteId != noteId
                || _recordingLeaseId != recordingId)
            {
                return;
            }

            var response = await _api.SetNativeNoteRecordingLeaseAsync(
                noteId,
                new SetNativeNoteRecordingLeaseRequest
                {
                    SessionId = recordingId.ToString("D"),
                    Active = false,
                    DeviceName = Environment.MachineName,
                });
            if (response?.Data is not { Active: false })
            {
                throw new InvalidOperationException(
                    response?.Message ?? "服务器没有确认录音 lease 释放。");
            }

            _recordingLeaseActive = false;
            _recordingLeaseNoteId = null;
            _recordingLeaseId = null;
            ApplyRecordingMarkerState(_recording.CurrentState);
        }
        catch (Exception ex)
        {
            Services.Logger.Warn($"Native recording lease release failed: {ex.GetType().Name}");
        }
        finally
        {
            _recordingLeaseGate.Release();
        }
    }

    internal async Task BeginRecordingMarkerAsync(Guid recordingId, long offsetSamples)
    {
        var state = _recording.CurrentState;
        if (!state.IsRecording
            || state.RecordingId != recordingId
            || state.NoteId is not { } noteId
            || state.Phase is not (WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed))
        {
            ShowNotice("当前录音已暂停或结束，无法添加录音重点。");
            return;
        }

        if (offsetSamples < 0 || offsetSamples > state.RecordedSamples)
        {
            ShowNotice("录音重点时间点已失效，请重新点击添加录音重点。");
            return;
        }

        if (!await EnsureRecordingLeaseAsync(noteId, recordingId, showFailure: true))
        {
            return;
        }

        var text = PromptOrganizationText("添加录音重点", "重点文字");
        if (text is null)
        {
            return;
        }

        text = text.Trim();
        if (text.Length > 2000)
        {
            ShowNotice("录音重点最多 2000 个字符。");
            return;
        }

        var stateBeforeCreate = _recording.CurrentState;
        if (!stateBeforeCreate.IsRecording
            || stateBeforeCreate.RecordingId != recordingId
            || stateBeforeCreate.Phase is not (WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed))
        {
            ShowNotice("录音已暂停或结束，未添加录音重点。");
            return;
        }

        try
        {
            var response = await _api.CreateNativeNoteRecordingMarkerAsync(
                noteId,
                recordingId,
                new CreateNativeNoteRecordingMarkerRequest
                {
                    SessionId = recordingId.ToString("D"),
                    OffsetSamples = offsetSamples,
                    Text = text,
                });
            if (response?.Data is null)
            {
                throw new InvalidOperationException(
                    response?.Message ?? "服务器没有返回录音重点。");
            }

            await RefreshRecordingMarkersAsync(noteId, recordingId, showFailure: true);
            RecordingStatusText.Text = "录音重点已保存。";
        }
        catch (Exception ex)
        {
            RecordingStatusText.Text = "录音重点保存失败，录音仍会继续。";
            ShowFailure("录音重点保存失败", ex);
        }
    }

    private async Task RefreshRecordingMarkersAsync(
        Guid noteId,
        Guid recordingId,
        bool showFailure)
    {
        try
        {
            var response = await _api.GetNativeNoteRecordingMarkersAsync(noteId, recordingId);
            var data = response?.Data;
            if (data is null
                || !Guid.TryParse(data.NoteId, out var responseNoteId)
                || responseNoteId != noteId
                || !Guid.TryParse(data.RecordingId, out var responseRecordingId)
                || responseRecordingId != recordingId)
            {
                throw new InvalidOperationException(
                    response?.Message ?? "服务器没有返回有效的录音重点列表。");
            }

            _recordingMarkerCollections[recordingId] =
                new RecordingMarkerCollection(data.SampleRateHz, data.Items);
            await RefreshRecordingMarkersPanelAsync();
        }
        catch (Exception ex)
        {
            Services.Logger.Warn($"Native recording markers unavailable: {ex.GetType().Name}");
            if (showFailure)
            {
                ShowNotice("录音重点列表暂不可用，请稍后重试。");
            }
        }
    }

    private async Task LoadRecordingMarkersForCurrentNoteAsync(
        Guid noteId,
        IReadOnlyList<LocalNoteMaterialFile> materials)
    {
        var recordingIds = materials
            .Where(material => material.Material.RecordingId is not null
                && material.Material.Kind is LocalNoteMaterialKind.Recording
                    or LocalNoteMaterialKind.RecordingSegment)
            .Select(material => material.Material.RecordingId!.Value)
            .Distinct()
            .ToArray();
        _recordingMarkerCollections.Clear();
        RecordingMarkersPanel.Children.Clear();
        if (recordingIds.Length == 0)
        {
            RenderRecordingMarkers(materials);
            return;
        }

        RecordingMarkersPanel.Children.Add(new TextBlock
        {
            Text = "正在读取录音重点…",
            Foreground = System.Windows.Media.Brushes.Gray,
            Margin = new Thickness(0, 8, 0, 4),
        });
        foreach (var recordingId in recordingIds)
        {
            if (_closed || _current?.NoteId != noteId)
            {
                return;
            }

            await RefreshRecordingMarkersAsync(noteId, recordingId, showFailure: false);
        }

        await RefreshRecordingMarkersPanelAsync(materials);
    }

    private async Task RefreshRecordingMarkersPanelAsync(
        IReadOnlyList<LocalNoteMaterialFile>? materials = null)
    {
        if (_current is null || _current.ServerSource is not null)
        {
            RecordingMarkersPanel.Children.Clear();
            return;
        }

        materials ??= await _store.ResolveVersionMaterialsAsync(
            _current.NoteId,
            _current.CurrentVersionId);
        RenderRecordingMarkers(materials);
    }

    private void RenderRecordingMarkers(IReadOnlyList<LocalNoteMaterialFile> materials)
    {
        RecordingMarkersPanel.Children.Clear();
        var markerGroups = _recordingMarkerCollections
            .Where(pair => pair.Value.Items.Count > 0)
            .OrderBy(pair => pair.Value.Items.Min(item => item.OffsetSamples))
            .ToArray();
        if (markerGroups.Length == 0)
        {
            RecordingMarkersPanel.Children.Add(new TextBlock
            {
                Text = "录音重点时间轴：暂无重点。",
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 8, 0, 4),
            });
            return;
        }

        RecordingMarkersPanel.Children.Add(new TextBlock
        {
            Text = "录音重点时间轴",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 8, 0, 4),
        });
        foreach (var group in markerGroups)
        {
            var recordingId = group.Key;
            var rate = Math.Max(group.Value.SampleRateHz, 1);
            foreach (var marker in group.Value.Items.OrderBy(item => item.OffsetSamples))
            {
                if (!Guid.TryParse(marker.Id, out var markerId))
                {
                    continue;
                }

                var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };
                var play = new Button
                {
                    Content = $"{FormatRecordingMarkerTime(marker.OffsetSamples, rate)}  {marker.Text}",
                    ToolTip = "跳到此录音重点",
                    Margin = new Thickness(0, 0, 6, 0),
                    IsEnabled = !IsRecordingCaptureActive(_recording.CurrentState),
                };
                play.Click += async (_, _) =>
                {
                    var current = _current;
                    if (current is null)
                    {
                        return;
                    }

                    var recordingMaterials = materials
                        .Where(item => item.Material.RecordingId == recordingId)
                        .ToArray();
                    await PlayLocalRecordingAsync(
                        current.NoteId,
                        current.CurrentVersionId,
                        recordingId,
                        recordingMaterials,
                        marker.OffsetSamples);
                };
                row.Children.Add(play);

                var edit = new Button { Content = "编辑", Margin = new Thickness(0, 0, 6, 0) };
                edit.Click += async (_, _) => await EditRecordingMarkerAsync(
                    recordingId, markerId, marker.Text);
                row.Children.Add(edit);

                var delete = new Button { Content = "删除" };
                delete.Click += async (_, _) => await DeleteRecordingMarkerAsync(recordingId, markerId);
                row.Children.Add(delete);
                RecordingMarkersPanel.Children.Add(row);
            }
        }
    }

    private async Task EditRecordingMarkerAsync(Guid recordingId, Guid markerId, string initial)
    {
        if (_current is null)
        {
            return;
        }

        var text = PromptOrganizationText("编辑录音重点", "重点文字", initial)?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (text.Length > 2000)
        {
            ShowNotice("录音重点最多 2000 个字符。");
            return;
        }

        try
        {
            var response = await _api.UpdateNativeNoteRecordingMarkerAsync(
                _current.NoteId,
                recordingId,
                markerId,
                new UpdateNativeNoteRecordingMarkerRequest { Text = text });
            if (response?.Data is null)
            {
                throw new InvalidOperationException(
                    response?.Message ?? "服务器没有返回编辑后的录音重点。");
            }

            await RefreshRecordingMarkersAsync(_current.NoteId, recordingId, showFailure: true);
        }
        catch (Exception ex)
        {
            ShowFailure("编辑录音重点失败", ex);
        }
    }

    private async Task DeleteRecordingMarkerAsync(Guid recordingId, Guid markerId)
    {
        if (_current is null
            || !_confirm("确定删除这个录音重点吗？", "删除录音重点", MessageBoxImage.Warning))
        {
            return;
        }

        try
        {
            var response = await _api.DeleteNativeNoteRecordingMarkerAsync(
                _current.NoteId, recordingId, markerId);
            if (response is null || response.Code >= 400)
            {
                throw new InvalidOperationException(response?.Message ?? "服务器没有确认删除录音重点。");
            }

            await RefreshRecordingMarkersAsync(_current.NoteId, recordingId, showFailure: true);
        }
        catch (Exception ex)
        {
            ShowFailure("删除录音重点失败", ex);
        }
    }

    private static string FormatRecordingMarkerTime(long offsetSamples, int sampleRateHz)
    {
        var seconds = Math.Max(0, offsetSamples) / (double)Math.Max(1, sampleRateHz);
        return NativeNotePresentation.RecordingClock(TimeSpan.FromSeconds(seconds));
    }

    private void ApplyRecordingMarkerState(WindowsRecordingState state)
    {
        if (AddRecordingMarkerButton is null)
        {
            return;
        }

        AddRecordingMarkerButton.IsEnabled = !_finishing
            && !_closing
            && state.IsRecording
            && state.NoteId == _current?.NoteId
            && state.Phase is WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed
            && _recordingLeaseActive
            && _recordingLeaseId == state.RecordingId;
    }
}
