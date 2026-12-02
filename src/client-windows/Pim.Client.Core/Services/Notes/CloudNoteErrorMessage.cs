using System.Net;

namespace Pim.Client.Core.Services.Notes;

/// <summary>Maps API failures to honest, user-facing Simplified Chinese text.</summary>
public static class CloudNoteErrorMessage
{
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var status = ResolveStatusCode(exception);
        if (status == HttpStatusCode.Unauthorized)
        {
            return "登录状态已失效，请重新登录后重试。";
        }
        if (status == HttpStatusCode.Forbidden)
        {
            return "当前账号没有访问这篇笔记或服务器的权限，请换用有权限的账号。";
        }
        if (exception is TaskCanceledException or TimeoutException)
        {
            return "请求超时，请检查网络后重试。";
        }
        if (exception is NoteApiResponseException response)
        {
            var detail = NoteProcessingStatusView.SanitizeUserVisibleText(response.Reason);
            var statusText = $"HTTP {(int)response.StatusCode!.Value}";
            var codeText = response.Code is { } code ? $" · 错误码 {code}" : string.Empty;
            return string.IsNullOrEmpty(detail) ? statusText + codeText : $"{detail}（{statusText}{codeText}）";
        }
        if (exception is HttpRequestException)
        {
            return "网络不可达，请检查服务器地址与网络连接。";
        }

        var message = NoteProcessingStatusView.SanitizeUserVisibleText(exception.Message);
        if (string.IsNullOrWhiteSpace(message))
        {
            return "服务端请求失败，请重试。";
        }

        return message.Length <= 140 ? message : message[..140] + "…";
    }

    private static HttpStatusCode? ResolveStatusCode(Exception exception)
    {
        if (exception is HttpRequestException { StatusCode: { } status })
        {
            return status;
        }

        return exception.InnerException is HttpRequestException { StatusCode: { } innerStatus }
            ? innerStatus
            : null;
    }
}
