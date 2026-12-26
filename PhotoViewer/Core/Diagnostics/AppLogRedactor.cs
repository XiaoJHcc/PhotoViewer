using System;
using System.Collections.Generic;
using System.Globalization;

namespace PhotoViewer.Core.Diagnostics;

/// <summary>
/// ARCH-07：保留结构化事件的固定模板和安全类型，格式化交由 ILogger 完成。
/// 自由文本无法与照片名可靠区分，正式模式不调用其 formatter 或任意对象的 ToString。
/// </summary>
internal static class AppLogRedactor
{
    private const string Redacted = "<redacted>";

    internal static (string Template, object?[] Arguments) Sanitize<TState>(TState state, Exception? exception)
    {
        var template = Redacted;
        object?[] arguments = [];
        // Microsoft.Extensions.Logging 的结构化状态在末项提供 {OriginalFormat}。
        // 只有模板没有参数时，无法区分插值后的文本和常量消息。
        if (state is IReadOnlyList<KeyValuePair<string, object?>> { Count: > 1 } fields
            && fields[^1] is { Key: "{OriginalFormat}", Value: string format })
        {
            template = format;
            arguments = new object?[fields.Count - 1];
            for (var i = 0; i < arguments.Length; i++)
            {
                var value = fields[i].Value;
                arguments[i] = value switch
                {
                    null or bool or byte or sbyte or short or ushort or int or uint or long or ulong
                        or float or double or decimal or Enum or TimeSpan => value,
                    _ => Redacted,
                };
            }
        }

        if (exception is not null)
        {
            var errors = new List<string>();
            AppendErrors(exception, errors, depth: 0);
            template += " | ex={ExceptionChain}";
            Array.Resize(ref arguments, arguments.Length + 1);
            arguments[^1] = string.Join(" <- ", errors);
        }

        return (template, arguments);
    }

    private static void AppendErrors(Exception exception, List<string> errors, int depth)
    {
        if (depth >= 8 || errors.Count >= 32) return;
        var code = exception.Data["pv.error_code"] is Enum error
            ? error.ToString()
            : "0x" + exception.HResult.ToString("X8", CultureInfo.InvariantCulture);
        errors.Add(exception.GetType().Name + "(" + code + ")");

        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (errors.Count >= 32) break;
                AppendErrors(inner, errors, depth + 1);
            }
        }
        else if (exception.InnerException is { } nested)
        {
            AppendErrors(nested, errors, depth + 1);
        }
    }
}
