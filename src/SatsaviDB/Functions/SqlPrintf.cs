using System;
using System.Globalization;
using System.Text;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal sealed class SqlPrintf
{
    private const int MaxRoundDigits = 16;
    private const int MaxRoundDigitsAltForm = 26;

    private readonly Mem[] _args;
    private readonly int _argCount;
    private int _next;
    private byte[] _out = new byte[64];
    private int _length;
    private bool _touched;

    private SqlPrintf(Mem[] args, int firstArg, int argCount)
    {
        _args = args;
        _next = firstArg;
        _argCount = argCount;
    }

    public static byte[]? Format(ReadOnlySpan<byte> format, Mem[] args, int firstArg, int argCount)
    {
        var printf = new SqlPrintf(args, firstArg, argCount);
        printf.Run(format);
        if (!printf._touched)
            return null;
        return printf._out.AsSpan(0, printf._length).ToArray();
    }

    public static string FormatReal(string format, double value)
    {
        Mem[] args = { new Mem { Flags = MemFlags.Real, R = value } };
        byte[]? text = Format(Encoding.ASCII.GetBytes(format), args, 0, 1);
        return text == null ? string.Empty : Encoding.ASCII.GetString(text);
    }

    private void Run(ReadOnlySpan<byte> fmt)
    {
        int i = 0;
        while (i < fmt.Length)
        {
            if (fmt[i] != (byte)'%')
            {
                int start = i;
                while (i < fmt.Length && fmt[i] != (byte)'%') i++;
                Append(fmt.Slice(start, i - start));
                if (i >= fmt.Length)
                    break;
            }

            i++;
            if (i >= fmt.Length)
            {
                Append((byte)'%');
                break;
            }

            var spec = new Spec { Precision = -1 };
            byte c = fmt[i];
            bool done = false;
            while (!done)
            {
                switch (c)
                {
                    case (byte)'-': spec.LeftJustify = true; break;
                    case (byte)'+': spec.Prefix = (byte)'+'; break;
                    case (byte)' ': spec.Prefix = (byte)' '; break;
                    case (byte)'#': spec.AlternateForm = true; break;
                    case (byte)'!': spec.AltForm2 = true; break;
                    case (byte)'0': spec.ZeroPad = true; break;
                    case (byte)',': spec.Thousands = true; break;
                    case (byte)'l':
                        i++;
                        if (i < fmt.Length && fmt[i] == (byte)'l') i++;
                        c = i < fmt.Length ? fmt[i] : (byte)0;
                        done = true;
                        continue;
                    case >= (byte)'1' and <= (byte)'9':
                        {
                            long width = c - '0';
                            while (++i < fmt.Length && fmt[i] >= (byte)'0' && fmt[i] <= (byte)'9')
                                width = Math.Min(width * 10 + (fmt[i] - '0'), int.MaxValue);
                            spec.Width = (int)width;
                            c = i < fmt.Length ? fmt[i] : (byte)0;
                            if (c != (byte)'.' && c != (byte)'l')
                                done = true;
                            continue;
                        }
                    case (byte)'*':
                        {
                            long width = NextInt64();
                            if (width < 0)
                            {
                                spec.LeftJustify = true;
                                width = width >= -int.MaxValue ? -width : 0;
                            }
                            spec.Width = (int)Math.Min(width, int.MaxValue);
                            if (i + 1 >= fmt.Length || (fmt[i + 1] != (byte)'.' && fmt[i + 1] != (byte)'l'))
                            {
                                i++;
                                c = i < fmt.Length ? fmt[i] : (byte)0;
                                done = true;
                                continue;
                            }
                            break;
                        }
                    case (byte)'.':
                        {
                            i++;
                            c = i < fmt.Length ? fmt[i] : (byte)0;
                            if (c == (byte)'*')
                            {
                                long precision = NextInt64();
                                spec.Precision = precision < 0
                                    ? (precision >= -int.MaxValue ? (int)-precision : -1)
                                    : (int)Math.Min(precision, int.MaxValue);
                                i++;
                                c = i < fmt.Length ? fmt[i] : (byte)0;
                            }
                            else
                            {
                                long precision = 0;
                                while (c >= (byte)'0' && c <= (byte)'9')
                                {
                                    precision = Math.Min(precision * 10 + (c - '0'), int.MaxValue);
                                    i++;
                                    c = i < fmt.Length ? fmt[i] : (byte)0;
                                }
                                spec.Precision = (int)precision;
                            }
                            if (c != (byte)'l')
                                done = true;
                            continue;
                        }
                    default:
                        done = true;
                        continue;
                }

                i++;
                if (i >= fmt.Length)
                {
                    c = 0;
                    done = true;
                }
                else
                {
                    c = fmt[i];
                }
            }

            if (!Convert(c, ref spec))
                return;
            i++;
        }
    }

    private bool Convert(byte conversion, ref Spec spec)
    {
        switch (conversion)
        {
            case (byte)'d':
            case (byte)'i':
                EmitInteger(NextInt64(), signed: true, 10, upper: false, null, ref spec);
                return true;
            case (byte)'u':
                EmitInteger(NextInt64(), signed: false, 10, upper: false, null, ref spec);
                return true;
            case (byte)'x':
                EmitInteger(NextInt64(), signed: false, 16, upper: false, "0x", ref spec);
                return true;
            case (byte)'X':
                EmitInteger(NextInt64(), signed: false, 16, upper: true, "0X", ref spec);
                return true;
            case (byte)'p':
                EmitInteger(NextInt64(), signed: false, 16, upper: true, null, ref spec);
                return true;
            case (byte)'o':
                EmitInteger(NextInt64(), signed: false, 8, upper: false, "0", ref spec);
                return true;
            case (byte)'r':
                EmitOrdinal(NextInt64(), ref spec);
                return true;
            case (byte)'f':
                EmitReal(NextDouble(), RealStyle.Fixed, upper: false, ref spec);
                return true;
            case (byte)'e':
                EmitReal(NextDouble(), RealStyle.Exponent, upper: false, ref spec);
                return true;
            case (byte)'E':
                EmitReal(NextDouble(), RealStyle.Exponent, upper: true, ref spec);
                return true;
            case (byte)'g':
                EmitReal(NextDouble(), RealStyle.Generic, upper: false, ref spec);
                return true;
            case (byte)'G':
                EmitReal(NextDouble(), RealStyle.Generic, upper: true, ref spec);
                return true;
            case (byte)'s':
            case (byte)'z':
                EmitString(NextText(), ref spec);
                return true;
            case (byte)'c':
                EmitChar(NextText(), ref spec);
                return true;
            case (byte)'q':
                EmitEscaped(NextText(), (byte)'\'', quote: false, "(NULL)", ref spec);
                return true;
            case (byte)'Q':
                EmitEscaped(NextText(), (byte)'\'', quote: true, "NULL", ref spec);
                return true;
            case (byte)'w':
                EmitEscaped(NextText(), (byte)'"', quote: false, "(NULL)", ref spec);
                return true;
            case (byte)'%':
                EmitField("%"u8, ref spec);
                return true;
            case (byte)'n':
                EmitField(ReadOnlySpan<byte>.Empty, ref spec);
                return true;
            default:
                return false;
        }
    }

    private void EmitInteger(long value, bool signed, int radix, bool upper, string? altPrefix, ref Spec spec)
    {
        ulong magnitude;
        byte prefix = 0;
        if (signed && value < 0)
        {
            magnitude = (ulong)~value + 1;
            prefix = (byte)'-';
        }
        else
        {
            magnitude = (ulong)value;
            if (signed)
                prefix = spec.Prefix;
        }

        bool alternate = spec.AlternateForm && magnitude != 0;
        int precision = spec.Precision;
        if (spec.ZeroPad && precision < spec.Width - (prefix != 0 ? 1 : 0))
            precision = spec.Width - (prefix != 0 ? 1 : 0);

        var digits = new StringBuilder();
        string charset = upper ? "0123456789ABCDEF" : "0123456789abcdef";
        do
        {
            digits.Insert(0, charset[(int)(magnitude % (ulong)radix)]);
            magnitude /= (ulong)radix;
        }
        while (magnitude > 0);
        while (precision > digits.Length)
            digits.Insert(0, '0');
        if (spec.Thousands && radix == 10)
        {
            for (int at = digits.Length - 3; at > 0; at -= 3)
                digits.Insert(at, ',');
        }
        if (prefix != 0)
            digits.Insert(0, (char)prefix);
        if (alternate && altPrefix != null)
            digits.Insert(0, altPrefix);
        EmitField(Encoding.ASCII.GetBytes(digits.ToString()), ref spec);
    }

    private void EmitOrdinal(long value, ref Spec spec)
    {
        long magnitude = Math.Abs(value % 100);
        int last = (int)(magnitude % 10);
        string suffix = magnitude / 10 == 1 || last == 0 || last > 3 ? "th" : last == 1 ? "st" : last == 2 ? "nd" : "rd";
        string text = (value < 0 ? "-" : spec.Prefix != 0 ? ((char)spec.Prefix).ToString() : "") +
            (value < 0 ? ((ulong)~value + 1).ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture));
        int precision = spec.Precision;
        string number = text.TrimStart('-', '+', ' ');
        string sign = text[..(text.Length - number.Length)];
        if (spec.ZeroPad && precision < spec.Width - sign.Length)
            precision = spec.Width - sign.Length;
        while (precision > number.Length + suffix.Length)
            number = "0" + number;
        EmitField(Encoding.ASCII.GetBytes(sign + number + suffix), ref spec);
    }

    private enum RealStyle
    {
        Fixed,
        Exponent,
        Generic,
    }

    private void EmitReal(double value, RealStyle style, bool upper, ref Spec spec)
    {
        int precision = spec.Precision < 0 ? 6 : spec.Precision;
        int round;
        if (style == RealStyle.Fixed)
        {
            round = -precision;
        }
        else if (style == RealStyle.Generic)
        {
            if (precision == 0) precision = 1;
            round = precision;
        }
        else
        {
            round = precision + 1;
        }

        Decoded decoded = Decode(value, round, spec.AltForm2 ? MaxRoundDigitsAltForm : MaxRoundDigits);
        if (decoded.IsInfinity)
        {
            if (spec.ZeroPad)
            {
                decoded.Digits = "9";
                decoded.DecimalPoint = 1000;
            }
            else
            {
                string text = decoded.Negative ? "-Inf" : spec.Prefix != 0 ? (char)spec.Prefix + "Inf" : "Inf";
                EmitField(Encoding.ASCII.GetBytes(text), ref spec);
                return;
            }
        }

        byte prefix = decoded.Negative ? (byte)'-' : spec.Prefix;
        int exp = decoded.DecimalPoint - 1;
        bool trimZeros;
        if (style == RealStyle.Generic)
        {
            precision--;
            trimZeros = !spec.AlternateForm;
            if (exp < -4 || exp > precision)
            {
                style = RealStyle.Exponent;
            }
            else
            {
                precision -= exp;
                style = RealStyle.Fixed;
            }
        }
        else
        {
            trimZeros = spec.AltForm2;
        }

        int e2 = style == RealStyle.Exponent ? 0 : decoded.DecimalPoint - 1;
        var sb = new StringBuilder();
        bool showPoint = precision > 0 || spec.AlternateForm || spec.AltForm2;
        if (prefix != 0)
            sb.Append((char)prefix);

        string digits = decoded.Digits;
        int j = 0;
        if (e2 < 0)
        {
            sb.Append('0');
        }
        else
        {
            for (; e2 >= 0; e2--)
            {
                sb.Append(j < digits.Length ? digits[j++] : '0');
                if (spec.Thousands && e2 % 3 == 0 && e2 > 1)
                    sb.Append(',');
            }
        }

        if (showPoint)
            sb.Append('.');
        for (e2++; e2 < 0 && precision > 0; precision--, e2++)
            sb.Append('0');
        while (precision-- > 0)
            sb.Append(j < digits.Length ? digits[j++] : '0');

        if (trimZeros && showPoint)
        {
            while (sb[^1] == '0')
                sb.Length--;
            if (sb[^1] == '.')
            {
                if (spec.AltForm2)
                    sb.Append('0');
                else
                    sb.Length--;
            }
        }

        if (style == RealStyle.Exponent)
        {
            int e = decoded.DecimalPoint - 1;
            sb.Append(upper ? 'E' : 'e');
            sb.Append(e < 0 ? '-' : '+');
            e = Math.Abs(e);
            if (e >= 100)
            {
                sb.Append((char)('0' + e / 100));
                e %= 100;
            }
            sb.Append((char)('0' + e / 10));
            sb.Append((char)('0' + e % 10));
        }

        if (spec.ZeroPad && !spec.LeftJustify && sb.Length < spec.Width)
            sb.Insert(prefix != 0 ? 1 : 0, "0", spec.Width - sb.Length);
        EmitField(Encoding.ASCII.GetBytes(sb.ToString()), ref spec);
    }

    private struct Decoded
    {
        public bool Negative;
        public bool IsInfinity;
        public string Digits;
        public int DecimalPoint;
    }

    private static Decoded Decode(double value, int round, int maxRound)
    {
        var decoded = new Decoded { Negative = value < 0.0, Digits = "0", DecimalPoint = 1 };
        if (double.IsInfinity(value))
        {
            decoded.IsInfinity = true;
            return decoded;
        }
        if (value == 0.0)
            return decoded;

        ulong scaled = ScaleToNineteenDigits(Math.Abs(value), out int exponent);
        char[] digits = scaled.ToString(CultureInfo.InvariantCulture).ToCharArray();
        int n = digits.Length;
        int decimalPoint = n + exponent;
        string prefixDigit = "";

        if (round <= 0)
        {
            round = decimalPoint - round;
            if (round == 0 && digits[0] >= '5')
            {
                round = 1;
                prefixDigit = "0";
                decimalPoint++;
            }
        }

        string text = prefixDigit + new string(digits, 0, n);
        char[] z = text.ToCharArray();
        n = z.Length;
        int start = 0;
        if (round > 0 && (round < n || n > maxRound))
        {
            if (round > maxRound) round = maxRound;
            bool roundUp = round < n && z[round] >= '5';
            n = round;
            if (roundUp)
            {
                int k = round - 1;
                while (true)
                {
                    z[k]++;
                    if (z[k] <= '9')
                        break;
                    z[k] = '0';
                    if (k == 0)
                    {
                        text = "1" + new string(z, 0, n);
                        z = text.ToCharArray();
                        n++;
                        decimalPoint++;
                        break;
                    }
                    k--;
                }
            }
        }

        while (n > start + 1 && z[n - 1] == '0')
            n--;
        decoded.Digits = new string(z, start, n - start);
        decoded.DecimalPoint = decimalPoint;
        return decoded;
    }

    private static ulong ScaleToNineteenDigits(double r, out int exponent)
    {
        exponent = 0;
        Span<double> rr = stackalloc double[2];
        rr[0] = r;
        rr[1] = 0.0;
        if (rr[0] > 9.223372036854774784e+18)
        {
            while (rr[0] > 9.223372036854774784e+118)
            {
                exponent += 100;
                DekkerMultiply(rr, 1.0e-100, -1.99918998026028836196e-117);
            }
            while (rr[0] > 9.223372036854774784e+28)
            {
                exponent += 10;
                DekkerMultiply(rr, 1.0e-10, -3.6432197315497741579e-27);
            }
            while (rr[0] > 9.223372036854774784e+18)
            {
                exponent += 1;
                DekkerMultiply(rr, 1.0e-01, -5.5511151231257827021e-18);
            }
        }
        else
        {
            while (rr[0] < 9.223372036854774784e-83)
            {
                exponent -= 100;
                DekkerMultiply(rr, 1.0e+100, -1.5902891109759918046e+83);
            }
            while (rr[0] < 9.223372036854774784e+07)
            {
                exponent -= 10;
                DekkerMultiply(rr, 1.0e+10, 0.0);
            }
            while (rr[0] < 9.22337203685477478e+17)
            {
                exponent -= 1;
                DekkerMultiply(rr, 1.0e+01, 0.0);
            }
        }
        return rr[1] < 0.0 ? (ulong)rr[0] - (ulong)(-rr[1]) : (ulong)rr[0] + (ulong)rr[1];
    }

    private static void DekkerMultiply(Span<double> x, double y, double yy)
    {
        double hx = BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(x[0]) & 0xfffffffffc000000UL);
        double tx = x[0] - hx;
        double hy = BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(y) & 0xfffffffffc000000UL);
        double ty = y - hy;
        double p = hx * hy;
        double q = hx * ty + tx * hy;
        double c = p + q;
        double cc = p - c + q + tx * ty;
        cc = x[0] * yy + x[1] * y + cc;
        x[0] = c + cc;
        x[1] = c - x[0];
        x[1] += cc;
    }

    private void EmitString(byte[]? text, ref Spec spec)
    {
        ReadOnlySpan<byte> value = text ?? ReadOnlySpan<byte>.Empty;
        if (spec.Precision >= 0)
            value = value.Slice(0, PrefixLength(value, spec.Precision, spec.AltForm2));
        EmitUtf8Field(value, ref spec);
    }

    private void EmitChar(byte[]? text, ref Spec spec)
    {
        ReadOnlySpan<byte> source = text ?? ReadOnlySpan<byte>.Empty;
        int length = 1;
        if (source.Length > 0 && (source[0] & 0xC0) == 0xC0)
        {
            while (length < 4 && length < source.Length && (source[length] & 0xC0) == 0x80)
                length++;
        }
        byte[] one = source.Length == 0 ? new byte[] { 0 } : source.Slice(0, length).ToArray();

        int count = spec.Precision > 1 ? spec.Precision : 1;
        var repeated = new byte[one.Length * count];
        for (int k = 0; k < count; k++)
            one.CopyTo(repeated, k * one.Length);

        spec.AltForm2 = true;
        EmitUtf8Field(repeated, ref spec);
    }

    private void EmitEscaped(byte[]? text, byte quoteChar, bool quote, string nullText, ref Spec spec)
    {
        bool isNull = text == null;
        ReadOnlySpan<byte> source = isNull ? Encoding.ASCII.GetBytes(nullText) : text;
        if (spec.Precision >= 0)
            source = source.Slice(0, PrefixLength(source, spec.Precision, spec.AltForm2));

        var escaped = new System.Collections.Generic.List<byte>(source.Length + 2);
        bool needQuote = !isNull && quote;
        if (needQuote) escaped.Add(quoteChar);
        foreach (byte b in source)
        {
            escaped.Add(b);
            if (b == quoteChar) escaped.Add(b);
        }
        if (needQuote) escaped.Add(quoteChar);
        EmitUtf8Field(escaped.ToArray(), ref spec);
    }

    private void EmitUtf8Field(ReadOnlySpan<byte> value, ref Spec spec)
    {
        if (spec.AltForm2 && spec.Width > 0)
        {
            foreach (byte b in value)
            {
                if ((b & 0xC0) == 0x80)
                    spec.Width++;
            }
        }
        EmitField(value, ref spec);
    }

    private static int PrefixLength(ReadOnlySpan<byte> value, int precision, bool characters)
    {
        if (!characters)
            return Math.Min(precision, value.Length);
        int i = 0;
        while (precision-- > 0 && i < value.Length)
        {
            i++;
            while (i < value.Length && (value[i] & 0xC0) == 0x80)
                i++;
        }
        return i;
    }

    private void EmitField(ReadOnlySpan<byte> value, ref Spec spec)
    {
        int pad = spec.Width - value.Length;
        if (pad > 0 && !spec.LeftJustify) AppendSpaces(pad);
        Append(value);
        if (pad > 0 && spec.LeftJustify) AppendSpaces(pad);
    }

    private long NextInt64() => _next < _argCount ? SqlNumericText.ValueInt64(_args[_next++]) : 0;

    private double NextDouble() => _next < _argCount ? SqlNumericText.ValueDouble(_args[_next++]) : 0.0;

    private byte[]? NextText()
    {
        if (_next >= _argCount)
            return null;
        ref Mem m = ref _args[_next++];
        if ((m.Flags & MemFlags.Null) != 0)
            return null;
        byte[] bytes;
        if ((m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0)
            bytes = m.Z == null ? Array.Empty<byte>() : m.Z.AsSpan(0, m.N).ToArray();
        else if ((m.Flags & MemFlags.Real) != 0)
            bytes = Encoding.ASCII.GetBytes(VdbeMem.FormatDouble(m.R));
        else
            bytes = Encoding.ASCII.GetBytes(m.I.ToString(CultureInfo.InvariantCulture));
        int nul = Array.IndexOf(bytes, (byte)0);
        return nul < 0 ? bytes : bytes.AsSpan(0, nul).ToArray();
    }

    private void Append(byte b)
    {
        Ensure(1);
        _out[_length++] = b;
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        Ensure(bytes.Length);
        bytes.CopyTo(_out.AsSpan(_length));
        _length += bytes.Length;
    }

    private void AppendSpaces(int count)
    {
        Ensure(count);
        _out.AsSpan(_length, count).Fill((byte)' ');
        _length += count;
    }

    private void Ensure(int extra)
    {
        _touched = true;
        if (_length + extra <= _out.Length)
            return;
        int size = Math.Max(_out.Length * 2, _length + extra);
        Array.Resize(ref _out, size);
    }

    private struct Spec
    {
        public bool LeftJustify;
        public byte Prefix;
        public bool AlternateForm;
        public bool AltForm2;
        public bool ZeroPad;
        public bool Thousands;
        public int Width;
        public int Precision;
    }
}
