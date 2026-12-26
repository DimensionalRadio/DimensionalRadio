using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace DimensionalRadio.Core;

/// <summary>
/// 把常见的英文底层异常翻成简短中文提示，保留原本就已经是中文的业务提示。
/// 日志里仍应记录完整异常对象，这里只用于面向用户的界面文案。
/// </summary>
public static class FriendlyError
{
    public static string Format(Exception exception, string? fallback = null)
    {
        var current = Unwrap(exception);
        if (ContainsChinese(current.Message)) return current.Message.Trim();

        return current switch
        {
            HttpRequestException http => FormatHttp(http),
            TaskCanceledException or TimeoutException => "请求超时，请稍后重试",
            UnauthorizedAccessException => "没有访问权限，请检查文件或目录权限",
            FileNotFoundException => "找不到指定文件",
            DirectoryNotFoundException => "找不到指定目录",
            IOException io => FormatIo(io),
            JsonException => "数据格式解析失败",
            InvalidDataException => "文件已损坏或格式不受支持",
            CryptographicException => "签名或校验失败",
            _ => string.IsNullOrWhiteSpace(fallback) ? "操作失败，详情请查看日志" : fallback
        };
    }

    private static Exception Unwrap(Exception exception)
    {
        while (true)
        {
            if (exception is AggregateException agg && agg.InnerExceptions.Count == 1)
            {
                exception = agg.InnerExceptions[0];
                continue;
            }
            if (exception is TargetInvocationException tie && tie.InnerException is not null)
            {
                exception = tie.InnerException;
                continue;
            }
            return exception;
        }
    }

    private static bool ContainsChinese(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var ch in text)
        {
            if (ch is >= '\u4e00' and <= '\u9fff')
                return true;
        }
        return false;
    }

    private static string FormatHttp(HttpRequestException exception)
    {
        return exception.StatusCode switch
        {
            HttpStatusCode.Forbidden => "网络请求被拒绝（403）",
            HttpStatusCode.NotFound => "请求的资源不存在（404）",
            HttpStatusCode.TooManyRequests => "请求过于频繁（429），请稍后再试",
            { } code when (int)code >= 500 => $"服务器暂时异常（{(int)code}），请稍后重试",
            _ => "网络连接失败，请检查网络或代理设置"
        };
    }

    private static string FormatIo(IOException exception)
    {
        var code = exception.HResult;
        return code switch
        {
            unchecked((int)0x80070020) or unchecked((int)0x80070021) => "文件正被其他程序占用，请关闭后重试",
            unchecked((int)0x80070070) => "磁盘空间不足",
            _ => "文件读写失败，请检查路径或磁盘状态"
        };
    }
}
