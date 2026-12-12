namespace SatsaviDB.Storage;

internal abstract class StorageConnectionProbe
{
    internal abstract bool SharedWithLocalConnections { get; }

    internal abstract bool HoldsWriterRole { get; }

    internal abstract bool ProcessCommitInFlight { get; }
}
