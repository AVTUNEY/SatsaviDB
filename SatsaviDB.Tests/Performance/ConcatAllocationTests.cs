using System.Text;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ConcatAllocationTests
{
    [Fact]
    public void DestinationBuffer_IsReusedAcrossRows()
    {
        Mem left = Text("left");
        Mem right = Text("right");
        var result = new Mem();
        try
        {
            VdbeExecutor.ConcatOp(left, right, ref result);
            byte[] firstBuffer = result.Z!;

            VdbeExecutor.ConcatOp(left, right, ref result);

            Assert.Same(firstBuffer, result.Z);
            Assert.Equal("leftright", Decode(result));
        }
        finally
        {
            left.Release();
            right.Release();
            result.Release();
        }
    }

    [Fact]
    public void DestinationMayAliasEitherOperand()
    {
        Mem left = Text("left");
        Mem right = Text("-a-much-longer-right-value");
        try
        {
            VdbeExecutor.ConcatOp(left, right, ref left);
            Assert.Equal("left-a-much-longer-right-value", Decode(left));

            Mem prefix = Text("prefix-");
            try
            {
                VdbeExecutor.ConcatOp(prefix, right, ref right);
                Assert.Equal("prefix--a-much-longer-right-value", Decode(right));
            }
            finally
            {
                prefix.Release();
            }
        }
        finally
        {
            left.Release();
            right.Release();
        }
    }

    [Fact]
    public void NumericTemporary_ProducesCorrectText()
    {
        Mem left = Text("id=");
        var number = new Mem();
        number.SetInt64(123456789);
        var result = new Mem();
        try
        {
            VdbeExecutor.ConcatOp(left, number, ref result);
            Assert.Equal("id=123456789", Decode(result));
        }
        finally
        {
            left.Release();
            result.Release();
        }
    }

    private static Mem Text(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        var mem = new Mem();
        mem.SetStringSpan(bytes);
        return mem;
    }

    private static string Decode(in Mem value)
        => Encoding.UTF8.GetString(value.Z!, 0, value.N);
}
