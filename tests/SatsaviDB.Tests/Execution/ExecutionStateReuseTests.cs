using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ExecutionStateReuseTests
{
    [Fact]
    public void CloneTemplate_ResetsEveryRegisterFieldOfAReusedClone()
    {
        var template = new Vdbe { AMem = new Mem[3], AVar = new Mem[2] };
        Vdbe first = template.CloneTemplate();
        byte[] previousOwnerBytes = [1, 2, 3];
        first.AMem[1] = new Mem { Z = previousOwnerBytes, N = 3, Flags = MemFlags.Null, Obj = new object(), I = 7 };
        first.AVar[0] = new Mem { Z = previousOwnerBytes, N = 3, Flags = MemFlags.Int, XDel = static _ => { } };
        first.ReturnObjectToPool();

        Vdbe second = template.CloneTemplate();

        Assert.Same(first, second);
        foreach (Mem register in second.AMem)
            AssertPristine(register);
        foreach (Mem variable in second.AVar)
            AssertPristine(variable);
    }

    private static void AssertPristine(Mem mem)
    {
        Assert.Equal(MemFlags.Null, mem.Flags);
        Assert.Null(mem.Z);
        Assert.Equal(0, mem.N);
        Assert.Null(mem.Obj);
        Assert.Null(mem.XDel);
        Assert.Null(mem.RowSet);
        Assert.Equal(0L, mem.I);
    }
}
