namespace Pim.Client.App.Services;

internal sealed record DiagnosticExportResult(
    bool Success,
    string ZipPath,
    string? Error);

/// <summary>
/// RED 占位实现：让新增用例能够编译并按名称执行，完整实现随后提交。
/// </summary>
internal sealed class DiagnosticExportService
{
    public Task<DiagnosticExportResult> ExportAsync(
        string outputDirectory,
        IReadOnlyList<string>? memoryDumpPaths = null,
        CancellationToken cancellationToken = default)
        => throw new NotImplementedException("diagnostic export is not implemented yet");

    internal static string SanitizeServerAddress(string? value) => value ?? string.Empty;

    internal static string RedactJson(string json, bool indented = false) => json;
}
