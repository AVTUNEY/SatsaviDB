using SatsaviDB.Storage;

namespace SatsaviDB;

internal sealed class AttachedDatabase
{
    internal AttachedDatabase(string name, string file, SatsaviConnection storage)
    {
        Name = name;
        File = file;
        Storage = storage;
    }

    internal string Name { get; }
    internal string File { get; }
    internal SatsaviConnection Storage { get; }
    internal BTree Btree => Storage.Btree ??
        throw new SatsaviException($"database {Name} is not open", ResultCode.Misuse);
    internal bool IsMemory => Storage.IsMemoryDatabase;
    internal IDisposable? WriterLease { get; set; }
    internal uint ObservedSchemaCookie { get; set; }
    internal uint CommittingSchemaCookie { get; set; }
    internal long ObservedStorageGeneration { get; set; }
    internal bool SchemaReloadRequired { get; set; }
}
