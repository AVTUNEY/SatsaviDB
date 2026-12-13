using System.Buffers;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private TriggerProgramState _triggerProgram;
    private bool _triggerIgnoredRow;

    private void ExecuteTriggerStatement(in VdbeOp op, Mem[] aMem)
    {
        if (_v.Db is not global::SatsaviDB.SatsaviConnection connection)
            return;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = (op.P5 & VdbeOpFlags.TriggerStatement) != 0
            ? ExecuteTriggerProgramStatement(in op, aMem, connection)
            : ExecuteNestedActionStatement(in op, aMem, connection);
        InvalidateCursorsAfterNestedStatement();
        failure?.Throw();
    }

    private void InvalidateCursorsAfterNestedStatement()
    {
        var cursors = _v.ApCsr;
        for (int i = 0; i < cursors.Length; i++)
        {
            var cursor = cursors[i];
            if (cursor?.PBtCursor == null)
                continue;
            if (cursor.PBtCursor.EState == CursorState.Valid)
                cursor.PBtCursor.EState = CursorState.Invalid;
            InvalidateCursorRowCache(cursor);
            ClearRowidExistsCaches(cursor.PgnoRoot);
        }

        _v.CacheCtr++;
    }

    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? ExecuteNestedActionStatement(in VdbeOp op,
        Mem[] aMem, global::SatsaviDB.SatsaviConnection connection)
    {
        long lastInsertRowid = connection.LastInsertRowid;
        long changes = connection.Changes;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        try
        {
            RunTriggerStatement(in op, aMem, connection);
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
        }
        finally
        {
            connection.LastInsertRowid = lastInsertRowid;
            connection.Changes = changes;
        }

        return failure;
    }

    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? ExecuteTriggerProgramStatement(in VdbeOp op,
        Mem[] aMem, global::SatsaviDB.SatsaviConnection connection)
    {
        try
        {
            if ((op.P5 & VdbeOpFlags.TriggerProgramStart) != 0)
                BeginTriggerProgram(connection, GetOrCreateTriggerCommands(connection, op.P4.Z!).ProgramKey);
            if (!_triggerProgram.Skipped && !_triggerProgram.IgnoresRow)
                RunTriggerStatement(in op, aMem, connection);
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            EndTriggerProgram(connection);
            return System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
        }
        catch
        {
            EndTriggerProgram(connection);
            throw;
        }

        if ((op.P5 & VdbeOpFlags.TriggerProgramEnd) != 0)
            EndTriggerProgram(connection);
        return null;
    }

    private void BeginTriggerProgram(global::SatsaviDB.SatsaviConnection connection, string programKey)
    {
        _triggerProgram = new TriggerProgramState
        {
            Active = true,
            SavedLastInsertRowid = connection.LastInsertRowid,
            SavedChanges = connection.Changes,
        };
        if (!connection.RecursiveTriggers && connection.IsTriggerProgramRunning(programKey))
        {
            _triggerProgram.Skipped = true;
            return;
        }

        if (connection.TriggerProgramDepth >= global::SatsaviDB.SatsaviLimits.MaxTriggerDepth ||
            !System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            _triggerProgram = default;
            throw new global::SatsaviDB.SatsaviException("too many levels of trigger recursion", ResultCode.Error);
        }

        connection.PushTriggerProgram(programKey);
        _triggerProgram.Pushed = true;
    }

    private void EndTriggerProgram(global::SatsaviDB.SatsaviConnection connection)
    {
        if (!_triggerProgram.Active)
            return;
        if (_triggerProgram.Pushed)
            connection.PopTriggerProgram();
        connection.LastInsertRowid = _triggerProgram.SavedLastInsertRowid;
        connection.Changes = _triggerProgram.SavedChanges;
        _triggerIgnoredRow = _triggerProgram.IgnoresRow;
        _triggerProgram = default;
    }

    private struct TriggerProgramState
    {
        internal bool Active;
        internal bool Skipped;
        internal bool Pushed;
        internal bool IgnoresRow;
        internal long SavedLastInsertRowid;
        internal long SavedChanges;
    }

    private void RunTriggerStatement(in VdbeOp op, Mem[] aMem, global::SatsaviDB.SatsaviConnection connection)
    {
        if (string.IsNullOrEmpty(op.P4.Z))
            return;
        var commands = GetOrCreateTriggerCommands(connection, op.P4.Z);
        if (commands.ReadsRowValues && op.P2 > 0)
        {
            commands.WhenCommand?.DiscardCompiledStatement();
            commands.BodyCommand?.DiscardCompiledStatement();
        }

        bool evaluatesWhen = (op.P5 & VdbeOpFlags.TriggerStatement) == 0 ||
                             (op.P5 & VdbeOpFlags.TriggerProgramStart) != 0;
        if (op.P2 <= 0 || string.IsNullOrEmpty(commands.TableName))
        {
            RunTriggerCommands(commands, evaluatesWhen, connection);
            return;
        }

        var schema = connection.Schema;
        var table = schema.FindTableByKey(commands.TableName);
        if (table == null)
            return;
        var outerTable = schema.TriggerTableInfo;
        var outerNewRow = schema.TriggerNewRow;
        var outerOldRow = schema.TriggerOldRow;
        using var newRow = op.P1 > 0 ? MemArrayPool.RentRaii(op.P2) : default;
        using var oldRow = op.P3 > 0 ? MemArrayPool.RentRaii(op.P2) : default;
        try
        {
            schema.TriggerTableInfo = table;
            schema.TriggerNewRow = op.P1 > 0 ? ShareTriggerRow(aMem, op.P1, op.P2, newRow.Array) : null;
            schema.TriggerOldRow = op.P3 > 0 ? ShareTriggerRow(aMem, op.P3, op.P2, oldRow.Array) : null;
            RunTriggerCommands(commands, evaluatesWhen, connection);
        }
        finally
        {
            schema.TriggerNewRow = outerNewRow;
            schema.TriggerOldRow = outerOldRow;
            schema.TriggerTableInfo = outerTable;
        }
    }

    private static Mem[] ShareTriggerRow(Mem[] registers, int firstRegister, int columnCount, Mem[] row)
    {
        for (int i = 0; i < columnCount; i++)
        {
            int register = firstRegister + i;
            if (register < registers.Length)
                ShallowCopy(registers[register], ref row[i]);
            else
                row[i].SetNull();
        }

        return row;
    }

    private void RunTriggerCommands(
        TriggerCommandSet commands, bool evaluatesWhen, global::SatsaviDB.SatsaviConnection connection)
    {
        connection.EnterNestedStatement();
        try
        {
            if (evaluatesWhen && commands.WhenCommand != null && commands.WhenCommand.ExecuteScalar() is not 1L)
            {
                _triggerProgram.Skipped = true;
                return;
            }

            commands.BodyCommand?.ExecuteNonQuery();
            if (connection.TakeRowIgnoreRequest())
                _triggerProgram.IgnoresRow = true;
        }
        finally
        {
            connection.LeaveNestedStatement();
        }
    }

    private TriggerCommandSet GetOrCreateTriggerCommands(
        global::SatsaviDB.SatsaviConnection connection, string encoded)
    {
        if (_frame.TriggerCommands.TryGetValue(encoded, out var cached))
            return cached;

        string programKey = string.Empty;
        string target = encoded;
        int programEnd = encoded.IndexOf('\x03');
        int sep0 = encoded.IndexOf('\x01');
        if (programEnd >= 0 && (sep0 < 0 || programEnd < sep0))
        {
            programKey = encoded[..programEnd];
            target = encoded[(programEnd + 1)..];
        }

        int sep1 = target.IndexOf('\x01');
        string tableName = sep1 >= 0 ? target[..sep1] : string.Empty;
        string rest = sep1 >= 0 ? target[(sep1 + 1)..] : target;
        int sep2 = rest.IndexOf('\x02');
        string whenSql = sep2 >= 0 ? rest[..sep2] : string.Empty;
        string sql = sep2 >= 0 ? rest[(sep2 + 1)..] : rest;

        SatsaviCommand? whenCommand = null;
        SatsaviCommand? bodyCommand = null;
        try
        {
            if (!string.IsNullOrEmpty(whenSql))
            {
                whenCommand = connection.CreateCommand();
                whenCommand.BypassOperationLease = true;
                whenCommand.CommandText =
                    $"SELECT CASE WHEN ({whenSql}) THEN 1 ELSE 0 END";
            }
            if (!string.IsNullOrEmpty(sql))
            {
                bodyCommand = connection.CreateCommand();
                bodyCommand.BypassOperationLease = true;
                bodyCommand.CommandText = sql;
            }

            var commands = new TriggerCommandSet
            {
                TableName = tableName,
                ProgramKey = programKey,
                WhenCommand = whenCommand,
                BodyCommand = bodyCommand,
                ReadsRowValues = ReferencesTriggerRow(whenSql) || ReferencesTriggerRow(sql),
            };
            _frame.TriggerCommands.Add(encoded, commands);
            return commands;
        }
        catch
        {
            whenCommand?.Dispose();
            bodyCommand?.Dispose();
            throw;
        }
    }

    private static bool ReferencesTriggerRow(string sql)
        => sql.Contains("NEW.", StringComparison.OrdinalIgnoreCase) ||
           sql.Contains("OLD.", StringComparison.OrdinalIgnoreCase) ||
           sql.Contains("\"NEW\"", StringComparison.OrdinalIgnoreCase) ||
           sql.Contains("\"OLD\"", StringComparison.OrdinalIgnoreCase);

    private void ExecuteSubquery(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            string? sqSql = op.P4.Z;
            if (string.IsNullOrEmpty(sqSql)) break;
            if (!(_v.Db is global::SatsaviDB.SatsaviConnection sqConn)) break;

            int mode = op.P2 & 0xFF;
            var inAffinity = (Affinity)((op.P2 >> 8) & 0xFF);
            int inCollation = (op.P2 >> 16) & 0x3;
            bool keepFirstPerBranch = mode != 4 && (op.P2 & CompoundKeepsFirstPerBranch) != 0;
            var cacheKey = sqSql;
            bool correlated = op.P5 > 0;

            if (mode == 0 && (op.P2 & SubqueryRowsOnDemand) != 0 && _v.Cursor(op.P1) is { HasEphemeralStore: true } reader)
            {
                SatsaviStatement source = GetOrPrepareStatement(sqConn, $"{sqSql}\0{op.P1}", sqSql);
                BindSubqueryArguments(source, aMem, op.P3, op.P5);
                source.Vdbe.NoAutoCommit = true;
                reader.ReadEphemeralRowsOnDemand(source);
                break;
            }

            if (mode == 4)
            {
                if (correlated)
                    aMem[op.P1].ReleaseTransientCollections();
                if (aMem[op.P1].Obj is HashSet<string> evaluatedSet)
                {
                    SetInSubqueryRegister(ref aMem[op.P1], evaluatedSet);
                    break;
                }

                if (aMem[op.P1].Obj != null) break;
                var inSet = EphemeralSetPool.Rent();
                var inSub = GetOrPrepareStatement(sqConn, cacheKey, sqSql);
                BindSubqueryArguments(inSub, aMem, op.P3, op.P5);
                inSub.Vdbe.NoAutoCommit = true;
                while (StepSubquery(inSub))
                {
                    var inRow = inSub.Vdbe.PResultRow;
                    if (inRow != null && inSub.Vdbe.NResColumn > 0)
                        inSet.Add(InSubqueryKey(inRow[0], inAffinity, inCollation));
                }

                SetInSubqueryRegister(ref aMem[op.P1], inSet);
                break;
            }

            if (mode == 2)
            {
                if (!correlated && (op.P2 & SubqueryResultChanges) == 0 && _frame.ScalarSubqueryCache.TryGetValue(cacheKey, out Mem? cachedScalar))
                {
                    if (cachedScalar.HasValue)
                        Copy(cachedScalar.Value, ref aMem[op.P1]);
                    else
                        aMem[op.P1].SetNull();
                    break;
                }

                var sub2 = GetOrPrepareStatement(sqConn, cacheKey, sqSql);
                BindSubqueryArguments(sub2, aMem, op.P3, op.P5);
                sub2.Vdbe.NoAutoCommit = true;
                if (StepSubquery(sub2))
                {
                    var row = sub2.Vdbe.PResultRow;
                    if (row != null && sub2.Vdbe.NResColumn > 0)
                    {
                        Copy(row[0], ref aMem[op.P1]);
                        if (!correlated)
                            _frame.ScalarSubqueryCache[cacheKey] = row[0];
                    }
                    else
                    {
                        aMem[op.P1].SetNull();
                        if (!correlated)
                            _frame.ScalarSubqueryCache[cacheKey] = null;
                    }
                }
                else
                {
                    aMem[op.P1].SetNull();
                    if (!correlated)
                        _frame.ScalarSubqueryCache[cacheKey] = null;
                }
                break;
            }

            var sub = GetOrPrepareStatement(sqConn, cacheKey, sqSql);
            BindSubqueryArguments(sub, aMem, op.P3, op.P5);
            sub.Vdbe.NoAutoCommit = true;

            if (mode != 3 && _v.Cursor(op.P1) is { CompoundRows: { } collatedRows } collatedCursor)
            {
                ExecuteCollatedCompoundBranch(collatedCursor, collatedRows, mode, keepFirstPerBranch, sub);
                break;
            }

            if (mode == 3)
            {
                aMem[op.P1].SetInt64(StepSubquery(sub) ? 1L : 0L);
            }
            else if (mode == 5)
            {
                var eph = _v.Cursor(op.P1);
                if (eph?.EphRows == null) break;
                var subSet = EphemeralRowFingerprintSetPool.Rent();
                var subRows = EphemeralRecordArenaPool.Rent();
                subRows.AttachMemoryBudget(ExecutionMemory);
                var subFingerprints = EphemeralRowFingerprintListPool.Rent();
                var subIndex = EphemeralRowFingerprintIndexPool.Rent();
                try
                {
                    while (StepSubquery(sub))
                    {
                        var row = sub.Vdbe.PResultRow;
                        if (row == null || sub.Vdbe.NResColumn == 0) continue;
                        var rowSpan = row.AsSpan(0, sub.Vdbe.NResColumn);
                        var fp = MakeRowFingerprint(rowSpan);
                        var record = SerializeMemRowToArena(rowSpan, subRows);
                        int existingSub = subSet.Add(fp)
                            ? -1
                            : FindSerializedRow(subRows, subFingerprints, subIndex, fp, record.Span);
                        if (existingSub < 0)
                        {
                            subIndex.TryAdd(fp, subRows.Count);
                            subRows.Commit(record);
                            subFingerprints.Add(fp);
                        }
                        else if (!keepFirstPerBranch)
                        {
                            subRows.ReplaceRecord(existingSub, record);
                        }
                        else
                        {
                            subRows.DiscardLast(record);
                        }
                    }

                    int originalCount = eph.EphRowCount;
                    bool fingerprintsAligned = eph.EphRowFingerprints?.Count == originalCount;
                    int writeIndex = 0;
                    for (int readIndex = 0; readIndex < originalCount; readIndex++)
                    {
                        var r = eph.GetEphemeralRowSpan(readIndex);
                        var fp = fingerprintsAligned
                            ? eph.EphRowFingerprints![readIndex]
                            : MakeSerializedRowFingerprint(r);
                        int match = subSet.Contains(fp)
                            ? FindSerializedRow(subRows, subFingerprints, subIndex, fp, r)
                            : -1;
                        if (match >= 0)
                        {
                            if (writeIndex != readIndex)
                            {
                                if (eph.EphemeralArena is { } retainedArena)
                                    retainedArena.MoveRecord(readIndex, writeIndex);
                                else if (eph.EphRows is EphemeralRowList trackedRows)
                                    trackedRows.MoveTracked(readIndex, writeIndex);
                                else
                                    eph.EphRows![writeIndex] = eph.EphRows[readIndex];
                                if (fingerprintsAligned)
                                    eph.EphRowFingerprints![writeIndex] = fp;
                            }
                            writeIndex++;
                        }
                        else if (eph.EphemeralArena == null)
                        {
                            if (eph.EphRows is EphemeralRowList trackedRows)
                                trackedRows.ReturnAt(readIndex);
                            else
                                ArrayPool<byte>.Shared.Return(eph.EphRows![readIndex]);
                        }
                    }
                    TruncateCompactedCompoundRows(eph, writeIndex, originalCount, fingerprintsAligned);
                }
                finally
                {
                    EphemeralRecordArenaPool.Return(subRows);
                    EphemeralRowFingerprintSetPool.Return(subSet);
                    EphemeralRowFingerprintIndexPool.Return(subIndex);
                    EphemeralRowFingerprintListPool.Return(subFingerprints);
                }
                var ephFingerprintSet = EphemeralRowFingerprintSetPool.Rent();
                if (eph.EphRowFingerprints != null && eph.EphRowFingerprints.Count == eph.EphRowCount)
                {
                    foreach (var fp in eph.EphRowFingerprints)
                        ephFingerprintSet.Add(fp);
                }
                else
                {
                    for (int i = 0; i < eph.EphRowCount; i++)
                        ephFingerprintSet.Add(MakeSerializedRowFingerprint(eph.GetEphemeralRowSpan(i)));
                }

                EphemeralSetPool.Return(eph.EphValueSet as EphemeralStringSet);
                eph.EphValueSet = null;
                EphemeralRowFingerprintSetPool.Return(eph.EphFingerprintSet as EphemeralRowFingerprintSet);
                eph.EphFingerprintSet = ephFingerprintSet;
            }
            else if (mode == 6)
            {
                var eph = _v.Cursor(op.P1);
                if (eph?.EphRows == null) break;
                var subSet = EphemeralRowFingerprintSetPool.Rent();
                var subRows = EphemeralRecordArenaPool.Rent();
                subRows.AttachMemoryBudget(ExecutionMemory);
                var subFingerprints = EphemeralRowFingerprintListPool.Rent();
                var subIndex = EphemeralRowFingerprintIndexPool.Rent();
                try
                {
                    while (StepSubquery(sub))
                    {
                        var row = sub.Vdbe.PResultRow;
                        if (row == null || sub.Vdbe.NResColumn == 0) continue;
                        var rowSpan = row.AsSpan(0, sub.Vdbe.NResColumn);
                        var fp = MakeRowFingerprint(rowSpan);
                        var record = SerializeMemRowToArena(rowSpan, subRows);
                        if (subSet.Add(fp) ||
                            !ContainsExactSerializedRow(subRows, subFingerprints, subIndex, fp, record.Span))
                        {
                            subIndex.TryAdd(fp, subRows.Count);
                            subRows.Commit(record);
                            subFingerprints.Add(fp);
                        }
                        else
                        {
                            subRows.DiscardLast(record);
                        }
                    }

                    int originalCount = eph.EphRowCount;
                    bool fingerprintsAligned = eph.EphRowFingerprints?.Count == originalCount;
                    int writeIndex = 0;
                    for (int readIndex = 0; readIndex < originalCount; readIndex++)
                    {
                        var r = eph.GetEphemeralRowSpan(readIndex);
                        var fp = fingerprintsAligned
                            ? eph.EphRowFingerprints![readIndex]
                            : MakeSerializedRowFingerprint(r);
                        bool exactMatch = subSet.Contains(fp) &&
                            ContainsExactSerializedRow(subRows, subFingerprints, subIndex, fp, r);
                        if (!exactMatch)
                        {
                            if (writeIndex != readIndex)
                            {
                                if (eph.EphemeralArena is { } retainedArena)
                                    retainedArena.MoveRecord(readIndex, writeIndex);
                                else if (eph.EphRows is EphemeralRowList trackedRows)
                                    trackedRows.MoveTracked(readIndex, writeIndex);
                                else
                                    eph.EphRows![writeIndex] = eph.EphRows[readIndex];
                                if (fingerprintsAligned)
                                    eph.EphRowFingerprints![writeIndex] = fp;
                            }
                            writeIndex++;
                        }
                        else if (eph.EphemeralArena == null)
                        {
                            if (eph.EphRows is EphemeralRowList trackedRows)
                                trackedRows.ReturnAt(readIndex);
                            else
                                ArrayPool<byte>.Shared.Return(eph.EphRows![readIndex]);
                        }
                    }
                    TruncateCompactedCompoundRows(eph, writeIndex, originalCount, fingerprintsAligned);
                }
                finally
                {
                    EphemeralRecordArenaPool.Return(subRows);
                    EphemeralRowFingerprintSetPool.Return(subSet);
                    EphemeralRowFingerprintIndexPool.Return(subIndex);
                    EphemeralRowFingerprintListPool.Return(subFingerprints);
                }
                var ephFingerprintSet = EphemeralRowFingerprintSetPool.Rent();
                if (eph.EphRowFingerprints != null && eph.EphRowFingerprints.Count == eph.EphRowCount)
                {
                    foreach (var fp in eph.EphRowFingerprints)
                        ephFingerprintSet.Add(fp);
                }
                else
                {
                    for (int i = 0; i < eph.EphRowCount; i++)
                        ephFingerprintSet.Add(MakeSerializedRowFingerprint(eph.GetEphemeralRowSpan(i)));
                }

                EphemeralSetPool.Return(eph.EphValueSet as EphemeralStringSet);
                eph.EphValueSet = null;
                EphemeralRowFingerprintSetPool.Return(eph.EphFingerprintSet as EphemeralRowFingerprintSet);
                eph.EphFingerprintSet = ephFingerprintSet;
            }
            else if (mode == 7)
            {
                var eph = _v.Cursor(op.P1);
                if (eph?.EphRows == null) break;
                var rowIndex = EphemeralRowFingerprintIndexPool.Rent();

                try
                {
                    bool hasValidFingerprintSet =
                        eph.EphFingerprintSet != null &&
                        eph.EphRowFingerprints != null &&
                        eph.EphRowFingerprints.Count == eph.EphRowCount;

                    if (!hasValidFingerprintSet)
                    {
                        var mergeSet = EphemeralRowFingerprintSetPool.Rent();
                        var dedupedFingerprints = EphemeralRowFingerprintListPool.Rent();
                        bool transferredWorkspaces = false;
                        try
                        {
                        if (eph.EphemeralArena is { } existingArena)
                        {
                            int originalCount = existingArena.Count;
                            int writeIndex = 0;
                            for (int readIndex = 0; readIndex < originalCount; readIndex++)
                            {
                                ReadOnlySpan<byte> existingRow = existingArena.GetSpan(readIndex);
                                var fp = eph.EphRowFingerprints != null &&
                                         readIndex < eph.EphRowFingerprints.Count
                                    ? eph.EphRowFingerprints[readIndex]
                                    : MakeSerializedRowFingerprint(existingRow);
                                bool keep = mergeSet.Add(fp) ||
                                    !ContainsExactSerializedRow(
                                        existingArena, dedupedFingerprints, rowIndex, fp,
                                        existingRow, writeIndex);
                                if (!keep)
                                    continue;
                                existingArena.MoveRecord(readIndex, writeIndex);
                                rowIndex.TryAdd(fp, writeIndex);
                                dedupedFingerprints.Add(fp);
                                writeIndex++;
                            }
                            existingArena.TruncateRecords(writeIndex);
                        }
                        else
                        {
                            var dedupedRows = EphemeralRowListPool.Rent();
                            for (int i = 0; i < eph.EphRowCount; i++)
                            {
                                var existRow = eph.EphRows![i];
                                var fp = eph.EphRowFingerprints != null && i < eph.EphRowFingerprints.Count
                                    ? eph.EphRowFingerprints[i]
                                    : MakeSerializedRowFingerprint(existRow);
                                bool keep = mergeSet.Add(fp) ||
                                    !ContainsExactSerializedRow(
                                        dedupedRows, dedupedFingerprints, rowIndex, fp, existRow);
                                if (keep)
                                {
                                    rowIndex.TryAdd(fp, dedupedRows.Count);
                                    bool pooled = eph.EphRows is EphemeralRowList sourceRows && sourceRows.IsPooled(i);
                                    if (dedupedRows is EphemeralRowList destRows)
                                        destRows.AddTracked(existRow, pooled);
                                    else
                                        dedupedRows.Add(existRow);
                                    dedupedFingerprints.Add(fp);
                                }
                                else if (eph.EphRows is EphemeralRowList sourceRows)
                                {
                                    if (sourceRows.IsPooled(i))
                                        ArrayPool<byte>.Shared.Return(existRow);
                                }
                                else
                                    ArrayPool<byte>.Shared.Return(existRow);
                            }

                            if (eph.EphRows is EphemeralRowList erlDedup) erlDedup.ClearNoReturn();
                            EphemeralRowListPool.Return(eph.EphRows!);
                            eph.EphRows = dedupedRows;
                        }
                            var oldFingerprints = eph.EphRowFingerprints as EphemeralRowFingerprintList;
                            eph.EphRowFingerprints = dedupedFingerprints;
                            EphemeralRowFingerprintListPool.Return(oldFingerprints);
                            EphemeralSetPool.Return(eph.EphValueSet as EphemeralStringSet);
                            eph.EphValueSet = null;
                            EphemeralRowFingerprintSetPool.Return(eph.EphFingerprintSet as EphemeralRowFingerprintSet);
                            eph.EphFingerprintSet = mergeSet;
                            transferredWorkspaces = true;
                        }
                        finally
                        {
                            if (!transferredWorkspaces)
                            {
                                EphemeralRowFingerprintListPool.Return(dedupedFingerprints);
                                EphemeralRowFingerprintSetPool.Return(mergeSet);
                            }
                        }
                    }
                    else
                    {
                        EphemeralSetPool.Return(eph.EphValueSet as EphemeralStringSet);
                        eph.EphValueSet = null;
                        if (eph.EphemeralArena is { } arena)
                            BuildSerializedRowIndex(arena, eph.EphRowFingerprints, rowIndex);
                        else
                            BuildSerializedRowIndex(eph.EphRows!, eph.EphRowFingerprints, rowIndex);
                    }

                    var fingerprintSet = eph.EphFingerprintSet!;
                    var rowFingerprints = eph.EphRowFingerprints!;
                    int unionBranchStart = eph.EphRowCount;
                    HashSet<int>? unionReplaced = keepFirstPerBranch ? new HashSet<int>() : null;

                    while (StepSubquery(sub))
                    {
                        var row = sub.Vdbe.PResultRow;
                        if (row == null || sub.Vdbe.NResColumn == 0) continue;
                        var rowSpan = row.AsSpan(0, sub.Vdbe.NResColumn);
                        var fp = MakeRowFingerprint(rowSpan);
                        AddDistinctCompoundRow(eph, rowSpan, fp, fingerprintSet, rowFingerprints, rowIndex,
                            keepFirstPerBranch ? unionBranchStart : int.MaxValue, unionReplaced);
                    }
                }
                finally
                {
                    EphemeralRowFingerprintIndexPool.Return(rowIndex);
                }
            }
            else
            {
                var eph = _v.Cursor(op.P1);
                if (eph?.EphRows == null) break;
                bool dedup = mode == 1;
                if (dedup && eph.EphRowCount == 0)
                    eph.EnableEphemeralArena();
                if (dedup && eph.EphFingerprintSet == null)
                {
                    EphemeralSetPool.Return(eph.EphValueSet as EphemeralStringSet);
                    eph.EphValueSet = null;
                    eph.EphFingerprintSet = EphemeralRowFingerprintSetPool.Rent();
                }
                EphemeralRowFingerprintIndex? rowIndex = null;
                int branchStart = eph.EphRowCount;
                HashSet<int>? replacedInBranch = dedup && keepFirstPerBranch && branchStart > 0 ? new HashSet<int>() : null;
                if (dedup)
                {
                    rowIndex = EphemeralRowFingerprintIndexPool.Rent();
                    if (eph.EphemeralArena is { } arena)
                        BuildSerializedRowIndex(arena, eph.EphRowFingerprints, rowIndex);
                    else
                        BuildSerializedRowIndex(eph.EphRows!, eph.EphRowFingerprints, rowIndex);
                }

                try
                {
                    while (StepSubquery(sub))
                    {
                        var row = sub.Vdbe.PResultRow;
                        if (row == null || sub.Vdbe.NResColumn == 0) continue;
                        var rowSpan = row.AsSpan(0, sub.Vdbe.NResColumn);

                        if (dedup)
                        {
                            var fp = MakeRowFingerprint(rowSpan);
                            var fingerprints = eph.EphRowFingerprints;
                            if (fingerprints == null)
                            {
                                fingerprints = EphemeralRowFingerprintListPool.Rent();
                                eph.EphRowFingerprints = fingerprints;
                            }
                            AddDistinctCompoundRow(eph, rowSpan, fp, eph.EphFingerprintSet!, fingerprints, rowIndex!,
                                keepFirstPerBranch ? branchStart : int.MaxValue, replacedInBranch);
                            continue;
                        }

                        if (eph.EphemeralArena is { } appendArena)
                        {
                            var record = SerializeMemRowToArena(rowSpan, appendArena);
                            appendArena.Commit(record);
                        }
                        else
                        {
                            AddSerializedEphRow(eph.EphRows!, rowSpan);
                        }

                    }
                }
                finally
                {
                    EphemeralRowFingerprintIndexPool.Return(rowIndex);
                }
            }

            break;

        } while (false);
    }

    private static bool StepSubquery(SatsaviStatement subquery)
    {
        StepResult result = subquery.Step();
        if (result == StepResult.Row)
            return true;
        if (result == StepResult.Done)
            return false;
        string message = subquery.ErrMsg ?? "subquery failed";
        throw new SatsaviException(message, subquery.ErrorCode, subquery.ExtendedErrorCode);
    }

    private void BindOuterParameters(SatsaviStatement subquery)
    {
        var inner = subquery.Vdbe;
        int count = Math.Min(Math.Min(_v.NVar, _v.AVar.Length), Math.Min(inner.NVar, inner.AVar.Length));
        for (int i = 0; i < count; i++)
            Copy(_v.AVar[i], ref inner.AVar[i]);
    }

    private static void BindSubqueryArguments(SatsaviStatement statement, Mem[] aMem, int argBase, int argCount)
    {
        var variables = statement.Vdbe.AVar;
        for (int i = 0; i < argCount && i < variables.Length; i++)
            Copy(aMem[argBase + i], ref variables[i]);
    }

    internal const int CompoundKeepsFirstPerBranch = 0x100;
    internal const int SubqueryRowsOnDemand = 0x200;
    internal const int SubqueryResultChanges = 0x100000;

    private void AddDistinctCompoundRow(
        VdbeCursor eph,
        Span<Mem> rowSpan,
        RowFingerprint fp,
        HashSet<RowFingerprint> fingerprintSet,
        List<RowFingerprint> rowFingerprints,
        Dictionary<RowFingerprint, int> rowIndex,
        int replaceBelow,
        HashSet<int>? replacedInBranch)
    {
        if (eph.EphemeralArena is { } arena)
        {
            var record = SerializeMemRowToArena(rowSpan, arena);
            int existing = fingerprintSet.Add(fp)
                ? -1
                : FindSerializedRow(arena, rowFingerprints, rowIndex, fp, record.Span);
            if (existing < 0)
            {
                rowIndex.TryAdd(fp, arena.Count);
                arena.Commit(record);
                rowFingerprints.Add(fp);
            }
            else if (ShouldReplaceCompoundRow(existing, replaceBelow, replacedInBranch) &&
                     !arena.GetSpan(existing).SequenceEqual(record.Span))
            {
                arena.ReplaceRecord(existing, record);
            }
            else
            {
                arena.DiscardLast(record);
            }
            return;
        }

        var (owned, pooled) = SerializeMemRowOwned(rowSpan);
        int found = fingerprintSet.Add(fp)
            ? -1
            : FindSerializedRow(eph.EphRows!, rowFingerprints, rowIndex, fp, owned);
        if (found < 0)
        {
            rowIndex.TryAdd(fp, eph.EphRowCount);
            AddOwnedSerializedEphRow(eph.EphRows!, owned, pooled);
            rowFingerprints.Add(fp);
        }
        else if (eph.EphRows is EphemeralRowList trackedRows &&
                 ShouldReplaceCompoundRow(found, replaceBelow, replacedInBranch))
        {
            trackedRows.ReplaceTracked(found, owned, pooled);
        }
        else
        {
            DiscardSerializedRow(owned, pooled);
        }
    }

    private static bool ShouldReplaceCompoundRow(int existing, int replaceBelow, HashSet<int>? replacedInBranch)
        => existing < replaceBelow && (replacedInBranch == null || replacedInBranch.Add(existing));

    private string InSubqueryKey(in Mem value, Affinity affinity, int collation)
    {
        if (affinity == Affinity.None || (value.Flags & MemFlags.Null) != 0)
            return CollatedSetKey(in value, collation);
        var converted = new Mem();
        ShallowCopy(value, ref converted);
        VdbeMem.ApplyAffinity(ref converted, affinity, TextEncoding.Utf8);
        string key = CollatedSetKey(in converted, collation);
        converted.Release();
        return key;
    }

    private static void SetInSubqueryRegister(ref Mem register, HashSet<string> values)
    {
        register.SetInt64((values.Count != 0 ? 1L : 0L) |
                          (values.Contains("\0N") ? 2L : 0L));
        register.Obj = values;
    }

    private static void TruncateCompactedCompoundRows(
        VdbeCursor cursor,
        int retainedCount,
        int originalCount,
        bool fingerprintsAligned)
    {
        int removedCount = originalCount - retainedCount;
        if (cursor.EphemeralArena is { } arena)
            arena.TruncateRecords(retainedCount);
        else if (cursor.EphRows is EphemeralRowList trackedRows)
            trackedRows.RemoveRangeNoReturn(retainedCount, removedCount);
        else
            cursor.EphRows!.RemoveRange(retainedCount, removedCount);

        if (fingerprintsAligned)
        {
            cursor.EphRowFingerprints!.RemoveRange(retainedCount, removedCount);
            return;
        }

        var rebuiltFingerprints = EphemeralRowFingerprintListPool.Rent();
        try
        {
            for (int i = 0; i < retainedCount; i++)
                rebuiltFingerprints.Add(MakeSerializedRowFingerprint(cursor.GetEphemeralRowSpan(i)));
        }
        catch
        {
            EphemeralRowFingerprintListPool.Return(rebuiltFingerprints);
            throw;
        }

        var oldFingerprints = cursor.EphRowFingerprints as EphemeralRowFingerprintList;
        cursor.EphRowFingerprints = rebuiltFingerprints;
        EphemeralRowFingerprintListPool.Return(oldFingerprints);
    }
}
