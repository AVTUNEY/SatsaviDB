using System;

namespace SatsaviDB.Storage;

internal enum PagerCrashPoint
{
    AfterJournalHeaderWrite,
    AfterJournalRecordWrite,
    AfterDatabasePageWrite,
    AfterDatabaseSync,
    AfterJournalSync,
    BeforeJournalDelete,
    AfterJournalDelete,
    AfterWalHeaderWrite,
    AfterWalFrameHeaderWrite,
    AfterWalFrameDataWrite,
    AfterWalSync,
    AfterWalCheckpointPageWrite,
    AfterWalCheckpointDbSync,
    AfterWalCheckpointHeaderWrite,
    AfterWalIndexStagedFrameMapWrite,
    AfterWalIndexStagedHeaderWrite,
    AfterWalIndexPublishedFrameMapWrite,
    AfterWalIndexPublishedHeaderWrite,
    AfterWalIndexStagedClear,
    AfterSuperJournalSync,
    AfterSuperJournalTrailerWrite,
    AfterSuperJournalDelete,
    AfterDatabaseTruncate,
    AfterWalCheckpointTruncate,
}

internal sealed class PagerCrashInjectionException : Exception
{
    public PagerCrashInjectionException(PagerCrashPoint point)
        : base($"pager crash injection at {point}")
    {
        Point = point;
    }

    public PagerCrashPoint Point { get; }
}

internal static class PagerCrashInjection
{
    private static Func<PagerCrashPoint, bool>? s_shouldCrash;

    internal static bool IsConfigured => Volatile.Read(ref s_shouldCrash) != null;

    public static void Configure(Func<PagerCrashPoint, bool>? shouldCrash)
        => s_shouldCrash = shouldCrash;

    public static void Clear()
        => s_shouldCrash = null;

    public static void MaybeCrash(PagerCrashPoint point)
    {
        if (s_shouldCrash?.Invoke(point) == true)
            throw new PagerCrashInjectionException(point);
    }
}
