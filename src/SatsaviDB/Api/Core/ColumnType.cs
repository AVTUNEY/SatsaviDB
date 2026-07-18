namespace SatsaviDB;

/// <summary>
/// Defines the supported column type values.
/// </summary>
public enum ColumnType : int
{
    /// <summary>
    /// Represents the integer value.
    /// </summary>
    Integer = 1,
    /// <summary>
    /// Represents the float value.
    /// </summary>
    Float = 2,
    /// <summary>
    /// Represents the text value.
    /// </summary>
    Text = 3,
    /// <summary>
    /// Represents the blob value.
    /// </summary>
    Blob = 4,
    /// <summary>
    /// Represents the null value.
    /// </summary>
    Null = 5,
}
