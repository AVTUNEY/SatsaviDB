namespace SatsaviDB.Storage;

internal sealed class Bitvec
{
    private const int SZ = 512;
    private const int USIZE = SZ - 12;
    private const int NELEM = USIZE;
    private const int NBIT = NELEM * 8;
    private const int NINT = USIZE / 4;
    private const int MXHASH = NINT / 2;
    private const int NPTR = USIZE / 8;

    private uint _iSize;
    private uint _nSet;
    private uint _iDivisor;

    private readonly byte[] _aBitmap;
    private readonly uint[] _aHash;
    private readonly Bitvec?[] _apSub;

    public Bitvec(uint iSize)
    {
        _iSize = iSize;
        _nSet = 0;
        _iDivisor = 0;
        _aBitmap = new byte[NELEM];
        _aHash = new uint[NINT];
        _apSub = new Bitvec?[NPTR];
    }

    public bool Test(uint i)
    {
        if (i == 0 || i > _iSize) return false;
        i--;
        if (_iDivisor > 0)
        {
            uint sub = i / _iDivisor;
            if (sub >= NPTR || _apSub[sub] == null) return false;
            return _apSub[sub]!.Test(i % _iDivisor + 1);
        }
        if (_iSize <= NBIT)
        {
            return (_aBitmap[i / 8] & (1 << (int)(i % 8))) != 0;
        }

        uint h = Hash(i + 1);
        while (_aHash[h] != 0)
        {
            if (_aHash[h] == i + 1) return true;
            h = (h + 1) % NINT;
        }
        return false;
    }

    public ResultCode Set(uint i)
    {
        if (i == 0 || i > _iSize) return ResultCode.OK;

        if (_iDivisor > 0)
        {
            uint sub = (i - 1) / _iDivisor;
            if (sub >= NPTR) return ResultCode.OK;
            _apSub[sub] ??= new Bitvec(_iDivisor);
            return _apSub[sub]!.Set((i - 1) % _iDivisor + 1);
        }

        if (_iSize <= NBIT)
        {
            uint bit = i - 1;
            _aBitmap[bit / 8] |= (byte)(1 << (int)(bit % 8));
            return ResultCode.OK;
        }

        uint h = Hash(i);
        while (_aHash[h] != 0 && _aHash[h] != i)
            h = (h + 1) % NINT;

        if (_aHash[h] == i) return ResultCode.OK;

        _nSet++;
        if (_nSet >= MXHASH)
        {

            _iDivisor = (uint)((_iSize + NPTR - 1) / NPTR);
            Array.Clear(_aHash, 0, NINT);
            _nSet = 0;
        }
        else
        {
            _aHash[h] = i;
        }
        return ResultCode.OK;
    }

    public void Clear(uint i, Bitvec? scratch)
    {
        if (i == 0 || i > _iSize) return;

        if (_iDivisor > 0)
        {
            uint sub = (i - 1) / _iDivisor;
            if (sub < NPTR) _apSub[sub]?.Clear((i - 1) % _iDivisor + 1, scratch);
            return;
        }

        if (_iSize <= NBIT)
        {
            uint bit = i - 1;
            _aBitmap[bit / 8] &= (byte)~(1 << (int)(bit % 8));
            return;
        }

        if (!Test(i)) return;
        Array.Clear(_aHash, 0, NINT);
        _nSet = 0;
    }

    public uint Size => _iSize;

    public void ResetTo(uint newSize)
    {
        _iSize = newSize;
        _nSet = 0;
        _iDivisor = 0;
        Array.Clear(_aBitmap, 0, _aBitmap.Length);
        Array.Clear(_aHash, 0, _aHash.Length);
        for (int i = 0; i < _apSub.Length; i++)
            _apSub[i] = null;
    }

    private static uint Hash(uint x) => (x * 1) % NINT;
}

