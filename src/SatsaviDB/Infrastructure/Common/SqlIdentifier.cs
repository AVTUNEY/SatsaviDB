using System.Runtime.CompilerServices;
using System.Text;

namespace SatsaviDB.Infrastructure.Common;

internal static class SqlIdentifier
{
    private const int StackFoldLimit = 256;

    public static SqlIdentifierComparer Comparer { get; } = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static char FoldAscii(char c) => (uint)(c - 'A') <= 'Z' - 'A' ? (char)(c | 0x20) : c;

    public static bool Equals(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;
        return Equals(left.AsSpan(), right.AsSpan());
    }

    public static bool Equals(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (left.Length != right.Length)
            return false;
        for (int i = 0; i < left.Length; i++)
        {
            char a = left[i];
            char b = right[i];
            if (a != b && FoldAscii(a) != FoldAscii(b))
                return false;
        }
        return true;
    }

    public static int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
            return 0;
        if (left is null)
            return -1;
        if (right is null)
            return 1;
        int length = Math.Min(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            int difference = FoldAscii(left[i]) - FoldAscii(right[i]);
            if (difference != 0)
                return difference;
        }
        return left.Length - right.Length;
    }

    public static bool StartsWith(string text, string prefix)
        => text.Length >= prefix.Length && Equals(text.AsSpan(0, prefix.Length), prefix.AsSpan());

    public static bool IsRowidName(string? name)
        => Equals(name, "rowid") || Equals(name, "oid") || Equals(name, "_rowid_");

    public static string ToLowerAscii(string text)
    {
        int first = 0;
        while (first < text.Length && (uint)(text[first] - 'A') > 'Z' - 'A')
            first++;
        if (first == text.Length)
            return text;
        return string.Create(text.Length, (text, first), static (span, state) =>
        {
            state.text.AsSpan().CopyTo(span);
            for (int i = state.first; i < span.Length; i++)
                span[i] = FoldAscii(span[i]);
        });
    }

    public static int GetHashCode(string text)
    {
        if (Ascii.IsValid(text))
            return StringComparer.OrdinalIgnoreCase.GetHashCode(text);
        if (text.Length <= StackFoldLimit)
        {
            Span<char> folded = stackalloc char[text.Length];
            return FoldedHash(text, folded);
        }
        return FoldedHash(text, new char[text.Length]);
    }

    private static int FoldedHash(string text, Span<char> folded)
    {
        for (int i = 0; i < text.Length; i++)
            folded[i] = FoldAscii(text[i]);
        return string.GetHashCode(folded);
    }
}

internal sealed class SqlIdentifierComparer : IEqualityComparer<string>, IComparer<string>
{
    public bool Equals(string? x, string? y) => SqlIdentifier.Equals(x, y);

    public int GetHashCode(string obj) => SqlIdentifier.GetHashCode(obj);

    public int Compare(string? x, string? y) => SqlIdentifier.Compare(x, y);
}
