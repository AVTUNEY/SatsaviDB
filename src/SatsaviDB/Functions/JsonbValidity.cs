namespace SatsaviDB.Functions;

internal static class JsonbValidity
{
    private const int MaxDepth = 1000;
    private const byte Null = 0;
    private const byte False = 2;
    private const byte Int = 3;
    private const byte Int5 = 4;
    private const byte Float = 5;
    private const byte Float5 = 6;
    private const byte Text = 7;
    private const byte TextJ = 8;
    private const byte Text5 = 9;
    private const byte TextRaw = 10;
    private const byte Array = 11;
    private const byte Object = 12;

    internal static bool MightBeJsonb(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 1 || (blob[0] & 0x0f) > Object)
            return false;
        int header = PayloadSize(blob, 0, out long size);
        if (header == 0 || size + header != blob.Length)
            return false;
        return (blob[0] & 0x0f) > False || size == 0;
    }

    internal static bool IsStrictlyValid(ReadOnlySpan<byte> blob)
        => MightBeJsonb(blob) && IsValid(blob, 0, blob.Length, 1);

    private static int PayloadSize(ReadOnlySpan<byte> blob, int i, out long size)
    {
        size = 0;
        int x = blob[i] >> 4;
        int header;
        if (x <= 11)
        {
            size = x;
            header = 1;
        }
        else if (x == 12)
        {
            if (i + 1 >= blob.Length)
                return 0;
            size = blob[i + 1];
            header = 2;
        }
        else if (x == 13)
        {
            if (i + 2 >= blob.Length)
                return 0;
            size = (blob[i + 1] << 8) | blob[i + 2];
            header = 3;
        }
        else if (x == 14)
        {
            if (i + 4 >= blob.Length)
                return 0;
            size = ((long)blob[i + 1] << 24) | ((long)blob[i + 2] << 16) | ((long)blob[i + 3] << 8) | blob[i + 4];
            header = 5;
        }
        else
        {
            if (i + 8 >= blob.Length || blob[i + 1] != 0 || blob[i + 2] != 0 || blob[i + 3] != 0 || blob[i + 4] != 0)
                return 0;
            size = ((long)blob[i + 5] << 24) | ((long)blob[i + 6] << 16) | ((long)blob[i + 7] << 8) | blob[i + 8];
            header = 9;
        }

        if (i + size + header > blob.Length)
        {
            size = 0;
            return 0;
        }

        return header;
    }

    private static bool IsValid(ReadOnlySpan<byte> z, int i, int end, int depth)
    {
        if (depth > MaxDepth)
            return false;
        int n = PayloadSize(z, i, out long longSize);
        if (n == 0 || i + n + longSize != end)
            return false;
        int size = (int)longSize;
        int j = i + n;
        int k = j + size;
        byte type = (byte)(z[i] & 0x0f);
        switch (type)
        {
            case Null:
            case 1:
            case False:
                return n + size == 1;
            case Int:
                if (size < 1)
                    return false;
                if (z[j] == (byte)'-')
                {
                    if (size < 2)
                        return false;
                    j++;
                }

                for (; j < k; j++)
                {
                    if (!IsDigit(z[j]))
                        return false;
                }

                return true;
            case Int5:
                if (size < 3)
                    return false;
                if (z[j] == (byte)'-')
                {
                    if (size < 4)
                        return false;
                    j++;
                }

                if (z[j] != (byte)'0' || (z[j + 1] != (byte)'x' && z[j + 1] != (byte)'X'))
                    return false;
                for (j += 2; j < k; j++)
                {
                    if (!IsHexDigit(z[j]))
                        return false;
                }

                return true;
            case Float:
            case Float5:
                return IsValidFloat(z, j, k, size, type == Float);
            case Text:
                for (; j < k; j++)
                {
                    if (!IsPlainTextByte(z[j]))
                        return false;
                }

                return true;
            case TextJ:
            case Text5:
                return IsValidEscapedText(z, j, k, type == Text5);
            case TextRaw:
                return true;
            case Array:
                while (j < k)
                {
                    int child = PayloadSize(z, j, out long childSize);
                    if (child == 0 || j + child + childSize > k || !IsValid(z, j, j + child + (int)childSize, depth + 1))
                        return false;
                    j += child + (int)childSize;
                }

                return true;
            case Object:
                int count = 0;
                while (j < k)
                {
                    int child = PayloadSize(z, j, out long childSize);
                    if (child == 0 || j + child + childSize > k)
                        return false;
                    if ((count & 1) == 0 && ((z[j] & 0x0f) < Text || (z[j] & 0x0f) > TextRaw))
                        return false;
                    if (!IsValid(z, j, j + child + (int)childSize, depth + 1))
                        return false;
                    count++;
                    j += child + (int)childSize;
                }

                return (count & 1) == 0;
            default:
                return false;
        }
    }

    private static bool IsValidFloat(ReadOnlySpan<byte> z, int j, int k, int size, bool strict)
    {
        int seen = 0;
        if (size < 2)
            return false;
        if (z[j] == (byte)'-')
        {
            j++;
            if (size < 3)
                return false;
        }

        if (z[j] == (byte)'.')
        {
            if (strict || j + 1 >= k || !IsDigit(z[j + 1]))
                return false;
            j += 2;
            seen = 1;
        }
        else if (z[j] == (byte)'0' && strict)
        {
            if (j + 3 > k || (z[j + 1] != (byte)'.' && z[j + 1] != (byte)'e' && z[j + 1] != (byte)'E'))
                return false;
            j++;
        }

        for (; j < k; j++)
        {
            byte c = z[j];
            if (IsDigit(c))
                continue;
            if (c == (byte)'.')
            {
                if (seen > 0 || (strict && (j == k - 1 || !IsDigit(z[j + 1]))))
                    return false;
                seen = 1;
                continue;
            }

            if (c is (byte)'e' or (byte)'E')
            {
                if (seen == 2 || j == k - 1)
                    return false;
                if (z[j + 1] is (byte)'+' or (byte)'-')
                {
                    j++;
                    if (j == k - 1)
                        return false;
                }

                seen = 2;
                continue;
            }

            return false;
        }

        return seen != 0;
    }

    private static bool IsValidEscapedText(ReadOnlySpan<byte> z, int j, int k, bool json5)
    {
        while (j < k)
        {
            byte c = z[j];
            if (IsPlainTextByte(c) || c == (byte)'\'')
            {
                j++;
                continue;
            }

            if (c == (byte)'"' || c <= 0x1f)
            {
                if (!json5)
                    return false;
                j++;
                continue;
            }

            if (c != (byte)'\\' || j + 1 >= k)
                return false;
            byte e = z[j + 1];
            if (e is (byte)'"' or (byte)'\\' or (byte)'/' or (byte)'b' or (byte)'f' or (byte)'n' or (byte)'r' or (byte)'t')
            {
                j += 2;
                continue;
            }

            if (e == (byte)'u')
            {
                if (j + 5 >= k || !IsHexDigit(z[j + 2]) || !IsHexDigit(z[j + 3]) || !IsHexDigit(z[j + 4]) ||
                    !IsHexDigit(z[j + 5]))
                    return false;
                j += 6;
                continue;
            }

            if (!json5)
                return false;
            int consumed = Json5EscapeLength(z, j, k);
            if (consumed == 0)
                return false;
            j += consumed;
        }

        return true;
    }

    private static int Json5EscapeLength(ReadOnlySpan<byte> z, int j, int k)
    {
        byte e = z[j + 1];
        switch (e)
        {
            case (byte)'\'':
            case (byte)'v':
            case (byte)'\n':
                return 2;
            case (byte)'0':
                return j + 2 < k && IsDigit(z[j + 2]) ? 0 : 2;
            case (byte)'x':
                return j + 3 < k && IsHexDigit(z[j + 2]) && IsHexDigit(z[j + 3]) ? 4 : 0;
            case (byte)'\r':
                return j + 2 < k && z[j + 2] == (byte)'\n' ? 3 : 2;
            case 0xe2:
                return j + 3 < k && z[j + 2] == 0x80 && z[j + 3] is 0xa8 or 0xa9 ? 4 : 0;
            default:
                return 0;
        }
    }

    private static bool IsPlainTextByte(byte c) => c >= 0x20 && c != (byte)'"' && c != (byte)'\\';

    private static bool IsDigit(byte c) => c is >= (byte)'0' and <= (byte)'9';

    private static bool IsHexDigit(byte c)
        => IsDigit(c) || c is >= (byte)'a' and <= (byte)'f' || c is >= (byte)'A' and <= (byte)'F';
}
