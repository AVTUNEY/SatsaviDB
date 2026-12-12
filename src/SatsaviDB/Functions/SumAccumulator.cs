using System.Runtime.CompilerServices;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal struct SumAccumulator
{
    private const long ExactDoubleLimit = 4503599627370496L;

    public long IntegerSum;
    public double RealSum;
    public double Error;
    public long Count;
    public bool Approximate;
    public bool Overflow;

    public readonly bool HasValue => Count > 0;

    public readonly bool IntegerOverflow => Approximate && Overflow;

    public readonly double RealTotal
    {
        get
        {
            if (!Approximate)
                return IntegerSum;
            return double.IsFinite(Error) ? RealSum + Error : RealSum;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(in Mem value)
    {
        if ((value.Flags & MemFlags.Null) != 0)
            return;
        if (IsInteger(in value, out long integer))
            AddInteger(integer);
        else
            AddReal(SqlNumericText.ValueDouble(in value));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddInteger(long value)
    {
        Count++;
        if (Approximate)
        {
            StepInteger(value);
            return;
        }

        long sum = unchecked(IntegerSum + value);
        if (((IntegerSum ^ sum) & (value ^ sum)) < 0)
        {
            Overflow = true;
            StartApproximate();
            StepInteger(value);
            return;
        }

        IntegerSum = sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddReal(double value)
    {
        Count++;
        if (!Approximate)
            StartApproximate();
        else
            Overflow = false;
        Step(value);
    }

    public void Remove(in Mem value)
    {
        if ((value.Flags & MemFlags.Null) != 0 || Count == 0)
            return;
        if (IsInteger(in value, out long integer))
            RemoveInteger(integer);
        else
            RemoveReal(SqlNumericText.ValueDouble(in value));
    }

    public void RemoveInteger(long integer)
    {
        if (Count == 0)
            return;
        Count--;
        if (!Approximate)
        {
            long difference = unchecked(IntegerSum - integer);
            if (((IntegerSum ^ integer) & (IntegerSum ^ difference)) < 0)
            {
                Overflow = true;
                Approximate = true;
            }
            else
            {
                IntegerSum = difference;
            }
            return;
        }

        if (integer != long.MinValue)
        {
            StepInteger(-integer);
        }
        else
        {
            StepInteger(long.MaxValue);
            StepInteger(1);
        }
    }

    public void RemoveReal(double value)
    {
        if (Count == 0)
            return;
        Count--;
        if (!Approximate)
            StartApproximate();
        Step(-value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsInteger(in Mem value, out long integer)
    {
        integer = value.I;
        if ((value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return true;
        if ((value.Flags & MemFlags.Real) != 0)
            return false;
        return SqlNumericText.NumericType(in value, out integer, out _) == SqlNumericKind.Integer;
    }

    private void StartApproximate()
    {
        Approximate = true;
        if (IntegerSum <= -ExactDoubleLimit || IntegerSum >= ExactDoubleLimit)
        {
            long small = IntegerSum % 16384;
            RealSum = IntegerSum - small;
            Error = small;
        }
        else
        {
            RealSum = IntegerSum;
            Error = 0.0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StepInteger(long value)
    {
        if (value <= -ExactDoubleLimit || value >= ExactDoubleLimit)
        {
            long small = value % 16384;
            Step(value - small);
            Step(small);
        }
        else
        {
            Step(value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Step(double value)
    {
        double sum = RealSum;
        double total = sum + value;
        if (Math.Abs(sum) > Math.Abs(value))
            Error += (sum - total) + value;
        else
            Error += (value - total) + sum;
        RealSum = total;
    }
}
