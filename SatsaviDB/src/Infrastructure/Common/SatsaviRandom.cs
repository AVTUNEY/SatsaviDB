using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SatsaviDB.Infrastructure.Common;

internal sealed class SatsaviRandom
{

    private static readonly SatsaviRandom _instance = new();
    public static SatsaviRandom Instance => _instance;

    private readonly uint[] _s = new uint[16];
    private readonly byte[] _out = new byte[64];
    private int _nOut;
    private bool _initialized;

    private readonly object _lock = new();

    private SatsaviRandom() { }

    public void NextBytes(Span<byte> buf)
    {
        if (buf.IsEmpty) return;
        lock (_lock)
        {
            if (!_initialized) Initialize();
            Fill(buf);
        }
    }

    public int NextInt()
    {
        Span<byte> tmp = stackalloc byte[4];
        NextBytes(tmp);
        return (int)(BinaryPrimitives.ReadUInt32LittleEndian(tmp) & 0x7FFF_FFFF);
    }

    public int NextInt(int n)
    {
        if (n <= 1) return 0;
        return NextInt() % n;
    }

    private void Initialize()
    {

        var seed = new byte[40];
        System.Security.Cryptography.RandomNumberGenerator.Fill(seed);

        _s[0] = 0x61707865u;
        _s[1] = 0x3320646Eu;
        _s[2] = 0x79622D32u;
        _s[3] = 0x6B206574u;

        for (int i = 0; i < 8; i++)
            _s[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(seed.AsSpan(i * 4, 4));

        _s[12] = 0;
        _s[13] = 0;
        _s[14] = BinaryPrimitives.ReadUInt32LittleEndian(seed.AsSpan(32, 4));
        _s[15] = BinaryPrimitives.ReadUInt32LittleEndian(seed.AsSpan(36, 4));

        _nOut = 0;
        _initialized = true;
    }

    private void Fill(Span<byte> buf)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            if (_nOut == 0)
            {
                GenerateBlock();
                _nOut = 64;
            }
            int take = Math.Min(_nOut, buf.Length - offset);
            _out.AsSpan(64 - _nOut, take).CopyTo(buf.Slice(offset, take));
            _nOut -= take;
            offset += take;
        }
    }

    private void GenerateBlock()
    {

        Span<uint> x = stackalloc uint[16];
        _s.AsSpan().CopyTo(x);

        for (int i = 0; i < 10; i++)
        {

            QuarterRound(ref x[0], ref x[4], ref x[8], ref x[12]);
            QuarterRound(ref x[1], ref x[5], ref x[9], ref x[13]);
            QuarterRound(ref x[2], ref x[6], ref x[10], ref x[14]);
            QuarterRound(ref x[3], ref x[7], ref x[11], ref x[15]);

            QuarterRound(ref x[0], ref x[5], ref x[10], ref x[15]);
            QuarterRound(ref x[1], ref x[6], ref x[11], ref x[12]);
            QuarterRound(ref x[2], ref x[7], ref x[8], ref x[13]);
            QuarterRound(ref x[3], ref x[4], ref x[9], ref x[14]);
        }

        for (int i = 0; i < 16; i++)
        {
            uint v = x[i] + _s[i];
            BinaryPrimitives.WriteUInt32LittleEndian(_out.AsSpan(i * 4), v);
        }

        _s[12]++;
        if (_s[12] == 0) _s[13]++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d)
    {
        a += b; d = Rotl(d ^ a, 16);
        c += d; b = Rotl(b ^ c, 12);
        a += b; d = Rotl(d ^ a, 8);
        c += d; b = Rotl(b ^ c, 7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Rotl(uint x, int n) => (x << n) | (x >> (32 - n));
}

