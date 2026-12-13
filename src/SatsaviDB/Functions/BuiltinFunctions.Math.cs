using System;
using System.Globalization;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal static partial class BuiltinFunctions
{
    private static void Abs(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            long v = args[0].I;
            if (v == long.MinValue) { ctx.SetError("integer overflow"); return; }
            ctx.SetInt64(v < 0 ? -v : v);
            return;
        }
        double r = Dbl(args[0]);
        ctx.SetDouble(r < 0 ? -r : r);
    }

    private static void Round(SatsaviContext ctx, Mem[] args)
    {
        int digits = 0;
        if (ctx.ArgCount >= 2)
        {
            if (IsNull(args[1])) { ctx.SetNull(); return; }
            digits = (int)Math.Clamp(Int64(args[1]), 0, 30);
        }
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        double r = Dbl(args[0]);
        if (r == 0.0) r = 0.0;
        bool hasFraction = r >= -4503599627370496.0 && r <= 4503599627370496.0;
        if (hasFraction && digits == 0)
            r = (long)(r + (r < 0 ? -0.5 : 0.5));
        else if (hasFraction)
            r = double.Parse(r.ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        ctx.SetDouble(r);
    }

    private static void Sign(SatsaviContext ctx, Mem[] args)
    {
        if (SqlNumericText.NumericType(args[0], out _, out double v) == SqlNumericKind.None) { ctx.SetNull(); return; }
        ctx.SetInt64(v < 0 ? -1 : v > 0 ? 1 : 0);
    }

    private static void RandomBlob(SatsaviContext ctx, Mem[] args)
    {
        long n = Math.Max(1, Int64(args[0]));
        if (n > SatsaviLimits.MaxLength) throw new SatsaviException("string or blob too big", ResultCode.TooBig);
        var buf = new byte[n];
        _rng.NextBytes(buf);
        ctx.SetBlob(buf);
    }

    private static void ZeroBlob(SatsaviContext ctx, Mem[] args)
    {
        long n = Math.Max(0, Int64(args[0]));
        if (n > SatsaviLimits.MaxLength) throw new SatsaviException("string or blob too big", ResultCode.TooBig);
        ctx.SetBlob(new byte[n]);
    }

    private static void MathCeil(SatsaviContext ctx, Mem[] args) => MathIntegral(ctx, args, Math.Ceiling);

    private static void MathFloor(SatsaviContext ctx, Mem[] args) => MathIntegral(ctx, args, Math.Floor);

    private static void MathTrunc(SatsaviContext ctx, Mem[] args) => MathIntegral(ctx, args, Math.Truncate);

    private static void MathIntegral(SatsaviContext ctx, Mem[] args, Func<double, double> fn)
    {
        switch (SqlNumericText.NumericType(args[0], out long integer, out double real))
        {
            case SqlNumericKind.Integer:
                ctx.SetInt64(integer);
                break;
            case SqlNumericKind.Real:
                SetMathResult(ctx, fn(real));
                break;
            default:
                ctx.SetNull();
                break;
        }
    }

    private static void Math1(SatsaviContext ctx, Mem[] args, Func<double, double> fn)
    {
        if (SqlNumericText.NumericType(args[0], out _, out double x) == SqlNumericKind.None) { ctx.SetNull(); return; }
        SetMathResult(ctx, fn(x));
    }

    private static void Math2(SatsaviContext ctx, Mem[] args, Func<double, double, double> fn)
    {
        if (SqlNumericText.NumericType(args[0], out _, out double x) == SqlNumericKind.None ||
            SqlNumericText.NumericType(args[1], out _, out double y) == SqlNumericKind.None)
        {
            ctx.SetNull();
            return;
        }
        SetMathResult(ctx, fn(x, y));
    }

    private static void SetMathResult(SatsaviContext ctx, double value)
    {
        if (double.IsNaN(value)) ctx.SetNull();
        else ctx.SetDouble(value);
    }

    private static void MathSqrt(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Sqrt);

    private static void MathCbrt(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Cbrt);

    private static void MathPow(SatsaviContext ctx, Mem[] args) => Math2(ctx, args, Math.Pow);

    private static void MathExp(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Exp);

    private static void MathLn(SatsaviContext ctx, Mem[] args) => MathLogOf(ctx, args, Math.Log);

    private static void MathLog2(SatsaviContext ctx, Mem[] args) => MathLogOf(ctx, args, Math.Log2);

    private static void MathLog10(SatsaviContext ctx, Mem[] args) => MathLogOf(ctx, args, Math.Log10);

    private static void MathLogOf(SatsaviContext ctx, Mem[] args, Func<double, double> fn)
    {
        if (SqlNumericText.NumericType(args[0], out _, out double x) == SqlNumericKind.None || x <= 0.0) { ctx.SetNull(); return; }
        SetMathResult(ctx, fn(x));
    }

    private static double NumberPrefix(in Mem value)
        => SqlNumericText.NumericType(value, out _, out double number) == SqlNumericKind.None &&
           (value.Flags & (MemFlags.Str | MemFlags.Blob)) != 0 && value.Z != null
            ? SqlNumericText.PrefixDouble(value.Z.AsSpan(0, value.N))
            : number;

    private static void MathLog(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount == 1)
        {
            MathLogOf(ctx, args, Math.Log10);
            return;
        }
        if (SqlNumericText.NumericType(args[0], out _, out double b) == SqlNumericKind.None || b <= 0.0 ||
            IsNull(args[1]))
        {
            ctx.SetNull();
            return;
        }

        double x = NumberPrefix(args[1]);
        if (x <= 0.0)
        {
            ctx.SetNull();
            return;
        }

        double logBase = Math.Log(b);
        if (logBase <= 0.0) { ctx.SetNull(); return; }
        SetMathResult(ctx, Math.Log(x) / logBase);
    }

    private static void MathPi(SatsaviContext ctx, Mem[] args)
        => ctx.SetDouble(Math.PI);

    private static void MathSin(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Sin);

    private static void MathCos(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Cos);

    private static void MathTan(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Tan);

    private static void MathAsin(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Asin);

    private static void MathAcos(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Acos);

    private static void MathAtan(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Atan);

    private static void MathAtan2(SatsaviContext ctx, Mem[] args) => Math2(ctx, args, Math.Atan2);

    private static void MathDegrees(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, static x => x * (180.0 / Math.PI));

    private static void MathRadians(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, static x => x * (Math.PI / 180.0));

    private static void MathCot(SatsaviContext ctx, Mem[] args)
        => Math1(ctx, args, static x => Math.Tan(x) == 0.0 ? double.NaN : 1.0 / Math.Tan(x));

    private static void MathMod(SatsaviContext ctx, Mem[] args) => Math2(ctx, args, static (x, y) => x % y);

    private static void MathHypot(SatsaviContext ctx, Mem[] args)
        => Math2(ctx, args, static (x, y) => Math.Sqrt(x * x + y * y));

    private static void MathSinh(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Sinh);

    private static void MathCosh(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Cosh);

    private static void MathTanh(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Tanh);

    private static void MathAsinh(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Asinh);

    private static void MathAcosh(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Acosh);

    private static void MathAtanh(SatsaviContext ctx, Mem[] args) => Math1(ctx, args, Math.Atanh);

    private static void MathRemainder(SatsaviContext ctx, Mem[] args) => Math2(ctx, args, Math.IEEERemainder);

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
