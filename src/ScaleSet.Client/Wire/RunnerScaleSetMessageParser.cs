using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ScaleSet.Client;

/// <summary>Parses the queue envelope and the JSON document encoded in its body string.</summary>
public static class RunnerScaleSetMessageParser
{
    /// <summary>Parses one runner scale set queue response.</summary>
    /// <param name="responseJson">The outer JSON response.</param>
    /// <returns>The parsed queue message and recognized job messages.</returns>
    /// <exception cref="JsonException">The response or a known message is malformed.</exception>
    /// <exception cref="NotSupportedException">The outer message type is unsupported.</exception>
    public static RunnerScaleSetMessage Parse(string responseJson)
    {
        ArgumentNullException.ThrowIfNull(responseJson);
        var json = responseJson.Length > 0 && responseJson[0] == '\uFEFF'
            ? responseJson[1..]
            : responseJson;

        using var document = JsonDocument.Parse(json);
        return ParseEnvelope(document.RootElement);
    }

    /// <summary>Parses one UTF-8 runner scale set queue response.</summary>
    /// <param name="responseJson">The UTF-8 encoded outer JSON response.</param>
    /// <returns>The parsed queue message and recognized job messages.</returns>
    /// <exception cref="JsonException">The response or a known message is malformed.</exception>
    /// <exception cref="NotSupportedException">The outer message type is unsupported.</exception>
    public static RunnerScaleSetMessage Parse(ReadOnlySpan<byte> responseJson) => ParseOwned(responseJson.ToArray());

    internal static RunnerScaleSetMessage ParseOwned(ReadOnlyMemory<byte> responseJson)
    {
        if (responseJson.Span.StartsWith("\uFEFF"u8))
        {
            responseJson = responseJson[3..];
        }

        using var document = JsonDocument.Parse(responseJson);
        return ParseEnvelope(document.RootElement);
    }

    private static RunnerScaleSetMessage ParseEnvelope(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The runner scale set response must be a JSON object.");
        }

        var outerType = ReadStringElement(root, "messageType");
        if (outerType?.ValueEquals("RunnerScaleSetJobMessages"u8) != true)
        {
            throw new NotSupportedException($"Unsupported runner scale set message type '{outerType?.GetString()}'.");
        }

        var messageId = ReadInt64(root, "messageId");
        if (ReadStringElement(root, "body") is not { } body || body.ValueEquals(""u8))
        {
            return ParseBody(default, messageId, ReadStatistics(root));
        }

        // The envelope stores JSON inside a JSON string. Decode its escapes
        // directly to UTF-8 and keep those bytes until the inner document is disposed.
        var reader = new Utf8JsonReader(JsonMarshal.GetRawUtf8Value(body));
        reader.Read();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(reader.ValueSpan.Length);
        try
        {
            int length = reader.CopyString(buffer);
            var statistics = ReadStatistics(root);
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            return ParseBody(document.RootElement, messageId, statistics);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static RunnerScaleSetMessage ParseBody(JsonElement body, long messageId, RunnerScaleSetStatistic? statistics)
    {
        List<JobAvailableMessage>? available = null;
        List<JobAssignedMessage>? assigned = null;
        List<JobStartedMessage>? started = null;
        List<JobCompletedMessage>? completed = null;

        if (body.ValueKind == JsonValueKind.Array)
        {
            var context = ScaleSetJson.GeneratedContext;
            foreach (var message in body.EnumerateArray())
            {
                if (ReadJobType(message) is not { } type)
                {
                    continue;
                }

                if (type.ValueEquals(JobMessageTypes.JobAvailable))
                {
                    (available ??= []).Add(DeserializeKnown(message, context.JobAvailableMessage));
                }
                else if (type.ValueEquals(JobMessageTypes.JobAssigned))
                {
                    (assigned ??= []).Add(DeserializeKnown(message, context.JobAssignedMessage));
                }
                else if (type.ValueEquals(JobMessageTypes.JobStarted))
                {
                    (started ??= []).Add(DeserializeKnown(message, context.JobStartedMessage));
                }
                else if (type.ValueEquals(JobMessageTypes.JobCompleted))
                {
                    (completed ??= []).Add(DeserializeKnown(message, context.JobCompletedMessage));
                }
                else
                {
                    // Ignore future message types only after validating their string encoding.
                    _ = type.GetString();
                }
            }
        }
        else if (body.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            throw new JsonException("The encoded runner scale set message body must be a JSON array or null.");
        }

        return new RunnerScaleSetMessage
        {
            MessageId = messageId,
            Statistics = statistics,
            JobAvailableMessages = Array.AsReadOnly(available?.ToArray() ?? []),
            JobAssignedMessages = Array.AsReadOnly(assigned?.ToArray() ?? []),
            JobStartedMessages = Array.AsReadOnly(started?.ToArray() ?? []),
            JobCompletedMessages = Array.AsReadOnly(completed?.ToArray() ?? []),
        };
    }

    private static JsonElement? ReadJobType(JsonElement message) => message.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.Object => ReadStringElement(message, "messageType"),
        _ => throw new JsonException("A job message must be a JSON object."),
    };

    private static T DeserializeKnown<T>(
        JsonElement message,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
        where T : class
    {
        return message.Deserialize(jsonTypeInfo)
            ?? throw new JsonException("A known job message cannot be null.");
    }

    private static RunnerScaleSetStatistic? ReadStatistics(JsonElement root)
    {
        if (!root.TryGetProperty("statistics", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.Deserialize(ScaleSetJson.GeneratedContext.RunnerScaleSetStatistic)
            ?? throw new JsonException("The statistics value cannot be null.");
    }

    private static JsonElement? ReadStringElement(JsonElement source, string propertyName)
    {
        if (!source.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException($"The '{propertyName}' property must be a string or null.");
        }

        return value;
    }

    private static long ReadInt64(JsonElement source, string propertyName)
    {
        if (!source.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return 0;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var result))
        {
            throw new JsonException($"The '{propertyName}' property must be an Int64 value.");
        }

        return result;
    }
}
