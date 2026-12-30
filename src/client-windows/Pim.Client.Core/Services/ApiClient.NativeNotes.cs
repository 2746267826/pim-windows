using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public partial class ApiClient
{
    /// <summary><c>POST /api/v1/native-notes/asr-routing/nodes/register</c>。</summary>
    public Task<NoteAsrNodeDtoApiResponse?> RegisterNativeAsrNodeAsync(
        RegisterNoteAsrNodeRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NoteAsrNodeDtoApiResponse>(
            ContractOperation.RegisterNativeAsrNode,
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-routing/nodes/{nodeId}/heartbeat</c>。</summary>
    public Task<NoteAsrNodeDtoApiResponse?> HeartbeatNativeAsrNodeAsync(
        string nodeId,
        NoteAsrNodeHeartbeatRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrNodeDtoApiResponse>(
            ContractOperation.HeartbeatNativeAsrNode,
            [("nodeId", nodeId)],
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-routing/nodes/{nodeId}/withdraw</c>（无请求体）。</summary>
    public Task<NoteAsrNodeDtoApiResponse?> WithdrawNativeAsrNodeAsync(
        string nodeId,
        CancellationToken ct = default)
        => SendAsync<NoteAsrNodeDtoApiResponse>(
            ContractOperation.WithdrawNativeAsrNode,
            [("nodeId", nodeId)],
            null,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-routing/leases/claim</c>。</summary>
    public Task<NoteAsrClaimDtoApiResponse?> ClaimNativeAsrLeaseAsync(
        ClaimNoteAsrTaskRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NoteAsrClaimDtoApiResponse>(
            ContractOperation.ClaimNativeAsrLease,
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-routing/leases/{leaseId}/renew</c>。</summary>
    public Task<NoteAsrLeaseDtoApiResponse?> RenewNativeAsrLeaseAsync(
        string leaseId,
        NoteAsrLeaseHeartbeatRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrLeaseDtoApiResponse>(
            ContractOperation.RenewNativeAsrLease,
            [("leaseId", leaseId)],
            request,
            ct);

    /// <summary>
    /// <c>GET /api/v1/native-notes/asr-routing/leases/{leaseId}/segments/{segmentIndex}/content</c>。
    /// The returned response owns a bounded, response-header-read stream and must be disposed.
    /// </summary>
    public async Task<NativeAsrSegmentDownload?> GetNativeAsrSegmentContentAsync(
        string leaseId,
        int segmentIndex,
        string leaseToken,
        long fencingToken,
        long maxContentBytes,
        CancellationToken ct = default)
    {
        if (!Guid.TryParse(leaseId, out var parsedLeaseId) || parsedLeaseId == Guid.Empty)
            throw new ArgumentException("leaseId must be a non-empty UUID", nameof(leaseId));
        if (segmentIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(segmentIndex));
        if (!Guid.TryParse(leaseToken, out var parsedLeaseToken) || parsedLeaseToken == Guid.Empty)
            throw new ArgumentException("leaseToken must be a non-empty UUID", nameof(leaseToken));
        if (fencingToken <= 0)
            throw new ArgumentOutOfRangeException(nameof(fencingToken));
        if (maxContentBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxContentBytes));

        var relativePath = ContractOperation.GetNativeAsrSegmentContent.Resolve(
            ("leaseId", parsedLeaseId.ToString("D")),
            ("segmentIndex", segmentIndex.ToString(CultureInfo.InvariantCulture)));

        var clientLease = CaptureClientLease();
        var response = await SendResponseWithAuthRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
                request.Headers.TryAddWithoutValidation(
                    "X-Pim-Lease-Token",
                    parsedLeaseToken.ToString("D"));
                request.Headers.TryAddWithoutValidation(
                    "X-Pim-Fencing-Token",
                    fencingToken.ToString(CultureInfo.InvariantCulture));
                return clientLease.Client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct);
            },
            ct,
            allowTokenRenewal: true,
            clientLease: clientLease).ConfigureAwait(false);

        try
        {
            response.EnsureSuccessStatusCode();

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(mediaType, "audio/wav", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "native ASR segment response must use audio/wav content type");
            }

            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength is > 0 && declaredLength.Value > maxContentBytes)
            {
                throw new InvalidDataException(
                    "native ASR segment declared content length exceeds the configured limit");
            }

            var headers = ParseNativeAsrSegmentHeaders(response);
            var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var bounded = new BoundedHttpResponseStream(
                content,
                response,
                maxContentBytes,
                ownsResponse: true);
            return new NativeAsrSegmentDownload(headers, bounded);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary><c>POST /api/v1/native-notes/asr-routing/leases/{attemptId}/ack</c>。</summary>
    public Task<NoteAsrAckDtoApiResponse?> AckNativeAsrAttemptAsync(
        string attemptId,
        NoteAsrAckRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrAckDtoApiResponse>(
            ContractOperation.AckNativeAsrAttempt,
            [("attemptId", attemptId)],
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/versions</c>：首次上传可用空 baseVersionId。</summary>
    public Task<NoteMaterialUploadDtoApiResponse?> BeginNoteMaterialUploadAsync(
        BeginNoteMaterialUploadRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NoteMaterialUploadDtoApiResponse>(
            ContractOperation.BeginNoteMaterialUpload,
            request,
            ct);

    /// <summary><c>GET /api/v1/native-notes/{noteId}/versions</c>。</summary>
    public Task<NoteMaterialUploadDtoIReadOnlyListApiResponse?> GetNoteMaterialVersionsAsync(
        Guid noteId,
        CancellationToken ct = default)
        => SendAsync<NoteMaterialUploadDtoIReadOnlyListApiResponse>(
            ContractOperation.GetNoteMaterialVersions,
            [("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>GET /api/v1/native-notes/versions/{versionId}</c>。</summary>
    public Task<NoteMaterialVersionDtoApiResponse?> GetNoteMaterialVersionAsync(
        Guid versionId,
        CancellationToken ct = default)
        => SendAsync<NoteMaterialVersionDtoApiResponse>(
            ContractOperation.GetNoteMaterialVersion,
            [("versionId", RequireGuid(versionId, nameof(versionId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>POST /api/v1/native-notes/versions/{versionId}/complete</c>。</summary>
    public Task<NoteMaterialUploadDtoApiResponse?> CompleteNoteMaterialUploadAsync(
        Guid versionId,
        CancellationToken ct = default)
        => SendAsync<NoteMaterialUploadDtoApiResponse>(
            ContractOperation.CompleteNoteMaterialUpload,
            [("versionId", RequireGuid(versionId, nameof(versionId)).ToString("D"))],
            null,
            ct);

    /// <summary>
    /// <c>PUT /api/v1/native-notes/versions/{versionId}/files/{fileIndex}/parts/{partIndex}</c>。
    /// 请求体是原始 application/octet-stream；调用方负责给出该分片字节的 SHA-256。
    /// </summary>
    public async Task<StringApiResponse?> UploadNoteMaterialPartAsync(
        Guid versionId,
        int fileIndex,
        int partIndex,
        string sha256,
        Stream content,
        CancellationToken ct = default)
    {
        RequireGuid(versionId, nameof(versionId));
        if (fileIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(fileIndex));
        if (partIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(partIndex));
        var digest = RequireSha256Digest(sha256, nameof(sha256));
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead || !content.CanSeek)
            throw new ArgumentException("材料分片流必须可读且可定位。", nameof(content));

        var initialPosition = content.Position;
        var relativePath = ContractOperation.UploadNoteMaterialPart.Resolve(
                ("versionId", versionId.ToString("D")),
                ("fileIndex", fileIndex.ToString(CultureInfo.InvariantCulture)),
                ("partIndex", partIndex.ToString(CultureInfo.InvariantCulture)))
            + ContractOperation.UploadNoteMaterialPart.ResolveQuery(("sha256", digest));
        var clientLease = CaptureClientLease();
        return await SendWithAuthRetryAsync<StringApiResponse>(
            () => SendNoteMaterialPartHttpAsync(
                clientLease.Client,
                relativePath,
                content,
                initialPosition,
                ct),
            ct,
            allowTokenRenewal: true,
            clientLease,
            captureNoteError: true).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>GET /api/v1/native-notes/versions/{versionId}/files/{fileIndex}</c>.
    /// The returned response owns a bounded, response-header-read stream and must be disposed.
    /// </summary>
    public async Task<NoteMaterialFileDownload?> DownloadNoteMaterialFileAsync(
        Guid versionId,
        int fileIndex,
        long maxContentBytes,
        CancellationToken ct = default)
    {
        RequireGuid(versionId, nameof(versionId));
        if (fileIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileIndex));
        }
        if (maxContentBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxContentBytes));
        }

        var relativePath = ContractOperation.DownloadNoteMaterialFile.Resolve(
            ("versionId", versionId.ToString("D")),
            ("fileIndex", fileIndex.ToString(CultureInfo.InvariantCulture)));
        var clientLease = CaptureClientLease();
        var response = await SendResponseWithAuthRetryAsync(
            () => clientLease.Client.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, relativePath),
                HttpCompletionOption.ResponseHeadersRead,
                ct),
            ct,
            allowTokenRenewal: true,
            clientLease: clientLease).ConfigureAwait(false);

        try
        {
            response.EnsureSuccessStatusCode();

            var contentType = response.Content.Headers.ContentType;
            var mediaType = contentType?.MediaType;
            if (!ContractOperation.DownloadNoteMaterialFile.ResponseMediaTypes.Any(
                    allowed => string.Equals(
                        allowed,
                        mediaType,
                        StringComparison.OrdinalIgnoreCase)
                        || allowed.Contains(';')
                            && string.Equals(
                                allowed,
                                contentType?.ToString(),
                                StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException(
                    "note material response must use a contract-declared content type");
            }

            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength is > 0 && declaredLength.Value > maxContentBytes)
            {
                throw new InvalidDataException(
                    "note material declared content length exceeds the configured limit");
            }

            var headers = ParseNoteMaterialFileHeaders(response);
            var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var bounded = new BoundedHttpResponseStream(
                content,
                response,
                maxContentBytes,
                ownsResponse: true,
                scope: "note material");
            return new NoteMaterialFileDownload(headers, bounded);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary><c>DELETE /api/v1/native-notes/versions/{versionId}/files/{fileIndex}/parts/{partIndex}</c>。</summary>
    public Task<StringApiResponse?> DeleteNoteMaterialPartAsync(
        Guid versionId,
        int fileIndex,
        int partIndex,
        CancellationToken ct = default)
        => SendAsync<StringApiResponse>(
            ContractOperation.DeleteNoteMaterialPart,
            [
                ("versionId", RequireGuid(versionId, nameof(versionId)).ToString("D")),
                ("fileIndex", fileIndex.ToString(CultureInfo.InvariantCulture)),
                ("partIndex", partIndex.ToString(CultureInfo.InvariantCulture)),
            ],
            null,
            ct);

    /// <summary><c>POST /api/v1/native-notes/versions/{versionId}/promote</c>。</summary>
    public Task<NoteMaterialUploadDtoApiResponse?> PromoteNoteMaterialVersionAsync(
        Guid versionId,
        PromoteNoteMaterialVersionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteMaterialUploadDtoApiResponse>(
            ContractOperation.PromoteNoteMaterialVersion,
            [("versionId", RequireGuid(versionId, nameof(versionId)).ToString("D"))],
            request,
            ct);

    /// <summary><c>GET /api/v1/native-notes/asr-tasks/sources</c>。</summary>
    public Task<NoteAsrSourcesDtoApiResponse?> GetNoteAsrSourcesAsync(
        int offset = 0,
        int limit = 20,
        CancellationToken ct = default)
        => SendAsync<NoteAsrSourcesDtoApiResponse>(
            ContractOperation.GetNoteAsrSources,
            null,
            null,
            ct,
            queryValues:
            [
                ("offset", offset.ToString(CultureInfo.InvariantCulture)),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
            ]);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> StartNoteAsrTaskAsync(
        StartNoteAsrRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.StartNoteAsrTask,
            request,
            ct);

    /// <summary><c>GET /api/v1/native-notes/asr-tasks</c>。</summary>
    public Task<NoteAsrTaskDtoIReadOnlyListApiResponse?> GetNoteAsrTasksAsync(
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoIReadOnlyListApiResponse>(
            ContractOperation.GetNoteAsrTasks,
            null,
            null,
            ct);

    /// <summary><c>GET /api/v1/native-notes/asr-tasks/{taskId}</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> GetNoteAsrTaskAsync(
        Guid taskId,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.GetNoteAsrTask,
            [("taskId", RequireGuid(taskId, nameof(taskId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>GET /api/v1/native-notes/asr-tasks/{taskId}/segments</c>。</summary>
    public Task<NoteAsrSegmentsDtoApiResponse?> GetNoteAsrTaskSegmentsAsync(
        Guid taskId,
        int offset = 0,
        int limit = 10,
        CancellationToken ct = default)
        => SendAsync<NoteAsrSegmentsDtoApiResponse>(
            ContractOperation.GetNoteAsrTaskSegments,
            [("taskId", RequireGuid(taskId, nameof(taskId)).ToString("D"))],
            null,
            ct,
            queryValues:
            [
                ("offset", offset.ToString(CultureInfo.InvariantCulture)),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
            ]);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/retry</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> RetryNoteAsrTaskAsync(
        Guid taskId,
        RetryNoteAsrRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.RetryNoteAsrTask,
            [("taskId", RequireGuid(taskId, nameof(taskId)).ToString("D"))],
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/segments/{segmentIndex}/retranscribe</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> RetranscribeNoteAsrSegmentAsync(
        Guid taskId,
        int segmentIndex,
        RetryNoteAsrRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.RetranscribeNoteAsrSegment,
            AsrSegmentRouteValues(taskId, segmentIndex),
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/segments/{segmentIndex}/no-content</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> MarkNoteAsrSegmentNoContentAsync(
        Guid taskId,
        int segmentIndex,
        NoteAsrSegmentDispositionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.MarkNoteAsrSegmentNoContent,
            AsrSegmentRouteValues(taskId, segmentIndex),
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/segments/{segmentIndex}/restore-no-content</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> RestoreNoteAsrSegmentNoContentAsync(
        Guid taskId,
        int segmentIndex,
        NoteAsrSegmentDispositionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.RestoreNoteAsrSegmentNoContent,
            AsrSegmentRouteValues(taskId, segmentIndex),
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/segments/{segmentIndex}/transcript</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> SaveNoteAsrSegmentTranscriptAsync(
        Guid taskId,
        int segmentIndex,
        NoteAsrSegmentTranscriptRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.SaveNoteAsrSegmentTranscript,
            AsrSegmentRouteValues(taskId, segmentIndex),
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/segments/{segmentIndex}/transcript-edit-session</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> BeginNoteAsrTranscriptEditAsync(
        Guid taskId,
        int segmentIndex,
        NoteAsrTranscriptEditSessionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.BeginNoteAsrTranscriptEdit,
            AsrSegmentRouteValues(taskId, segmentIndex),
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/segments/{segmentIndex}/transcript-edit-session/end</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> EndNoteAsrTranscriptEditAsync(
        Guid taskId,
        int segmentIndex,
        NoteAsrTranscriptEditSessionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.EndNoteAsrTranscriptEdit,
            AsrSegmentRouteValues(taskId, segmentIndex),
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/segments/{segmentIndex}/transcript-edit-session/{sessionId}/renew</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> RenewNoteAsrTranscriptEditAsync(
        Guid taskId,
        int segmentIndex,
        Guid sessionId,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.RenewNoteAsrTranscriptEdit,
            [.. AsrSegmentRouteValues(taskId, segmentIndex), ("sessionId", RequireGuid(sessionId, nameof(sessionId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>POST /api/v1/native-notes/asr-tasks/{taskId}/segments/{segmentIndex}/transcript-result</c>。</summary>
    public Task<NoteAsrTaskDtoApiResponse?> SaveNoteAsrSegmentTranscriptResultAsync(
        Guid taskId,
        int segmentIndex,
        NoteAsrSegmentResultRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteAsrTaskDtoApiResponse>(
            ContractOperation.SaveNoteAsrSegmentTranscriptResult,
            AsrSegmentRouteValues(taskId, segmentIndex),
            request,
            ct);

    private static (string Name, string Value)[] AsrSegmentRouteValues(
        Guid taskId,
        int segmentIndex)
    {
        if (segmentIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentIndex));
        }

        return
        [
            ("taskId", RequireGuid(taskId, nameof(taskId)).ToString("D")),
            ("segmentIndex", segmentIndex.ToString(CultureInfo.InvariantCulture)),
        ];
    }

    /// <summary><c>GET /api/v1/native-notes/derived-tasks/sources</c>。</summary>
    public Task<NoteAsrSourcesDtoApiResponse?> GetNoteDerivedSourcesAsync(
        int offset = 0,
        int limit = 20,
        CancellationToken ct = default)
        => SendAsync<NoteAsrSourcesDtoApiResponse>(
            ContractOperation.GetNoteDerivedSources,
            null,
            null,
            ct,
            queryValues:
            [
                ("offset", offset.ToString(CultureInfo.InvariantCulture)),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
            ]);

    /// <summary><c>GET /api/v1/native-notes/derived-tasks?noteId=</c>。</summary>
    public Task<NoteDerivedTaskDtoIReadOnlyListApiResponse?> GetNoteDerivedTasksAsync(
        Guid? noteId = null,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedTaskDtoIReadOnlyListApiResponse>(
            ContractOperation.GetNoteDerivedTasks,
            null,
            null,
            ct,
            queryValues: noteId is { } value
                ? [("noteId", RequireGuid(value, nameof(noteId)).ToString("D"))]
                : []);

    /// <summary><c>POST /api/v1/native-notes/derived-tasks</c>。</summary>
    public Task<NoteDerivedTaskDtoApiResponse?> StartNoteDerivedTaskAsync(
        StartNoteDerivedTaskRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NoteDerivedTaskDtoApiResponse>(
            ContractOperation.StartNoteDerivedTask,
            request,
            ct);

    /// <summary><c>GET /api/v1/native-notes/derived-tasks/{taskId}</c>。</summary>
    public Task<NoteDerivedTaskDtoApiResponse?> GetNoteDerivedTaskAsync(
        Guid taskId,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedTaskDtoApiResponse>(
            ContractOperation.GetNoteDerivedTask,
            [("taskId", RequireGuid(taskId, nameof(taskId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>GET /api/v1/native-notes/derived-tasks/{taskId}/steps</c>。</summary>
    public Task<NoteDerivedStepsDtoApiResponse?> GetNoteDerivedTaskStepsAsync(
        Guid taskId,
        int offset = 0,
        int limit = 10,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedStepsDtoApiResponse>(
            ContractOperation.GetNoteDerivedTaskSteps,
            [("taskId", RequireGuid(taskId, nameof(taskId)).ToString("D"))],
            null,
            ct,
            queryValues:
            [
                ("offset", offset.ToString(CultureInfo.InvariantCulture)),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
            ]);

    /// <summary><c>POST /api/v1/native-notes/derived-tasks/{taskId}/retry</c>。</summary>
    public Task<NoteDerivedTaskDtoApiResponse?> RetryNoteDerivedTaskAsync(
        Guid taskId,
        RetryNoteDerivedTaskRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedTaskDtoApiResponse>(
            ContractOperation.RetryNoteDerivedTask,
            [("taskId", RequireGuid(taskId, nameof(taskId)).ToString("D"))],
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/derived-tasks/{taskId}/stop</c>。</summary>
    public Task<NoteDerivedTaskDtoApiResponse?> StopNoteDerivedTaskAsync(
        Guid taskId,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedTaskDtoApiResponse>(
            ContractOperation.StopNoteDerivedTask,
            [("taskId", RequireGuid(taskId, nameof(taskId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>GET /api/v1/native-notes/processing?noteId=&amp;versionId=</c>。</summary>
    public Task<NoteProcessingStatusDtoApiResponse?> GetNoteProcessingStatusAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken ct = default)
        => SendAsync<NoteProcessingStatusDtoApiResponse>(
            ContractOperation.GetNoteProcessingStatus,
            null,
            null,
            ct,
            queryValues:
            [
                ("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D")),
                ("versionId", RequireGuid(versionId, nameof(versionId)).ToString("D")),
            ]);

    /// <summary><c>GET /api/v1/native-notes/{noteId}/current</c>。</summary>
    public Task<NoteMaterialVersionDtoApiResponse?> GetNativeNoteCurrentAsync(
        Guid noteId,
        CancellationToken ct = default)
        => SendAsync<NoteMaterialVersionDtoApiResponse>(
            ContractOperation.GetNativeNoteCurrent,
            [("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>GET /api/v1/native-notes/derived-artifacts?noteId=</c>。</summary>
    public Task<NoteDerivedArtifactDtoIReadOnlyListApiResponse?> GetNoteDerivedArtifactsAsync(
        Guid noteId,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedArtifactDtoIReadOnlyListApiResponse>(
            ContractOperation.GetNoteDerivedArtifacts,
            null,
            null,
            ct,
            queryValues:
            [
                ("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D")),
            ]);

    /// <summary><c>GET /api/v1/native-notes/derived-artifacts/{artifactId}</c>。</summary>
    public Task<NoteDerivedArtifactDtoApiResponse?> GetNoteDerivedArtifactAsync(
        Guid artifactId,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedArtifactDtoApiResponse>(
            ContractOperation.GetNoteDerivedArtifact,
            [("artifactId", RequireGuid(artifactId, nameof(artifactId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>GET /api/v1/native-notes/derived-artifacts/{artifactId}/versions/{versionId}</c>。</summary>
    public Task<NoteDerivedVersionDtoApiResponse?> GetNoteDerivedArtifactVersionAsync(
        Guid artifactId,
        Guid versionId,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedVersionDtoApiResponse>(
            ContractOperation.GetNoteDerivedArtifactVersion,
            [
                ("artifactId", RequireGuid(artifactId, nameof(artifactId)).ToString("D")),
                ("versionId", RequireGuid(versionId, nameof(versionId)).ToString("D")),
            ],
            null,
            ct);

    /// <summary><c>POST /api/v1/native-notes/derived-artifacts/{artifactId}/manual-revisions</c>。</summary>
    public Task<NoteDerivedMutationDtoApiResponse?> SaveNoteDerivedManualRevisionAsync(
        Guid artifactId,
        SaveNoteDerivedManualRevisionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedMutationDtoApiResponse>(
            ContractOperation.SaveNoteDerivedManualRevision,
            [("artifactId", RequireGuid(artifactId, nameof(artifactId)).ToString("D"))],
            request,
            ct);

    /// <summary><c>POST /api/v1/native-notes/derived-artifacts/{artifactId}/select</c>。</summary>
    public Task<NoteDerivedArtifactDtoApiResponse?> SelectNoteDerivedArtifactVersionAsync(
        Guid artifactId,
        SelectNoteDerivedVersionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteDerivedArtifactDtoApiResponse>(
            ContractOperation.SelectNoteDerivedArtifactVersion,
            [("artifactId", RequireGuid(artifactId, nameof(artifactId)).ToString("D"))],
            request,
            ct);

    /// <summary>列出契约批准的笔记派生任务目标目录。</summary>
    public Task<NoteDerivedDestinationsDtoApiResponse?> GetNoteDerivedDestinationsAsync(
        CancellationToken ct = default)
        => SendAsync<NoteDerivedDestinationsDtoApiResponse>(
            ContractOperation.GetNoteDerivedDestinations,
            null,
            null,
            ct);

    /// <summary>读取当前账号任务建议提取记录。</summary>
    public Task<NoteTaskSuggestionExtractionDtoApiResponse?> StartNoteTaskSuggestionExtractionAsync(
        StartNoteTaskSuggestionExtractionRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NoteTaskSuggestionExtractionDtoApiResponse>(
            ContractOperation.StartNoteTaskSuggestionExtraction,
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary>读取任务建议提取状态。</summary>
    public Task<NoteTaskSuggestionExtractionDtoApiResponse?> GetNoteTaskSuggestionExtractionAsync(
        Guid id,
        CancellationToken ct = default)
        => SendAsync<NoteTaskSuggestionExtractionDtoApiResponse>(
            ContractOperation.GetNoteTaskSuggestionExtraction,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            null,
            ct);

    /// <summary>按笔记和可选状态读取任务建议。</summary>
    public Task<NoteTaskSuggestionListDtoApiResponse?> GetNoteTaskSuggestionsAsync(
        Guid? noteId = null,
        NoteTaskSuggestionStatusDto? status = null,
        CancellationToken ct = default)
        => SendAsync<NoteTaskSuggestionListDtoApiResponse>(
            ContractOperation.GetNoteTaskSuggestions,
            null,
            null,
            ct,
            queryValues:
            [
                ("noteId", noteId is { } value
                    ? RequireGuid(value, nameof(noteId)).ToString("D")
                    : null),
                ("status", status?.ToString()),
            ]);

    /// <summary>读取单条任务建议。</summary>
    public Task<NoteTaskSuggestionDtoApiResponse?> GetNoteTaskSuggestionAsync(
        Guid id,
        CancellationToken ct = default)
        => SendAsync<NoteTaskSuggestionDtoApiResponse>(
            ContractOperation.GetNoteTaskSuggestion,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            null,
            ct);

    /// <summary>以 revision CAS 更新任务建议草稿。</summary>
    public Task<NoteTaskSuggestionDtoApiResponse?> UpdateNoteTaskSuggestionAsync(
        Guid id,
        UpdateNoteTaskSuggestionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteTaskSuggestionDtoApiResponse>(
            ContractOperation.UpdateNoteTaskSuggestion,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary>以稳定 requestId 幂等确认任务建议。</summary>
    public Task<NoteTaskSuggestionDtoApiResponse?> ConfirmNoteTaskSuggestionAsync(
        Guid id,
        ConfirmNoteTaskSuggestionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteTaskSuggestionDtoApiResponse>(
            ContractOperation.ConfirmNoteTaskSuggestion,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary>按 revision CAS 放弃任务建议。</summary>
    public Task<NoteTaskSuggestionDtoApiResponse?> DismissNoteTaskSuggestionAsync(
        Guid id,
        DismissNoteTaskSuggestionRequest request,
        CancellationToken ct = default)
        => SendAsync<NoteTaskSuggestionDtoApiResponse>(
            ContractOperation.DismissNoteTaskSuggestion,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>GET /api/v1/native-notes/directory</c>。</summary>
    public Task<NativeNoteDirectoryPageDtoApiResponse?> GetNativeNoteDirectoryAsync(
        Guid? folderId = null,
        bool includeDescendants = true,
        int offset = 0,
        int limit = 100,
        string? sort = null,
        string? cursor = null,
        CancellationToken ct = default)
    {
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit));

        return SendAsync<NativeNoteDirectoryPageDtoApiResponse>(
            ContractOperation.GetNativeNoteDirectory,
            null,
            null,
            ct,
            queryValues:
            [
                ("folderId", folderId is { } value
                    ? RequireGuid(value, nameof(folderId)).ToString("D")
                    : null),
                ("includeDescendants", includeDescendants.ToString(CultureInfo.InvariantCulture)),
                ("offset", offset.ToString(CultureInfo.InvariantCulture)),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
                ("sort", sort),
                ("cursor", cursor),
            ]);
    }

    /// <summary><c>GET /api/v1/native-notes/folders</c>。</summary>
    public Task<NativeNoteFolderDtoIReadOnlyListApiResponse?> GetNativeNoteFoldersAsync(
        CancellationToken ct = default)
        => SendAsync<NativeNoteFolderDtoIReadOnlyListApiResponse>(
            ContractOperation.GetNativeNoteFolders,
            null,
            null,
            ct);

    /// <summary><c>POST /api/v1/native-notes/folders</c>。</summary>
    public Task<NativeNoteFolderDtoApiResponse?> CreateNativeNoteFolderAsync(
        CreateNativeNoteFolderRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NativeNoteFolderDtoApiResponse>(
            ContractOperation.CreateNativeNoteFolder,
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>DELETE /api/v1/native-notes/folders/{folderId}</c>。</summary>
    public Task<NativeNoteFolderRecycleDtoApiResponse?> DeleteNativeNoteFolderAsync(
        Guid folderId,
        string expectedPreviewToken,
        CancellationToken ct = default)
        => SendAsync<NativeNoteFolderRecycleDtoApiResponse>(
            ContractOperation.DeleteNativeNoteFolder,
            [("folderId", RequireGuid(folderId, nameof(folderId)).ToString("D"))],
            null,
            ct,
            queryValues: [("expectedPreviewToken", expectedPreviewToken)]);

    /// <summary><c>PATCH /api/v1/native-notes/folders/{folderId}</c>。</summary>
    public Task<NativeNoteFolderDtoApiResponse?> RenameNativeNoteFolderAsync(
        Guid folderId,
        RenameNativeNoteFolderRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteFolderDtoApiResponse>(
            ContractOperation.RenameNativeNoteFolder,
            [("folderId", RequireGuid(folderId, nameof(folderId)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>GET /api/v1/native-notes/folders/{folderId}/delete-preview</c>。</summary>
    public Task<NativeNoteFolderDeletePreviewDtoApiResponse?> GetNativeNoteFolderDeletePreviewAsync(
        Guid folderId,
        CancellationToken ct = default)
        => SendAsync<NativeNoteFolderDeletePreviewDtoApiResponse>(
            ContractOperation.GetNativeNoteFolderDeletePreview,
            [("folderId", RequireGuid(folderId, nameof(folderId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>POST /api/v1/native-notes/folders/{folderId}/move</c>。</summary>
    public Task<NativeNoteFolderDtoApiResponse?> MoveNativeNoteFolderAsync(
        Guid folderId,
        MoveNativeNoteFolderRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteFolderDtoApiResponse>(
            ContractOperation.MoveNativeNoteFolder,
            [("folderId", RequireGuid(folderId, nameof(folderId)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>POST /api/v1/native-notes/folders/{folderId}/restore</c>。</summary>
    public Task<NativeNoteFolderRecycleDtoApiResponse?> RestoreNativeNoteFolderAsync(
        Guid folderId,
        RestoreNativeNoteFolderRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteFolderRecycleDtoApiResponse>(
            ContractOperation.RestoreNativeNoteFolder,
            [("folderId", RequireGuid(folderId, nameof(folderId)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>GET /api/v1/native-notes/folders/{folderId}/restore-preview</c>。</summary>
    public Task<NativeNoteFolderRestorePreviewDtoApiResponse?> GetNativeNoteFolderRestorePreviewAsync(
        Guid folderId,
        DateTimeOffset expectedDeletedAt,
        CancellationToken ct = default)
        => SendAsync<NativeNoteFolderRestorePreviewDtoApiResponse>(
            ContractOperation.GetNativeNoteFolderRestorePreview,
            [("folderId", RequireGuid(folderId, nameof(folderId)).ToString("D"))],
            null,
            ct,
            queryValues: [("expectedDeletedAt", expectedDeletedAt.ToString("O", CultureInfo.InvariantCulture))]);

    /// <summary><c>GET /api/v1/native-notes/tags</c>。</summary>
    public Task<NativeNoteTagDtoIReadOnlyListApiResponse?> GetNativeNoteTagsAsync(
        CancellationToken ct = default)
        => SendAsync<NativeNoteTagDtoIReadOnlyListApiResponse>(
            ContractOperation.GetNativeNoteTags,
            null,
            null,
            ct);

    /// <summary><c>DELETE /api/v1/native-notes/tags/{tagId}</c>。</summary>
    public Task<NativeNoteTagRecycleDtoApiResponse?> DeleteNativeNoteTagAsync(
        Guid tagId,
        CancellationToken ct = default)
        => SendAsync<NativeNoteTagRecycleDtoApiResponse>(
            ContractOperation.DeleteNativeNoteTag,
            [("tagId", RequireGuid(tagId, nameof(tagId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>PATCH /api/v1/native-notes/tags/{tagId}</c>。</summary>
    public Task<NativeNoteTagDtoApiResponse?> RenameNativeNoteTagAsync(
        Guid tagId,
        RenameNativeNoteTagRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteTagDtoApiResponse>(
            ContractOperation.RenameNativeNoteTag,
            [("tagId", RequireGuid(tagId, nameof(tagId)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>GET /api/v1/native-notes/tags/{tagId}/directory</c>。</summary>
    public Task<NativeNoteTagBrowsePageDtoApiResponse?> GetNativeNoteTagDirectoryAsync(
        Guid tagId,
        int offset = 0,
        int limit = 100,
        string? sort = null,
        string? cursor = null,
        CancellationToken ct = default)
    {
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit));

        return SendAsync<NativeNoteTagBrowsePageDtoApiResponse>(
            ContractOperation.GetNativeNoteTagDirectory,
            [("tagId", RequireGuid(tagId, nameof(tagId)).ToString("D"))],
            null,
            ct,
            queryValues:
            [
                ("offset", offset.ToString(CultureInfo.InvariantCulture)),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
                ("sort", sort),
                ("cursor", cursor),
            ]);
    }

    /// <summary><c>GET /api/v1/native-notes/tags/{tagId}/rename-preview</c>。</summary>
    public Task<NativeNoteTagRenamePreviewDtoApiResponse?> GetNativeNoteTagRenamePreviewAsync(
        Guid tagId,
        string name,
        CancellationToken ct = default)
        => SendAsync<NativeNoteTagRenamePreviewDtoApiResponse>(
            ContractOperation.GetNativeNoteTagRenamePreview,
            [("tagId", RequireGuid(tagId, nameof(tagId)).ToString("D"))],
            null,
            ct,
            queryValues: [("name", name)]);

    /// <summary><c>GET /api/v1/native-notes/tags/{tagId}/restore-preview</c>。</summary>
    public Task<NativeNoteTagRestorePreviewDtoApiResponse?> GetNativeNoteTagRestorePreviewAsync(
        Guid tagId,
        DateTimeOffset expectedDeletedAt,
        CancellationToken ct = default)
        => SendAsync<NativeNoteTagRestorePreviewDtoApiResponse>(
            ContractOperation.GetNativeNoteTagRestorePreview,
            [("tagId", RequireGuid(tagId, nameof(tagId)).ToString("D"))],
            null,
            ct,
            queryValues: [("expectedDeletedAt", expectedDeletedAt.ToString("O", CultureInfo.InvariantCulture))]);

    /// <summary><c>DELETE /api/v1/native-notes/{noteId}</c>。</summary>
    public Task<NativeNoteDeletedItemApiResponse?> DeleteNativeNoteAsync(
        Guid noteId,
        CancellationToken ct = default)
        => SendAsync<NativeNoteDeletedItemApiResponse>(
            ContractOperation.DeleteNativeNote,
            [("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>PUT /api/v1/native-notes/{noteId}/folder</c>。</summary>
    public Task<NativeNoteFolderAssignmentDtoApiResponse?> MoveNativeNoteToFolderAsync(
        Guid noteId,
        MoveNativeNoteToFolderRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteFolderAssignmentDtoApiResponse>(
            ContractOperation.MoveNativeNoteToFolder,
            [("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>GET /api/v1/native-notes/{noteId}/tags</c>。</summary>
    public Task<NativeNoteTagAssignmentDtoApiResponse?> GetNativeNoteTagsForNoteAsync(
        Guid noteId,
        CancellationToken ct = default)
        => SendAsync<NativeNoteTagAssignmentDtoApiResponse>(
            ContractOperation.GetNativeNoteTagsForNote,
            [("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>PUT /api/v1/native-notes/{noteId}/tags</c>。</summary>
    public Task<NativeNoteTagAssignmentDtoApiResponse?> SetNativeNoteTagsAsync(
        Guid noteId,
        SetNativeNoteTagsRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteTagAssignmentDtoApiResponse>(
            ContractOperation.SetNativeNoteTags,
            [("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>PUT /api/v1/native-notes/{noteId}/recording-lease</c>。</summary>
    public Task<NativeNoteRecordingLeaseDtoApiResponse?> SetNativeNoteRecordingLeaseAsync(
        Guid noteId,
        SetNativeNoteRecordingLeaseRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteRecordingLeaseDtoApiResponse>(
            ContractOperation.SetNativeNoteRecordingLease,
            [("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D"))],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>GET /api/v1/native-notes/{noteId}/recordings/{recordingId}/markers</c>。</summary>
    public Task<NativeNoteRecordingMarkersDtoApiResponse?> GetNativeNoteRecordingMarkersAsync(
        Guid noteId,
        Guid recordingId,
        CancellationToken ct = default)
        => SendAsync<NativeNoteRecordingMarkersDtoApiResponse>(
            ContractOperation.GetNativeNoteRecordingMarkers,
            [
                ("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D")),
                ("recordingId", RequireGuid(recordingId, nameof(recordingId)).ToString("D")),
            ],
            null,
            ct);

    /// <summary><c>POST /api/v1/native-notes/{noteId}/recordings/{recordingId}/markers</c>。</summary>
    public Task<NativeNoteRecordingMarkerDtoApiResponse?> CreateNativeNoteRecordingMarkerAsync(
        Guid noteId,
        Guid recordingId,
        CreateNativeNoteRecordingMarkerRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteRecordingMarkerDtoApiResponse>(
            ContractOperation.CreateNativeNoteRecordingMarker,
            [
                ("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D")),
                ("recordingId", RequireGuid(recordingId, nameof(recordingId)).ToString("D")),
            ],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>PUT /api/v1/native-notes/{noteId}/recordings/{recordingId}/markers/{markerId}</c>。</summary>
    public Task<NativeNoteRecordingMarkerDtoApiResponse?> UpdateNativeNoteRecordingMarkerAsync(
        Guid noteId,
        Guid recordingId,
        Guid markerId,
        UpdateNativeNoteRecordingMarkerRequest request,
        CancellationToken ct = default)
        => SendAsync<NativeNoteRecordingMarkerDtoApiResponse>(
            ContractOperation.UpdateNativeNoteRecordingMarker,
            [
                ("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D")),
                ("recordingId", RequireGuid(recordingId, nameof(recordingId)).ToString("D")),
                ("markerId", RequireGuid(markerId, nameof(markerId)).ToString("D")),
            ],
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>DELETE /api/v1/native-notes/{noteId}/recordings/{recordingId}/markers/{markerId}</c>。</summary>
    public Task<StringApiResponse?> DeleteNativeNoteRecordingMarkerAsync(
        Guid noteId,
        Guid recordingId,
        Guid markerId,
        CancellationToken ct = default)
        => SendAsync<StringApiResponse>(
            ContractOperation.DeleteNativeNoteRecordingMarker,
            [
                ("noteId", RequireGuid(noteId, nameof(noteId)).ToString("D")),
                ("recordingId", RequireGuid(recordingId, nameof(recordingId)).ToString("D")),
                ("markerId", RequireGuid(markerId, nameof(markerId)).ToString("D")),
            ],
            null,
            ct);
}
