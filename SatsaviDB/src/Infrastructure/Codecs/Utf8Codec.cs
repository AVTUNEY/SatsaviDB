using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace SatsaviDB.Infrastructure.Codecs;

internal static class Utf8Codec
{

    public static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    public static readonly Encoding Utf16LE = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false);
    public static readonly Encoding Utf16BE = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: false);

    public static byte[] ToUtf8(string s) => Utf8.GetBytes(s);
    public static byte[] ToUtf16LE(string s) => Utf16LE.GetBytes(s);
    public static byte[] ToUtf16BE(string s) => Utf16BE.GetBytes(s);

    public static byte[] Encode(string s, TextEncoding enc) => enc switch
    {
        TextEncoding.Utf16LE or TextEncoding.Utf16 => ToUtf16LE(s),
        TextEncoding.Utf16BE => ToUtf16BE(s),
        _ => ToUtf8(s),
    };

    public static string FromUtf8(ReadOnlySpan<byte> bytes) => Utf8.GetString(bytes);
    public static string FromUtf16LE(ReadOnlySpan<byte> bytes) => Utf16LE.GetString(bytes);
    public static string FromUtf16BE(ReadOnlySpan<byte> bytes) => Utf16BE.GetString(bytes);

    public static string Decode(ReadOnlySpan<byte> bytes, TextEncoding enc) => enc switch
    {
        TextEncoding.Utf16LE or TextEncoding.Utf16 => FromUtf16LE(bytes),
        TextEncoding.Utf16BE => FromUtf16BE(bytes),
        _ => FromUtf8(bytes),
    };

    public static byte[] Transcode(ReadOnlySpan<byte> bytes, TextEncoding from, TextEncoding to)
    {
        if (from == to) return bytes.ToArray();
        string s = Decode(bytes, from);
        return Encode(s, to);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ReadUtf8CodePoint(ReadOnlySpan<byte> buf, ref int offset)
    {
        if (offset >= buf.Length) return 0;
        byte b0 = buf[offset];

        if ((b0 & 0x80) == 0) { offset++; return b0; }

        if ((b0 & 0xE0) == 0xC0)
        {
            if (offset + 1 >= buf.Length) { offset++; return 0xFFFD; }
            int cp = ((b0 & 0x1F) << 6) | (buf[offset + 1] & 0x3F);
            offset += 2;
            return cp;
        }

        if ((b0 & 0xF0) == 0xE0)
        {
            if (offset + 2 >= buf.Length) { offset++; return 0xFFFD; }
            int cp = ((b0 & 0x0F) << 12) |
                     ((buf[offset + 1] & 0x3F) << 6) |
                      (buf[offset + 2] & 0x3F);
            offset += 3;
            return cp;
        }

        if ((b0 & 0xF8) == 0xF0)
        {
            if (offset + 3 >= buf.Length) { offset++; return 0xFFFD; }
            int cp = ((b0 & 0x07) << 18) |
                     ((buf[offset + 1] & 0x3F) << 12) |
                     ((buf[offset + 2] & 0x3F) << 6) |
                      (buf[offset + 3] & 0x3F);
            offset += 4;
            return cp;
        }

        offset++;
        return 0xFFFD;
    }

    public static int WriteUtf8CodePoint(Span<byte> buf, int codePoint)
    {
        if (codePoint < 0x80)
        {
            buf[0] = (byte)codePoint;
            return 1;
        }
        if (codePoint < 0x800)
        {
            buf[0] = (byte)(0xC0 | (codePoint >> 6));
            buf[1] = (byte)(0x80 | (codePoint & 0x3F));
            return 2;
        }
        if (codePoint < 0x10000)
        {
            buf[0] = (byte)(0xE0 | (codePoint >> 12));
            buf[1] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            buf[2] = (byte)(0x80 | (codePoint & 0x3F));
            return 3;
        }
        buf[0] = (byte)(0xF0 | (codePoint >> 18));
        buf[1] = (byte)(0x80 | ((codePoint >> 12) & 0x3F));
        buf[2] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
        buf[3] = (byte)(0x80 | (codePoint & 0x3F));
        return 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsHighSurrogate(char c) => c is >= '\uD800' and <= '\uDBFF';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsLowSurrogate(char c) => c is >= '\uDC00' and <= '\uDFFF';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SurrogatePairToCodePoint(char high, char low) =>
        0x10000 + ((high - 0xD800) << 10) + (low - 0xDC00);

    public static bool IsValidUtf8(ReadOnlySpan<byte> bytes)
    {
        int i = 0;
        while (i < bytes.Length)
        {
            byte b = bytes[i];
            int cp = ReadUtf8CodePoint(bytes, ref i);
            if (cp == 0xFFFD && b != 0xEF) return false;
        }
        return true;
    }

    public static TextEncoding DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return TextEncoding.Utf8;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return TextEncoding.Utf16LE;
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return TextEncoding.Utf16BE;
        return TextEncoding.Utf8;
    }

    public static ReadOnlySpan<byte> StripBom(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return bytes.Slice(3);
        if (bytes.Length >= 2 && (bytes[0] == 0xFF || bytes[0] == 0xFE))
            return bytes.Slice(2);
        return bytes;
    }
}

