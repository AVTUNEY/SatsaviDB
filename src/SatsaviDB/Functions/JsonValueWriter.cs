using System.Globalization;
using System.Text;

namespace SatsaviDB.Functions;

internal sealed record RawJson(string Text);

internal static class JsonValueWriter
{
    private const string HexDigits = "0123456789abcdef";

    internal static string Serialize(object? value)
    {
        var builder = new StringBuilder(64);
        Write(builder, value);
        return builder.ToString();
    }

    internal static void AppendQuoted(StringBuilder destination, string value)
    {
        destination.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"':
                    destination.Append("\\\"");
                    break;
                case '\\':
                    destination.Append("\\\\");
                    break;
                case '\b':
                    destination.Append("\\b");
                    break;
                case '\f':
                    destination.Append("\\f");
                    break;
                case '\n':
                    destination.Append("\\n");
                    break;
                case '\r':
                    destination.Append("\\r");
                    break;
                case '\t':
                    destination.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                        destination.Append("\\u00").Append(HexDigits[c >> 4]).Append(HexDigits[c & 0xF]);
                    else
                        destination.Append(c);
                    break;
            }
        }
        destination.Append('"');
    }

    private static void Write(StringBuilder destination, object? value)
    {
        switch (value)
        {
            case null:
                destination.Append("null");
                return;
            case RawJson json:
                destination.Append(json.Text);
                return;
            case string text:
                AppendQuoted(destination, text);
                return;
            case bool boolean:
                destination.Append(boolean ? "true" : "false");
                return;
            case long integer:
                destination.Append(integer.ToString(CultureInfo.InvariantCulture));
                return;
            case int integer:
                destination.Append(integer.ToString(CultureInfo.InvariantCulture));
                return;
            case double real:
                AppendReal(destination, real);
                return;
            case float real:
                AppendReal(destination, real);
                return;
            case decimal real:
                destination.Append(real.ToString(CultureInfo.InvariantCulture));
                return;
            case List<object?> list:
                destination.Append('[');
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0)
                        destination.Append(',');
                    Write(destination, list[i]);
                }
                destination.Append(']');
                return;
            case JsonArrayNode array:
                Write(destination, array.Items);
                return;
            case JsonObjectNode map:
                destination.Append('{');
                bool first = true;
                foreach (var (name, member) in map.Members)
                {
                    if (!first)
                        destination.Append(',');
                    first = false;
                    AppendQuoted(destination, name);
                    destination.Append(':');
                    Write(destination, member);
                }
                destination.Append('}');
                return;
            default:
                throw new InvalidOperationException(
                    $"Unsupported built-in JSON value type '{value.GetType().FullName}'.");
        }
    }

    private static void AppendReal(StringBuilder destination, double value)
    {
        if (!double.IsFinite(value))
            throw new ArgumentException("JSON cannot represent a non-finite number.", nameof(value));
        destination.Append(value.ToString("R", CultureInfo.InvariantCulture));
    }
}
