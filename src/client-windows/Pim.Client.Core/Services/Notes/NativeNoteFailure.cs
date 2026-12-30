using System.Net;
using System.Net.Http;
using System.Text;

namespace Pim.Client.Core.Services.Notes;

/// <summary>
/// Produces a user-safe summary and a separate diagnostic trace for a note failure.
/// </summary>
public static class NativeNoteFailure
{
    public static string Describe(
        string operation,
        Exception exception,
        Guid? noteId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(exception);
        _ = noteId;
        return $"{operation.Trim().TrimEnd('。')}。{DescribeCause(exception)}";
    }

    public static string Details(
        string operation,
        Exception exception,
        Guid? noteId = null,
        DateTimeOffset? occurredAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(exception);
        var builder = new StringBuilder();
        builder.AppendLine(Describe(operation, exception, noteId));
        if (noteId is { } id && id != Guid.Empty)
        {
            builder.Append("笔记 ID：").AppendLine(id.ToString("D"));
        }

        builder.Append("发生时间：")
            .AppendLine((occurredAt ?? DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm:ss zzz"));
        builder.AppendLine("异常堆栈：");
        builder.Append(exception);
        return builder.ToString().TrimEnd();
    }

    private static string DescribeCause(Exception exception)
        => exception.GetBaseException() switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                => "登录状态已失效，请重新登录。",
            HttpRequestException { StatusCode: HttpStatusCode.Forbidden }
                => "当前账号无权完成此操作。",
            HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests }
                => "服务器暂时繁忙，请稍后重试。",
            HttpRequestException { StatusCode: { } status } when (int)status >= 500
                => "服务器暂时无法处理请求，请稍后重试。",
            HttpRequestException
                => "网络连接或服务器响应暂不可用，请稍后重试。",
            TimeoutException
                => "操作超时，请重试。",
            UnauthorizedAccessException
                => "文件访问权限不足，请检查权限后重试。",
            FileNotFoundException
                => "所需文件未找到，请检查材料后重试。",
            InvalidDataException
                => "材料未通过校验，请重新读取或导入。",
            IOException
                => "本机文件读写未完成，请检查磁盘空间后重试。",
            OperationCanceledException
                => "操作已取消。",
            _
                => "请重试。若问题持续，请联系管理员。",
        };
}
