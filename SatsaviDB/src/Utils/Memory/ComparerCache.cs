using System;
using System.Collections.Generic;

namespace SatsaviDB.Utils.Memory;

/// <summary>
/// Cache for string comparers to avoid repeated allocations.
/// Comparers are immutable and reusable, so caching them eliminates allocation overhead.
/// </summary>
public static class ComparerCache
{
    /// <summary>
    /// Cached OrdinalIgnoreCase comparer - the most commonly used comparer in SatsaviDB.
    /// </summary>
    public static readonly StringComparer OrdinalIgnoreCase = StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Cached Ordinal comparer - used for case-sensitive comparisons.
    /// </summary>
    public static readonly StringComparer Ordinal = StringComparer.Ordinal;

    /// <summary>
    /// Cached CurrentCultureIgnoreCase comparer.
    /// </summary>
    public static readonly StringComparer CurrentCultureIgnoreCase = StringComparer.CurrentCultureIgnoreCase;
}

