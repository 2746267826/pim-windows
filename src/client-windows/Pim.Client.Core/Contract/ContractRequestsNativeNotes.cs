namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) ClaimNativeAsrLease = ("POST", "/api/v1/native-notes/asr-routing/leases/claim");
    internal static readonly (string Method, string Path) AckNativeAsrAttempt = ("POST", "/api/v1/native-notes/asr-routing/leases/{attemptId}/ack");
    internal static readonly (string Method, string Path) RenewNativeAsrLease = ("POST", "/api/v1/native-notes/asr-routing/leases/{leaseId}/renew");
    internal static readonly (string Method, string Path) GetNativeAsrSegmentContent = ("GET", "/api/v1/native-notes/asr-routing/leases/{leaseId}/segments/{segmentIndex}/content");
    internal static readonly (string Method, string Path) RegisterNativeAsrNode = ("POST", "/api/v1/native-notes/asr-routing/nodes/register");
    internal static readonly (string Method, string Path) HeartbeatNativeAsrNode = ("POST", "/api/v1/native-notes/asr-routing/nodes/{nodeId}/heartbeat");
    internal static readonly (string Method, string Path) WithdrawNativeAsrNode = ("POST", "/api/v1/native-notes/asr-routing/nodes/{nodeId}/withdraw");
    internal static readonly (string Method, string Path) GetNoteAsrTasks = ("GET", "/api/v1/native-notes/asr-tasks");
    internal static readonly (string Method, string Path) StartNoteAsrTask = ("POST", "/api/v1/native-notes/asr-tasks");
    internal static readonly (string Method, string Path) GetNoteAsrSources = ("GET", "/api/v1/native-notes/asr-tasks/sources");
    internal static readonly (string Method, string Path) GetNoteAsrTask = ("GET", "/api/v1/native-notes/asr-tasks/{taskId}");
    internal static readonly (string Method, string Path) GetNoteAsrTaskSegments = ("GET", "/api/v1/native-notes/asr-tasks/{taskId}/segments");
    internal static readonly (string Method, string Path) RetryNoteAsrTask = ("POST", "/api/v1/native-notes/asr-tasks/{taskId}/retry");
    internal static readonly (string Method, string Path) GetNoteDerivedArtifacts = ("GET", "/api/v1/native-notes/derived-artifacts");
    internal static readonly (string Method, string Path) GetNoteDerivedArtifact = ("GET", "/api/v1/native-notes/derived-artifacts/{artifactId}");
    internal static readonly (string Method, string Path) SaveNoteDerivedManualRevision = ("POST", "/api/v1/native-notes/derived-artifacts/{artifactId}/manual-revisions");
    internal static readonly (string Method, string Path) SelectNoteDerivedArtifactVersion = ("POST", "/api/v1/native-notes/derived-artifacts/{artifactId}/select");
    internal static readonly (string Method, string Path) GetNoteDerivedArtifactVersion = ("GET", "/api/v1/native-notes/derived-artifacts/{artifactId}/versions/{versionId}");
    internal static readonly (string Method, string Path) GetNoteDerivedTasks = ("GET", "/api/v1/native-notes/derived-tasks");
    internal static readonly (string Method, string Path) StartNoteDerivedTask = ("POST", "/api/v1/native-notes/derived-tasks");
    internal static readonly (string Method, string Path) GetNoteDerivedDestinations = ("GET", "/api/v1/native-notes/derived-tasks/destinations");
    internal static readonly (string Method, string Path) GetNoteDerivedSources = ("GET", "/api/v1/native-notes/derived-tasks/sources");
    internal static readonly (string Method, string Path) GetNoteDerivedTask = ("GET", "/api/v1/native-notes/derived-tasks/{taskId}");
    internal static readonly (string Method, string Path) RetryNoteDerivedTask = ("POST", "/api/v1/native-notes/derived-tasks/{taskId}/retry");
    internal static readonly (string Method, string Path) GetNoteDerivedTaskSteps = ("GET", "/api/v1/native-notes/derived-tasks/{taskId}/steps");
    internal static readonly (string Method, string Path) StopNoteDerivedTask = ("POST", "/api/v1/native-notes/derived-tasks/{taskId}/stop");
    internal static readonly (string Method, string Path) GetNoteProcessingStatus = ("GET", "/api/v1/native-notes/processing");
    internal static readonly (string Method, string Path) GetNoteTaskSuggestions = ("GET", "/api/v1/native-notes/task-suggestions");
    internal static readonly (string Method, string Path) StartNoteTaskSuggestionExtraction = ("POST", "/api/v1/native-notes/task-suggestions/extractions");
    internal static readonly (string Method, string Path) GetNoteTaskSuggestionExtraction = ("GET", "/api/v1/native-notes/task-suggestions/extractions/{id}");
    internal static readonly (string Method, string Path) GetNoteTaskSuggestion = ("GET", "/api/v1/native-notes/task-suggestions/{id}");
    internal static readonly (string Method, string Path) UpdateNoteTaskSuggestion = ("PUT", "/api/v1/native-notes/task-suggestions/{id}");
    internal static readonly (string Method, string Path) ConfirmNoteTaskSuggestion = ("POST", "/api/v1/native-notes/task-suggestions/{id}/confirm");
    internal static readonly (string Method, string Path) DismissNoteTaskSuggestion = ("POST", "/api/v1/native-notes/task-suggestions/{id}/dismiss");
    internal static readonly (string Method, string Path) BeginNoteMaterialUpload = ("POST", "/api/v1/native-notes/versions");
    internal static readonly (string Method, string Path) GetNoteMaterialVersion = ("GET", "/api/v1/native-notes/versions/{versionId}");
    internal static readonly (string Method, string Path) CompleteNoteMaterialUpload = ("POST", "/api/v1/native-notes/versions/{versionId}/complete");
    internal static readonly (string Method, string Path) DownloadNoteMaterialFile = ("GET", "/api/v1/native-notes/versions/{versionId}/files/{fileIndex}");
    internal static readonly (string Method, string Path) DeleteNoteMaterialPart = ("DELETE", "/api/v1/native-notes/versions/{versionId}/files/{fileIndex}/parts/{partIndex}");
    internal static readonly (string Method, string Path) UploadNoteMaterialPart = ("PUT", "/api/v1/native-notes/versions/{versionId}/files/{fileIndex}/parts/{partIndex}");
    internal static readonly (string Method, string Path) PromoteNoteMaterialVersion = ("POST", "/api/v1/native-notes/versions/{versionId}/promote");
    internal static readonly (string Method, string Path) GetNativeNoteCurrent = ("GET", "/api/v1/native-notes/{noteId}/current");
    internal static readonly (string Method, string Path) GetNoteMaterialVersions = ("GET", "/api/v1/native-notes/{noteId}/versions");
}
