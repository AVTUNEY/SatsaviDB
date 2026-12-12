using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace SatsaviDB;

internal static class SatsaviApiGuard
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfDisposed(bool disposed, object instance)
        => ObjectDisposedException.ThrowIf(disposed, instance);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfConnectionClosed(bool isOpen)
    {
        if (!isOpen)
            ThrowConnectionClosed();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static SatsaviConnection RequireCommandConnection(
        SatsaviConnection? connection)
    {
        if (connection == null)
            ThrowCommandConnectionMissing();
        return connection;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfTransactionAlreadyActive(bool isActive)
    {
        if (isActive)
            ThrowTransactionAlreadyActive();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfNoActiveTransaction(bool isActive)
    {
        if (!isActive)
            ThrowNoActiveTransaction();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfTransactionInactive(bool isActive)
    {
        if (!isActive)
            ThrowTransactionInactive();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfReaderClosed(bool isOpen)
    {
        if (!isOpen)
            ThrowReaderClosed();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ValidateReaderOrdinal(bool isOpen, int ordinal, int fieldCount)
    {
        if (!isOpen)
            ThrowReaderClosed();
        if ((uint)ordinal >= (uint)fieldCount)
            ThrowReaderOrdinalOutOfRange(ordinal, fieldCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ValidateReaderValueAccess(
        bool isOpen,
        bool hasCurrentRow,
        int ordinal,
        int fieldCount)
    {
        if (!isOpen)
            ThrowReaderClosed();
        if (!hasCurrentRow)
            ThrowReaderHasNoCurrentRow();
        if ((uint)ordinal >= (uint)fieldCount)
            ThrowReaderOrdinalOutOfRange(ordinal, fieldCount);
    }

    internal static void ValidateCommandTransaction(SatsaviTransaction transaction, SatsaviConnection connection)
    {
        if (!ReferenceEquals(transaction.Connection, connection))
            throw new InvalidOperationException(
                "The command's transaction belongs to a different connection.");
        ThrowIfTransactionInactive(transaction.IsActive);
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowAmbiguousParameterName(string name)
        => throw new InvalidOperationException(
            $"Parameter '{name}' matches more than one parameter in the command text. Use the name with its prefix, for example '@{name}'.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowConnectionClosed()
        => throw new InvalidOperationException("Connection is not open.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowCommandConnectionMissing()
        => throw new InvalidOperationException("SatsaviCommand has no Connection.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTransactionAlreadyActive()
        => throw new InvalidOperationException("A transaction is already active.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNoActiveTransaction()
        => throw new InvalidOperationException("No transaction is active.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTransactionInactive()
        => throw new InvalidOperationException("Transaction is no longer active.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowReaderClosed()
        => throw new InvalidOperationException("Data reader is closed.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowReaderHasNoCurrentRow()
        => throw new InvalidOperationException("No current row is available.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowReaderOrdinalOutOfRange(int ordinal, int fieldCount)
        => throw new ArgumentOutOfRangeException(
            nameof(ordinal),
            ordinal,
            $"Ordinal must be between 0 and {fieldCount - 1}.");
}
