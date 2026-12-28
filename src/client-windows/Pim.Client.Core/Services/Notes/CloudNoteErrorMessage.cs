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
        if (status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
        {
            return "服务器暂时繁忙，请稍后重试。";
        }
        if (status is { } serverStatus && (int)serverStatus >= 500)
        {
            return "服务器暂时无法处理请求，请稍后重试。";
        }
        if (status == HttpStatusCode.NotFound)
        {
            return "服务器上的内容不存在或已变化，请刷新后重试。";
        }
        if (status == HttpStatusCode.Conflict)
        {
            return "服务器内容已变化，请刷新后重试。";
        }
        if (status is not null)
        {
            return "云端请求未完成，请检查内容后重试。";
        }

        var cause = exception.GetBaseException();
        if (cause is UnauthorizedAccessException)
        {
            return "本机文件访问权限不足，请检查权限后重试。";
        }
        if (cause is FileNotFoundException)
        {
            return "所需本机文件未找到，请重新读取或导入。";
        }
        if (cause is InvalidDataException)
        {
            return "本机材料未通过校验，请重新读取或导入。";
        }
        if (cause is IOException)
        {
            return "本机文件读写未完成，请检查磁盘空间后重试。";
        }
        if (cause is HttpRequestException)
        {
            return "网络不可达，请检查服务器地址与网络连接。";
        }
        if (cause is OperationCanceledException)
        {
            return "操作已取消。";
        }

        return "云端请求未完成，请稍后重试。";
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
