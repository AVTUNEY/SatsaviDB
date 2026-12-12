using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Infrastructure.Caching
{
    internal sealed class CollationCache
    {
        private static readonly Dictionary<string, string> s_cache = new(StringComparer.Ordinal);
        private static readonly object s_lock = new();

        public static string? Intern(string? collation)
        {
            if (collation == null || collation.Length == 0)
                return null;

            lock (s_lock)
            {
                if (s_cache.TryGetValue(collation, out var cached))
                    return cached;

                s_cache[collation] = collation;
                return collation;
            }
        }

        public static bool IsNocase(string? collation)
        {
            if (collation == null || collation.Length == 0) return false;
            if (ReferenceEquals(collation, "NOCASE")) return true;
            return SqlIdentifier.Equals(collation, "NOCASE");
        }

        public static bool IsRtrim(string? collation)
        {
            if (collation == null || collation.Length == 0) return false;
            if (ReferenceEquals(collation, "RTRIM")) return true;
            return SqlIdentifier.Equals(collation, "RTRIM");
        }

        public static void Clear()
        {
            lock (s_lock)
                s_cache.Clear();
        }
    }
}

