using System.Text;
using SatsaviDB.IO;
using SatsaviDB.Storage;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class BlobKeyBTreeTests
{
    [Fact]
    public void TypedPersistentIndex_DeleteFindsExactRecord()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_TypedBlob_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "typed-index.satsavi");
        try
        {
            var index = new IndexInfo { Name = "idx", TableName = "items" };
            index.Columns.Add("score");
            index.Descending.Add(false);
            Assert.Equal(ResultCode.OK, BTree.Open(new DefaultVfs(), path, null, out var tree,
                flags: 0, vfsFlags: (int)(OpenFlags.ReadWrite | OpenFlags.Create)));
            Assert.Equal(ResultCode.OK, tree!.BeginTrans(1, out _));
            Assert.Equal(ResultCode.OK, tree.CreateTable(out uint rootPage, flags: 0));
            Assert.Equal(ResultCode.OK, tree.OpenCursor(out var cursor, rootPage, true,
                PersistentIndexStore.CreateKeyInfo(index)));
            var key = new Mem[1];
            key[0].SetInt64(10);
            Assert.Equal(ResultCode.OK, PersistentIndexStore.Upsert(cursor!, key, 1));
            Assert.Equal(ResultCode.OK, PersistentIndexStore.Delete(cursor!, key, 1));
            Assert.Equal(ResultCode.OK, cursor!.First(out int empty));
            Assert.Equal(1, empty);
            cursor!.Close();
            Assert.Equal(ResultCode.OK, tree.Commit());
            tree.Close();
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void TypedPersistentIndex_DeleteWithWrongKey_DoesNotDeleteMatchingRowid()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_TypedBlobWrongKey_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "typed-index-wrong-key.satsavi");
        try
        {
            var index = new IndexInfo { Name = "idx", TableName = "items" };
            index.Columns.Add("score");
            index.Descending.Add(false);
            Assert.Equal(ResultCode.OK, BTree.Open(new DefaultVfs(), path, null, out var tree,
                flags: 0, vfsFlags: (int)(OpenFlags.ReadWrite | OpenFlags.Create)));
            Assert.Equal(ResultCode.OK, tree!.BeginTrans(1, out _));
            Assert.Equal(ResultCode.OK, tree.CreateTable(out uint rootPage, flags: 0));
            Assert.Equal(ResultCode.OK, tree.OpenCursor(out var cursor, rootPage, true,
                PersistentIndexStore.CreateKeyInfo(index)));

            var storedKey = new Mem[1];
            storedKey[0].SetInt64(10);
            var wrongKey = new Mem[1];
            wrongKey[0].SetInt64(11);
            Assert.Equal(ResultCode.OK, PersistentIndexStore.Upsert(cursor!, storedKey, 1));

            Assert.Equal(ResultCode.NotFound,
                PersistentIndexStore.Delete(cursor!, wrongKey, 1));
            Assert.Equal(ResultCode.OK, cursor!.First(out int empty));
            Assert.Equal(0, empty);
            Assert.Equal(ResultCode.OK, PersistentIndexStore.ReadCurrent(cursor!, index, out var entry));
            Assert.Equal(1, entry.Rowid);
            Assert.Equal(10, entry.Keys[0].I);

            cursor!.Close();
            Assert.Equal(ResultCode.OK, tree.Commit());
            tree.Close();
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void BlobKeyTree_RandomSplitSeekAndReopen_PreservesByteOrder()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_BlobTree_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "ordered-index.satsavi");
        uint rootPage = 0;

        try
        {
            var keys = Enumerable.Range(0, 2500)
                .Select(i => Encoding.UTF8.GetBytes($"key-{i:D6}-{new string((char)('a' + i % 26), i % 73)}"))
                .ToArray();
            var insertionOrder = keys.OrderBy(_ => Random.Shared.Next()).ToArray();

            Assert.Equal(ResultCode.OK, BTree.Open(new DefaultVfs(), path, null, out var tree,
                flags: 0, vfsFlags: (int)(OpenFlags.ReadWrite | OpenFlags.Create)));
            Assert.NotNull(tree);
            Assert.Equal(ResultCode.OK, tree!.BeginTrans(1, out _));
            Assert.Equal(ResultCode.OK, tree.CreateTable(out rootPage, flags: 0));
            Assert.Equal(ResultCode.OK, tree.OpenCursor(out var writer, rootPage, wrFlag: true, keyInfo: null));
            Assert.NotNull(writer);
            foreach (byte[] key in insertionOrder)
            {
                var payload = new BtreePayload { PKey = key, NKey = key.Length };
                Assert.Equal(ResultCode.OK, writer!.Insert(payload, 0, 0));
            }
            writer!.Close();
            Assert.Equal(ResultCode.OK, tree.Commit());
            Assert.Equal(ResultCode.OK, tree.Close());

            Assert.Equal(ResultCode.OK, BTree.Open(new DefaultVfs(), path, null, out tree,
                flags: 0, vfsFlags: (int)(OpenFlags.ReadWrite | OpenFlags.Create)));
            Assert.NotNull(tree);
            Assert.Equal(ResultCode.OK, tree!.BeginTrans(0, out _));
            Assert.Equal(ResultCode.OK, tree.OpenCursor(out var reader, rootPage, wrFlag: false, keyInfo: null));
            Assert.NotNull(reader);

            foreach (byte[] key in keys)
            {
                Assert.Equal(ResultCode.OK, reader!.BlobMoveto(key, out int result));
                Assert.Equal(0, result);
                Assert.Equal(key, ReadKey(reader));
            }

            var ordered = new List<byte[]>();
            Assert.Equal(ResultCode.OK, reader!.First(out int empty));
            Assert.Equal(0, empty);
            while (!reader.Eof())
            {
                ordered.Add(ReadKey(reader));
                Assert.Equal(ResultCode.OK, reader.Next(0));
            }
            Assert.Equal(keys.OrderBy(static key => key, ByteArrayComparer.Instance), ordered);

            reader.Close();
            Assert.Equal(ResultCode.OK, tree.Commit());
            Assert.Equal(ResultCode.OK, tree.Close());
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void BlobKeyTree_OverflowKeys_SplitAndSeekExactly()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_BlobOverflow_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "overflow-index.satsavi");

        try
        {
            Assert.Equal(ResultCode.OK, BTree.Open(new DefaultVfs(), path, null, out var tree,
                flags: 0, vfsFlags: (int)(OpenFlags.ReadWrite | OpenFlags.Create)));
            Assert.Equal(ResultCode.OK, tree!.BeginTrans(1, out _));
            Assert.Equal(ResultCode.OK, tree.CreateTable(out uint rootPage, flags: 0));
            Assert.Equal(ResultCode.OK, tree.OpenCursor(out var cursor, rootPage, wrFlag: true, keyInfo: null));

            var keys = Enumerable.Range(0, 80)
                .Select(i => Encoding.UTF8.GetBytes($"{i:D4}-" + new string((char)('A' + i % 26), 6000 + i)))
                .ToArray();
            foreach (byte[] key in keys.Reverse())
                Assert.Equal(ResultCode.OK, cursor!.Insert(new BtreePayload { PKey = key, NKey = key.Length }, 0, 0));

            foreach (byte[] key in keys)
            {
                Assert.Equal(ResultCode.OK, cursor!.BlobMoveto(key, out int result));
                Assert.Equal(0, result);
                Assert.Equal(key, ReadKey(cursor!));
            }

            cursor!.Close();
            Assert.Equal(ResultCode.OK, tree.Commit());
            Assert.Equal(ResultCode.OK, tree.Close());
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static byte[] ReadKey(BtCursor cursor)
    {
        uint size = cursor.PayloadSize();
        byte[] key = new byte[size];
        Assert.Equal(ResultCode.OK, cursor.Payload(0, size, key));
        return key;
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        internal static readonly ByteArrayComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y)
            => x.AsSpan().SequenceCompareTo(y);
    }
}
