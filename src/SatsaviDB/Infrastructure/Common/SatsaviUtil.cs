using System.Runtime.CompilerServices;
using System.Text;

namespace SatsaviDB.Infrastructure.Common;

internal static class SatsaviUtil
{
    private static readonly byte[] UpperToLower = BuildUpperToLower();

    private static byte[] BuildUpperToLower()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++) t[i] = (byte)i;
        for (int i = 'A'; i <= 'Z'; i++) t[i] = (byte)(i + 32);
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ToLower(byte c) => UpperToLower[c];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static char ToLower(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsIdChar(byte c) =>
        (c >= 'a' && c <= 'z') ||
        (c >= 'A' && c <= 'Z') ||
        (c >= '0' && c <= '9') ||
        c == '_' || c > 0x7F;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSpace(byte c) => c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDigit(byte c) => c >= '0' && c <= '9';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAlpha(byte c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsHexDigit(byte c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    public static int StrICmp(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            int diff = ToLower(a[i]) - ToLower(b[i]);
            if (diff != 0) return diff;
        }
        return a.Length - b.Length;
    }

    public static int StrICmp(string a, string b)
    {
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            int diff = ToLower(a[i]) - ToLower(b[i]);
            if (diff != 0) return diff;
        }
        return a.Length - b.Length;
    }

    public static int StrNICmp(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int n)
    {
        int len = Math.Min(n, Math.Min(a.Length, b.Length));
        for (int i = 0; i < len; i++)
        {
            int diff = ToLower(a[i]) - ToLower(b[i]);
            if (diff != 0) return diff;
        }
        if (n > a.Length && n > b.Length) return 0;
        if (n > a.Length) return -1;
        if (n > b.Length) return 1;
        return 0;
    }

    public static int Atoi64(ReadOnlySpan<byte> text, out long value, out bool overflow)
    {
        overflow = false;
        value = 0;

        int i = 0;

        while (i < text.Length && IsSpace(text[i])) i++;

        if (i == text.Length) return 0;

        bool neg = false;
        if (text[i] == (byte)'-') { neg = true; i++; }
        else if (text[i] == (byte)'+') i++;

        int start = i;
        ulong u = 0;
        while (i < text.Length && IsDigit(text[i]))
        {
            var digit = (ulong)(text[i] - '0');
            if (u > (ulong.MaxValue - digit) / 10)
            {
                overflow = true;

                while (i < text.Length && IsDigit(text[i])) i++;
                break;
            }
            u = u * 10 + digit;
            i++;
        }

        if (!overflow)
        {
            const ulong AbsMinLong = (ulong)long.MaxValue + 1;
            if (neg && u > AbsMinLong) { overflow = true; }
            else if (!neg && u > (ulong)long.MaxValue) { overflow = true; }

            value = neg ? -(long)u : (long)u;
        }
        else
        {
            value = neg ? long.MinValue : long.MaxValue;
        }

        return i - start > 0 ? i : 0;
    }

    public static bool AtoF(ReadOnlySpan<byte> text, out double value)
    {
        value = 0.0;
        int i = 0;
        while (i < text.Length && IsSpace(text[i])) i++;
        if (i == text.Length) return false;

        string s = Encoding.UTF8.GetString(text.Slice(i));
        bool ok = double.TryParse(s,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out value);
        return ok && !double.IsInfinity(value) && !double.IsNaN(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool AddInt64(ref long a, long b) => TryAddInt64(a, b, out a);

    public static bool TryAddInt64(long a, long b, out long result)
    {
        try { result = checked(a + b); return true; }
        catch (OverflowException) { result = 0; return false; }
    }

    public static bool TrySubInt64(long a, long b, out long result)
    {
        try { result = checked(a - b); return true; }
        catch (OverflowException) { result = 0; return false; }
    }

    public static bool TryMulInt64(long a, long b, out long result)
    {
        try { result = checked(a * b); return true; }
        catch (OverflowException) { result = 0; return false; }
    }

    public static string Dequote(ReadOnlySpan<byte> quoted)
    {
        if (quoted.Length < 2) return Encoding.UTF8.GetString(quoted);

        byte q = quoted[0];
        byte close = q == (byte)'[' ? (byte)']' : q;
        if (q != (byte)'\'' && q != (byte)'"' && q != (byte)'`' && q != (byte)'[')
            return Encoding.UTF8.GetString(quoted);

        ReadOnlySpan<byte> inner = quoted.Slice(1, quoted.Length - 2);
        var sb = new System.Text.StringBuilder(inner.Length);
        for (int i = 0; i < inner.Length; i++)
        {
            byte c = inner[i];
            if (c == close && i + 1 < inner.Length && inner[i + 1] == close)
            {
                sb.Append((char)c);
                i++;
            }
            else if (c == close)
            {
                break;
            }
            else
            {
                sb.Append((char)c);
            }
        }
        return sb.ToString();
    }

    public static int Unquote(Span<byte> buf, byte quoteChar)
    {
        int w = 0;
        for (int r = 0; r < buf.Length; r++)
        {
            byte c = buf[r];
            if (c == quoteChar && r + 1 < buf.Length && buf[r + 1] == quoteChar)
            {
                buf[w++] = c;
                r++;
            }
            else
            {
                buf[w++] = c;
            }
        }
        return w;
    }

    public static bool Glob(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> str)
        => GlobImpl(pattern, str);

    public static bool Like(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> str,
                            byte escape = 0, bool caseSensitive = false)
        => LikeImpl(pattern, str, escape, caseSensitive);

    private static bool GlobImpl(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> text)
    {
        int patternIndex = 0;
        int textIndex = 0;
        int starPattern = -1;
        int starText = -1;

        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length)
            {
                byte current = pattern[patternIndex];
                if (current == (byte)'*')
                {
                    do { patternIndex++; }
                    while (patternIndex < pattern.Length && pattern[patternIndex] == (byte)'*');
                    starPattern = patternIndex;
                    starText = textIndex;
                    if (patternIndex == pattern.Length) return true;
                    continue;
                }
                if (current == (byte)'?')
                {
                    patternIndex++;
                    textIndex++;
                    continue;
                }
                if (current == (byte)'[')
                {
                    int classIndex = patternIndex + 1;
                    bool negate = classIndex < pattern.Length && pattern[classIndex] == (byte)'^';
                    if (negate) classIndex++;
                    bool matched = false;
                    while (classIndex < pattern.Length && pattern[classIndex] != (byte)']')
                    {
                        if (classIndex + 2 < pattern.Length && pattern[classIndex + 1] == (byte)'-')
                        {
                            if (text[textIndex] >= pattern[classIndex] && text[textIndex] <= pattern[classIndex + 2])
                                matched = true;
                            classIndex += 3;
                        }
                        else
                        {
                            if (pattern[classIndex] == text[textIndex]) matched = true;
                            classIndex++;
                        }
                    }
                    if (matched != negate)
                    {
                        patternIndex = classIndex < pattern.Length ? classIndex + 1 : classIndex;
                        textIndex++;
                        continue;
                    }
                }
                else if (current == text[textIndex])
                {
                    patternIndex++;
                    textIndex++;
                    continue;
                }
            }

            if (starPattern < 0)
                return false;
            patternIndex = starPattern;
            textIndex = ++starText;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == (byte)'*')
            patternIndex++;
        return patternIndex == pattern.Length;
    }

    private static bool LikeImpl(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> text,
                                   byte escape, bool caseSensitive)
    {
        int patternIndex = 0;
        int textIndex = 0;
        int starPattern = -1;
        int starText = -1;

        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length)
            {
                byte current = pattern[patternIndex];
                if (escape != 0 && current == escape)
                {
                    if (patternIndex + 1 < pattern.Length &&
                        BytesEqual(pattern[patternIndex + 1], text[textIndex], caseSensitive))
                    {
                        patternIndex += 2;
                        textIndex++;
                        continue;
                    }
                }
                else if (current == (byte)'_')
                {
                    patternIndex++;
                    textIndex++;
                    continue;
                }
                else if (current == (byte)'%')
                {
                    do { patternIndex++; }
                    while (patternIndex < pattern.Length && pattern[patternIndex] == (byte)'%');
                    starPattern = patternIndex;
                    starText = textIndex;
                    if (patternIndex == pattern.Length) return true;
                    continue;
                }
                else if (BytesEqual(current, text[textIndex], caseSensitive))
                {
                    patternIndex++;
                    textIndex++;
                    continue;
                }
            }

            if (starPattern < 0)
                return false;
            patternIndex = starPattern;
            textIndex = ++starText;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == (byte)'%')
            patternIndex++;
        return patternIndex == pattern.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BytesEqual(byte left, byte right, bool caseSensitive)
        => caseSensitive ? left == right : ToLower(left) == ToLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int HexToInt(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - '0',
        >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
        _ => 0,
    };

    public static byte[] HexToBlob(ReadOnlySpan<byte> hex)
    {
        int len = hex.Length / 2;
        var result = new byte[len];
        for (int i = 0; i < len; i++)
            result[i] = (byte)((HexToInt(hex[i * 2]) << 4) | HexToInt(hex[i * 2 + 1]));
        return result;
    }

    public static string DoubleToString(double value)
    {
        if (double.IsInfinity(value)) return value > 0 ? "Inf" : "-Inf";
        if (double.IsNaN(value)) return "NaN";

        string s = value.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);

        if (!s.Contains('.') && !s.Contains('E') && !s.Contains('e'))
            s += ".0";
        return s;
    }

    public static bool IsBlank(ReadOnlySpan<byte> s)
    {
        foreach (var b in s)
            if (!IsSpace(b)) return false;
        return true;
    }

    public static int Utf8CharLen(ReadOnlySpan<byte> s, int n)
    {
        int byteLen = 0;
        int charCount = 0;
        while (byteLen < s.Length && charCount < n)
        {
            byte b = s[byteLen];
            byteLen++;
            charCount++;
            if ((b & 0x80) == 0) continue;
            if ((b & 0xE0) == 0xC0) { byteLen++; continue; }
            if ((b & 0xF0) == 0xE0) { byteLen += 2; continue; }
            byteLen += 3;
        }
        return byteLen;
    }

    public static int Utf8CharCount(ReadOnlySpan<byte> s)
    {
        int n = 0;
        for (int i = 0; i < s.Length;)
        {
            byte b = s[i];
            n++;
            if ((b & 0x80) == 0) i++;
            else if ((b & 0xE0) == 0xC0) i += 2;
            else if ((b & 0xF0) == 0xE0) i += 3;
            else i += 4;
        }
        return n;
    }
}

