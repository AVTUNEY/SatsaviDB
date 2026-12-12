namespace SatsaviDB.Compiler;

internal enum IndexKeyOrder : byte
{
    Legacy = 1,
    Collated = 2,
}

internal static class IndexKeyOrders
{
    internal static IndexKeyOrder ForSchemaFormat(uint schemaFormat)
        => schemaFormat >= FileFormatVersion.CollatedIndexOrder ? IndexKeyOrder.Collated : IndexKeyOrder.Legacy;
}
