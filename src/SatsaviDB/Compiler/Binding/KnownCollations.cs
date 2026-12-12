using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class KnownCollations
{
    internal static bool Contains(string name)
        => SqlIdentifier.Equals(name, "BINARY") || SqlIdentifier.Equals(name, "NOCASE") || SqlIdentifier.Equals(name, "RTRIM");

    private const int MissingCollationSequence = (int)ResultCode.Error | (1 << 8);

    internal static void Require(string? name)
    {
        if (name != null && !Contains(name))
            throw new SatsaviException(
                $"no such collation sequence: {name}", (int)ResultCode.Error, MissingCollationSequence);
    }
}
