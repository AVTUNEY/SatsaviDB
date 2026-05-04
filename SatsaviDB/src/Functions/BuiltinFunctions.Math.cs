using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Common;
using SatsaviDB.Utils.Codecs;
using SatsaviDB.Utils.Memory;
using SatsaviDB.Vdbe;
using SatsaviDB.Compiler;

namespace SatsaviDB.Functions;

internal static partial class BuiltinFunctions
{
    private static void Abs(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            long v = args[0].I;
            ctx.SetInt64(v < 0 ? (v == long.MinValue ? long.MaxValue : -v) : v);
        }
        else ctx.SetDouble(Math.Abs(Dbl(args[0])));
    }

    private static void Round(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        int digits = args.Length >= 2 ? (int)Int64(args[1]) : 0;
        double v = Dbl(args[0]);
        ctx.SetDouble(Math.Round(v, Math.Clamp(digits, 0, 30), MidpointRounding.AwayFromZero));
    }

    private static void Sign(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            ctx.SetInt64(args[0].I < 0 ? -1 : args[0].I > 0 ? 1 : 0);
        else
        {
            double v = Dbl(args[0]);
            ctx.SetDouble(double.IsNaN(v) ? double.NaN : v < 0 ? -1.0 : v > 0 ? 1.0 : 0.0);
        }
    }

    private static void RandomBlob(SatsaviContext ctx, Mem[] args)
    {
        var n = (int)Math.Max(0, Math.Min(Int64(args[0]), 1_000_000));
        var buf = new byte[n];
        _rng.NextBytes(buf);
        ctx.SetBlob(buf);
    }

    private static void ZeroBlob(SatsaviContext ctx, Mem[] args)
    {
        var n = (int)Math.Max(0, Math.Min(Int64(args[0]), 1_000_000));
        ctx.SetBlob(new byte[n]);
    }

    private static void MathCeil(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Ceiling(Dbl(args[0])));
    }

    private static void MathFloor(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Floor(Dbl(args[0])));
    }

    private static void MathTrunc(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Truncate(Dbl(args[0])));
    }

    private static void MathSqrt(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Sqrt(Dbl(args[0])));
    }

    private static void MathCbrt(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Cbrt(Dbl(args[0])));
    }

    private static void MathPow(SatsaviContext ctx, Mem[] args)1
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Pow(Dbl(args[0]), Dbl(args[1])));
    }

    private static void MathExp(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Exp(Dbl(args[0])));
    }

    private static void MathLn(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Log(Dbl(args[0])));
    }

    private static void MathLog(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 1)
        {
            if (IsNull(args[0])) { ctx.SetNull(); return; }
            ctx.SetDouble(Math.Log10(Dbl(args[0])));
        }
        else
        {
            if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
            double b = Dbl(args[0]);
            double x = Dbl(args[1]);
            ctx.SetDouble(Math.Log(x, b));
        }
    }

    private static void MathLog2(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Log2(Dbl(args[0])));
    }

    private static void MathLog10(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Log10(Dbl(args[0])));
    }

    private static void MathPi(SatsaviContext ctx, Mem[] args)
        => ctx.SetDouble(Math.PI);

    private static void MathSin(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Sin(Dbl(args[0])));
    }

    private static void MathCos(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Cos(Dbl(args[0])));
    }

    private static void MathTan(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Tan(Dbl(args[0])));
    }

    private static void MathAsin(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Asin(Dbl(args[0])));
    }

    private static void MathAcos(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Acos(Dbl(args[0])));
    }

    private static void MathAtan(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Atan(Dbl(args[0])));
    }

    private static void MathAtan2(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Atan2(Dbl(args[0]), Dbl(args[1])));
    }

    private static void MathDegrees(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Dbl(args[0]) * (180.0 / Math.PI));
    }

    private static void MathRadians(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Dbl(args[0]) * (Math.PI / 180.0));
    }

    private static void MathCot(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        double t = Math.Tan(Dbl(args[0]));
        ctx.SetDouble(t == 0.0 ? double.NaN : 1.0 / t);
    }

    private static void MathMod(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        bool bothInt = (args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 &&
                       (args[1].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        if (bothInt)
        {
            long b = args[1].I;
            if (b == 0) { ctx.SetNull(); return; }
            ctx.SetInt64(args[0].I % b);
        }
        else
        {
            double b2 = Dbl(args[1]);
            if (b2 == 0.0) { ctx.SetNull(); return; }
            ctx.SetDouble(Dbl(args[0]) % b2);
        }
    }

    private static void MathHypot(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Sqrt(Dbl(args[0]) * Dbl(args[0]) + Dbl(args[1]) * Dbl(args[1])));
    }

    private static void MathSinh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Sinh(Dbl(args[0]))); }

    private static void MathCosh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Cosh(Dbl(args[0]))); }

    private static void MathTanh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Tanh(Dbl(args[0]))); }

    private static void MathAsinh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Asinh(Dbl(args[0]))); }

    private static void MathAcosh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Acosh(Dbl(args[0]))); }

    private static void MathAtanh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Atanh(Dbl(args[0]))); }

    private static void MathRemainder(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.IEEERemainder(Dbl(args[0]), Dbl(args[1])));
    }

    private static void FnParseInt(SatsaviContext ctx, Mem[] args)
    {
        string s = Str(args[0]) ?? "";
        ctx.SetInt64(long.TryParse(s, out long v) ? v : 0);
    }

    private static void FnParseReal(SatsaviContext ctx, Mem[] args)
    {
        string s = Str(args[0]) ?? "";
        ctx.SetDouble(double.TryParse(s, System.Globalization.NumberStyles.Any,
            CultureInfo.InvariantCulture, out double v) ? v : 0.0);
    }
}
