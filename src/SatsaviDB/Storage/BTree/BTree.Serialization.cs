using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SatsaviDB.IO;
using SatsaviDB.Types;

namespace SatsaviDB.Storage;

internal sealed partial class BTree
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (uint value, int bytesConsumed) ReadVarInt(byte[] data, int pos)
    {
        byte b0 = data[pos];
        if (b0 < 0x80) return (b0, 1);
        return ReadVarIntSlow(data, pos);
    }

    private static (uint value, int bytesConsumed) ReadVarIntSlow(byte[] data, int pos)
    {
        ulong v = 0;
        int n = 0;
        for (; n < 9; n++)
        {
            byte b = data[pos + n];
            if (n < 8)
            {
                v = (v << 7) | (byte)(b & 0x7f);
                if ((b & 0x80) == 0) { n++; break; }
            }
            else
            {
                v = (v << 8) | b;
                n++;
                break;
            }
        }
        return ((uint)v, n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ReadVarInt(ReadOnlySpan<byte> data, int pos, out uint value)
    {
        byte b0 = data[pos];
        if (b0 < 0x80) { value = b0; return 1; }
        return ReadVarIntSlowSpan(data, pos, out value);
    }

    private static int ReadVarIntSlowSpan(ReadOnlySpan<byte> data, int pos, out uint value)
    {
        ulong v = 0;
        int n = 0;
        for (; n < 9; n++)
        {
            byte b = data[pos + n];
            if (n < 8)
            {
                v = (v << 7) | (byte)(b & 0x7f);
                if ((b & 0x80) == 0) { n++; break; }
            }
            else
            {
                v = (v << 8) | b;
                n++;
                break;
            }
        }
        value = (uint)v;
        return n;
    }

    private static (long value, int bytesConsumed) ReadVarIntSigned(byte[] data, int pos)
    {
        var (uv, n) = ReadVarInt64(data, pos);
        return (unchecked((long)uv), n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (ulong value, int bytesConsumed) ReadVarInt64(byte[] data, int pos)
    {
        byte b0 = data[pos];
        if (b0 < 0x80) return (b0, 1);

        ulong value = 0;
        for (int i = 0; i < 9; i++)
        {
            byte current = data[pos + i];
            if (i == 8)
                return ((value << 8) | current, 9);

            value = (value << 7) | (byte)(current & 0x7f);
            if ((current & 0x80) == 0)
                return (value, i + 1);
        }
        return (value, 9);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long ReadCellIntKey(MemPage page, int cellOffset)
    {
        var data = page.Data!;
        int pos = cellOffset;
        if (!page.Leaf) pos += 4;
        if (page.Leaf)
        {
            byte b0 = data[pos];
            if (b0 < 0x80) { pos += 1; }
            else { var (_, nb) = ReadVarIntSlow(data, pos); pos += nb; }
        }
        byte k0 = data[pos];
        if (k0 < 0x80) return k0;
        var (uv, _) = ReadVarInt64(data, pos);
        return unchecked((long)uv);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteVarInt(Span<byte> buf, ulong v)
    {
        if (v <= 0x7f) { buf[0] = (byte)v; return 1; }
        if (v <= 0x3fff) { buf[0] = (byte)((v >> 7) | 0x80); buf[1] = (byte)(v & 0x7f); return 2; }
        if (v > 0x00ff_ffff_ffff_ffffUL) return WriteNineByteVarInt(buf, v);

        int n = 0;
        for (ulong rest = v; rest > 0; rest >>= 7)
        {
            n++;
        }

        int last = n - 1;
        buf[last] = (byte)(v & 0x7f);
        for (int i = last - 1; i >= 0; i--)
        {
            v >>= 7;
            buf[i] = (byte)((v & 0x7f) | 0x80);
        }
        return n;
    }

    private static int WriteNineByteVarInt(Span<byte> buf, ulong v)
    {
        buf[8] = (byte)v;
        v >>= 8;
        for (int i = 7; i >= 0; i--)
        {
            buf[i] = (byte)((v & 0x7f) | 0x80);
            v >>= 7;
        }
        return 9;
    }

    internal static int GetCellOffsetStatic(MemPage page, int i)
    {
        int idx = page.CellOffset + i * 2;
        return BinaryPrimitives.ReadUInt16BigEndian(page.Data!.AsSpan(idx));
    }

    internal static CellInfo ParseCellStatic(MemPage page, int cellOffset)
        => ParseCell(page, cellOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteVarIntStatic(Span<byte> buf, ulong v)
        => WriteVarInt(buf, v);
}
