using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static class TclCompiler
{
    internal static void Compile(BeginStmt beg, VdbeBuilder b)
    {
        int mode = beg.Mode switch
        {
            TransactionMode.Immediate => 1,
            TransactionMode.Exclusive => 2,
            _ => 0,
        };
        b.AddOp3(Opcode.Transaction, 0, mode, 0);

        b.AddOp1(Opcode.AutoCommit, 0);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void Compile(CommitStmt _, VdbeBuilder b)
    {
        b.AddOp1(Opcode.AutoCommit, 1);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void Compile(RollbackStmt rb, VdbeBuilder b)
    {
        if (rb.Savepoint != null)
        {
            b.AddOp4Str(Opcode.Savepoint, 2, 0, 0, rb.Savepoint);
        }
        else
        {
            b.AddOp2(Opcode.AutoCommit, 1, 1);
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void Compile(SavepointStmt sp, VdbeBuilder b)
    {
        b.AddOp4Str(Opcode.Savepoint, 0, 0, 0, sp.Name);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void Compile(ReleaseStmt rel, VdbeBuilder b)
    {
        b.AddOp4Str(Opcode.Savepoint, 1, 0, 0, rel.Name);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }
}

