using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SatsaviDB.Functions;

/// <summary>
/// Writes the closed set of CLR values used by built-in JSON functions without
/// reflection-based serializer metadata. This keeps the engine trim/AOT safe
/// while preserving JSON escaping and numeric validation from System.Text.Json.
/// </summary>
internal static class JsonValueWriter
{
    internal static string Serialize(object? value)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, value);
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static void AppendQuoted(StringBuilder destination, string value)
    {
        destination.Append('"');
        destination.Append(JsonEncodedText.Encode(value).ToString());
        destination.Append('"');
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case string text:
                writer.WriteStringValue(text);
                return;
            case bool boolean:
                writer.WriteBooleanValue(boolean);
                return;
            case long integer:
                writer.WriteNumberValue(integer);
                return;
            case int integer:
                writer.WriteNumberValue(integer);
                return;
            case double real:
                writer.WriteNumberValue(real);
                return;
            case float real:
                writer.WriteNumberValue(real);
                return;
            case decimal real:
                writer.WriteNumberValue(real);
                return;
            case List<object?> list:
                writer.WriteStartArray();
                for (int i = 0; i < list.Count; i++)
                    Write(writer, list[i]);
                writer.WriteEndArray();
                return;
            case Dictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (KeyValuePair<string, object?> pair in map)
                {
                    writer.WritePropertyName(pair.Key);
                    Write(writer, pair.Value);
                }
                writer.WriteEndObject();
                return;
            default:
                throw new InvalidOperationException(
                    $"Unsupported built-in JSON value type '{value.GetType().FullName}'.");
        }
    }
}
