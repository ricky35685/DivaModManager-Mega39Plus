using System;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DivaModManager
{
    internal static class UserErrorMessage
    {
        // A CJK character in a file name is not evidence of a localized error.
        // Keep actionable domain messages, not raw HTTP responses or stack traces.
        private static bool IsChineseUserMessage(string message)
        {
            if (String.IsNullOrWhiteSpace(message) || message.Contains("\n   at ", StringComparison.Ordinal))
                return false;
            var text = Regex.Replace(message, @"(?:[A-Za-z]:\\|\\\\|https?://)[^ \t\r\n""'，。；：]+", "");
            if (!Regex.IsMatch(text, @"[\u3400-\u9fff]"))
                return false;
            return !Regex.IsMatch(text, @"\b(?:[A-Za-z]{2,}[ \t]+){3}[A-Za-z]{2,}\b");
        }

        internal static string From(Exception exception)
        {
            if (exception == null)
                return "发生未知错误。";
            if (exception is AggregateException group && group.InnerExceptions.Count == 1)
                return From(group.InnerExceptions[0]);
            if (exception is HttpRequestException http)
                return NetworkMessage(http);
            var message = exception.Message?.Trim();
            if (IsChineseUserMessage(message))
                return message;

            return exception switch
            {
                OperationCanceledException { InnerException: TimeoutException } or TimeoutException =>
                    "请求超时，请检查网络连接后重试。",
                OperationCanceledException => "操作已取消。",
                UnauthorizedAccessException or System.Security.SecurityException =>
                    "没有权限访问所需的文件或目录。请检查权限后重试。",
                FileNotFoundException missing when !String.IsNullOrWhiteSpace(missing.FileName) =>
                    $"找不到所需文件：{missing.FileName}",
                FileNotFoundException => "找不到所需文件。",
                DirectoryNotFoundException => "找不到所需目录。",
                PathTooLongException => "文件或目录路径过长。",
                JsonException => "数据格式无效或内容不完整。",
                InvalidDataException or EndOfStreamException => "文件数据格式无效或文件已损坏。",
                IOException { HResult: unchecked((int)0x80070070) } => "磁盘空间不足，请清理空间后重试。",
                IOException => "文件读写失败。请确认文件未被其他程序占用，并检查路径与权限。",
                UriFormatException => "链接格式不正确，请检查地址。",
                ArgumentException or FormatException => "参数或文件路径无效。",
                NotSupportedException => "当前文件或数据格式不受支持。",
                Win32Exception => "系统未能完成操作。请检查程序路径、权限和文件关联。",
                _ => $"操作未完成，请重试。错误代码 0x{exception.HResult:X8}。"
            };
        }

        private static string NetworkMessage(HttpRequestException error) => error.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "没有访问权限，请检查分享设置或登录要求。",
            HttpStatusCode.NotFound or HttpStatusCode.Gone => "页面或文件已移除，请检查链接。",
            HttpStatusCode.TooManyRequests => "请求过于频繁或已达到下载限额，请稍后重试。",
            HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout => "连接超时，请稍后重试。",
            HttpStatusCode status when (int)status >= 500 => $"服务器暂时不可用（HTTP {(int)status}）。请稍后重试。",
            HttpStatusCode status => $"请求未成功（HTTP {(int)status}），请检查链接后重试。",
            _ when IsChineseUserMessage(error.Message) => error.Message.Trim(),
            _ => "连接失败，请检查网络或代理设置后重试。"
        };
    }
}
