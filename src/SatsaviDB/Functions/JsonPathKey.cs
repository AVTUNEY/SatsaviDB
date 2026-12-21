using System.Globalization;
using System.Text;

namespace SatsaviDB.Functions;

internal static class JsonPathKey
{
    internal static int FindClosingQuote(string path, int openQuote)
    {
        for (int i = openQuote + 1; i < path.Length; i++)
        {
            if (path[i] == '\\' && i + 1 < path.Length)
                i++;
            else if (path[i] == '"')
                return i;
        }
        return -1;
    }

    internal static string Decode(string raw)
    {
        if (raw.IndexOf('\\') < 0)
            return raw;
        var builder = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c != '\\' || i + 1 >= raw.Length)
            {
                builder.Append(c);
                continue;
            }

            char escaped = raw[++i];
            switch (escaped)
            {
                case 'b': builder.Append('\b'); break;
                case 'f': builder.Append('\f'); break;
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'v': builder.Append('\v'); break;
                case '0': builder.Append('\0'); break;
                case 'u': AppendHex(builder, raw, ref i, 4, escaped); break;
                case 'x': AppendHex(builder, raw, ref i, 2, escaped); break;
                case '\r':
                    if (i + 1 < raw.Length && raw[i + 1] == '\n')
                        i++;
                    break;
                case '\n' or '\u2028' or '\u2029': break;
                default: builder.Append(escaped); break;
            }
        }
        return builder.ToString();
    }

    private static void AppendHex(StringBuilder builder, string raw, ref int i, int digits,
        char escaped)
    {
        if (i + digits < raw.Length &&
            int.TryParse(raw.AsSpan(i + 1, digits), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out int value))
        {
            builder.Append((char)value);
            i += digits;
            return;
        }
        builder.Append('\\').Append(escaped);
    }
}
