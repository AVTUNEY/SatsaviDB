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
}
