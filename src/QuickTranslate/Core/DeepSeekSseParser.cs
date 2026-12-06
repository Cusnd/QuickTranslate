using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace QuickTranslate.Core;

internal static class DeepSeekSseParser
{
    public static async IAsyncEnumerable<string> ReadAsync(TextReader reader,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is string line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data.Append(line.AsSpan(5).TrimStart(' '));
                data.Append('\n');
                continue;
            }
            if (line.Length != 0 || data.Length == 0) continue;
            string payload = data.ToString();
            data.Clear();
            if (payload.Trim() == "[DONE]") yield break;
            if (Extract(payload) is string chunk) yield return chunk;
        }
        if (data.ToString().Trim() == "[DONE]") yield break;
        throw new InvalidDataException("翻译连接提前结束，请重试。");
    }

    private static string? Extract(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out _)) throw new InvalidDataException("翻译服务返回错误，请重试。");
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object) return null;
            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String &&
                reason.GetString() is not (null or "stop"))
                throw new InvalidDataException("译文未完整生成，请重试。");
            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object &&
                delta.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String &&
                text.GetString() is { Length: > 0 } content) return content;
        }
        catch (JsonException) { throw new InvalidDataException("翻译数据损坏，请重试。"); }
        return null;
    }
}
