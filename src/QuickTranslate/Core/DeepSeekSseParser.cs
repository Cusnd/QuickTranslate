using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace QuickTranslate.Core;

internal static class DeepSeekSseParser
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    public static async IAsyncEnumerable<string> ReadAsync(TextReader reader,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        string? firstLine = null;
        StringBuilder? multiline = null;
        while (true)
        {
            string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line != null && line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (firstLine == null)
                    firstLine = line;
                else
                {
                    multiline ??= new StringBuilder().Append(DataPart(firstLine));
                    multiline.Append('\n').Append(DataPart(line));
                }
                continue;
            }
            if (line is { Length: > 0 }) continue; // Comments and SSE metadata.

            if (firstLine != null)
            {
                // Keep the original line and take its span only inside synchronous code.
                string payload = multiline?.ToString() ?? firstLine;
                int offset = multiline == null ? 5 : 0;
                firstLine = null;
                multiline = null;
                if (payload.AsSpan(offset).Trim().SequenceEqual("[DONE]")) yield break;
                if (line != null && Extract(payload.AsSpan(offset)) is string chunk) yield return chunk;
            }
            if (line == null) throw new InvalidDataException("翻译连接提前结束，请重试。");
        }
    }

    private static ReadOnlySpan<char> DataPart(string line) => line.AsSpan(5).TrimStart(' ');

    private static string? Extract(ReadOnlySpan<char> payload)
    {
        int capacity = Utf8.GetMaxByteCount(payload.Length);
        byte[]? rented = null;
        Span<byte> utf8 = capacity <= 1024 ? stackalloc byte[capacity] :
            (rented = ArrayPool<byte>.Shared.Rent(capacity));
        int written = capacity;
        try
        {
            written = Utf8.GetBytes(payload, utf8);
            var json = new Utf8JsonReader(utf8[..written]);
            json.Read();
            bool error = false, incomplete = false;
            string? content = null;
            if (json.TokenType == JsonTokenType.StartObject)
            {
                while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
                {
                    bool choices = json.ValueTextEquals("choices"u8);
                    error |= json.ValueTextEquals("error"u8);
                    json.Read();
                    if (choices)
                        (content, incomplete) = ReadChoices(ref json);
                    else
                        json.Skip();
                }
            }
            else json.Skip();

            // Validate the entire document before reporting a service error or yielding a chunk.
            json.Read();
            if (error) throw new InvalidDataException("翻译服务返回错误，请重试。");
            if (incomplete) throw new InvalidDataException("译文未完整生成，请重试。");
            return content;
        }
        catch (JsonException) { throw new InvalidDataException("翻译数据损坏，请重试。"); }
        finally
        {
            if (rented != null)
            {
                utf8[..written].Clear();
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static (string? Content, bool Incomplete) ReadChoices(ref Utf8JsonReader json)
    {
        if (json.TokenType != JsonTokenType.StartArray)
        {
            json.Skip();
            return default;
        }
        json.Read();
        if (json.TokenType == JsonTokenType.EndArray) return default;

        string? content = null;
        bool incomplete = false;
        if (json.TokenType == JsonTokenType.StartObject)
        {
            while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
            {
                bool delta = json.ValueTextEquals("delta"u8);
                bool reason = json.ValueTextEquals("finish_reason"u8);
                json.Read();
                if (delta)
                    content = ReadDelta(ref json);
                else
                {
                    if (reason)
                        incomplete = json.TokenType == JsonTokenType.String && !json.ValueTextEquals("stop"u8);
                    json.Skip();
                }
            }
        }
        else json.Skip();

        // Additional choices are valid JSON, but only the first choice is translated.
        while (json.Read() && json.TokenType != JsonTokenType.EndArray) json.Skip();
        return (content, incomplete);
    }

    private static string? ReadDelta(ref Utf8JsonReader json)
    {
        string? content = null;
        if (json.TokenType != JsonTokenType.StartObject)
        {
            json.Skip();
            return null;
        }
        while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
        {
            bool isContent = json.ValueTextEquals("content"u8);
            json.Read();
            if (isContent)
                content = json.TokenType == JsonTokenType.String && !json.ValueSpan.IsEmpty ? json.GetString() : null;
            json.Skip();
        }
        return content;
    }
}
