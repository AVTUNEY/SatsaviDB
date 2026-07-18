using System.Buffers.Binary;
using System.Text;
using SatsaviDB.Storage;

namespace SatsaviDB;

/// <summary>Read-only file-format inspection and compatibility constants.</summary>
public static class SatsaviFileFormat
{
    /// <summary>
    /// Gets magic.
    /// </summary>
    public const string Magic = "SatsaviDB v1.0";
    /// <summary>
    /// Gets current schema format.
    /// </summary>
    public const int CurrentSchemaFormat = FileFormatVersion.Current;

    /// <summary>
    /// Performs the inspect operation.
    /// </summary>
    public static SatsaviFileFormatInfo Inspect(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Span<byte> header = stackalloc byte[DbHeader.HeaderSize];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        int read = 0;
        while (read < header.Length)
        {
            int count = file.Read(header[read..]);
            if (count == 0) break;
            read += count;
        }

        if (read != header.Length ||
            !header[..Magic.Length].SequenceEqual(Encoding.ASCII.GetBytes(Magic)))
            throw new SatsaviException(
                "File does not contain a supported SatsaviDB header.",
                ResultCode.NotADb);

        int encodedPageSize = BinaryPrimitives.ReadUInt16BigEndian(
            header.Slice(DbHeader.PageSizeOffset, 2));
        int pageSize = encodedPageSize == 1 ? 65_536 : encodedPageSize;
        int schemaFormat = checked((int)BinaryPrimitives.ReadUInt32BigEndian(
            header.Slice(DbHeader.SchemaFormatOffset, 4)));
        if (schemaFormat is < 1 or > CurrentSchemaFormat)
            throw new SatsaviException(
                $"Unsupported SatsaviDB schema format {schemaFormat}; " +
                $"this library supports formats 1 through {CurrentSchemaFormat}.",
                ResultCode.NotADb);

        return new SatsaviFileFormatInfo(
            Magic,
            pageSize,
            header[DbHeader.WriteVersionOffset],
            header[DbHeader.ReadVersionOffset],
            schemaFormat,
            BinaryPrimitives.ReadUInt32BigEndian(header.Slice(DbHeader.ChangeCounterOffset, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(header.Slice(DbHeader.DbSizeOffset, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(header.Slice(DbHeader.UserVersionOffset, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(header.Slice(DbHeader.ApplicationIdOffset, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(header.Slice(DbHeader.SatsaviVersionOffset, 4)));
    }
}
