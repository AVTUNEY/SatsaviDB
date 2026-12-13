using System.Buffers.Binary;
using System.Collections;

namespace SatsaviDB.Storage;

internal sealed partial class BTree
{
    private const uint CatalogRoot = 1;

    internal bool HasOpenCursors => Bt?.Cursors != null;

    internal ResultCode Compact(out IReadOnlyDictionary<uint, uint> newRoots)
    {
        var compactor = new Compactor(this);
        newRoots = compactor.NewRoots;
        if (InTrans != TransactionState.Write || HasOpenCursors)
            return ResultCode.Misuse;
        var rc = compactor.Build();
        return rc == ResultCode.OK ? compactor.ReplaceDatabase() : rc;
    }

    internal ResultCode WriteCompactCopy(Stream destination)
    {
        if (InTrans == TransactionState.None)
            return ResultCode.Misuse;
        var compactor = new Compactor(this);
        var rc = compactor.Build();
        if (rc == ResultCode.OK)
            compactor.WriteTo(destination);
        return rc;
    }

    private sealed class Compactor
    {
        private readonly BTree _tree;
        private readonly BtShared _bt;
        private readonly int _usable;
        private readonly BitArray _visited;
        private readonly List<byte[]?> _images = new();
        private readonly Dictionary<uint, uint> _newRoots = new();

        internal Compactor(BTree tree)
        {
            _tree = tree;
            _bt = tree.Bt!;
            _usable = (int)_bt.UsableSize;
            _visited = new BitArray(checked((int)_bt.NPage + 1));
        }

        private delegate ResultCode LeafCellVisitor(MemPage page, int offset, CellInfo cell);

        internal IReadOnlyDictionary<uint, uint> NewRoots => _newRoots;

        internal ResultCode Build()
        {
            if (_bt.Page1?.Data == null)
                return ResultCode.Misuse;
            try
            {
                return BuildImages();
            }
            catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException or
                OverflowException)
            {
                return ResultCode.Corrupt;
            }
        }

        internal ResultCode ReplaceDatabase()
        {
            uint oldCount = _bt.NPage;
            uint newCount = (uint)_images.Count;
            for (uint pgno = 1; pgno <= newCount; pgno++)
            {
                var rc = ReplacePage(pgno, _images[(int)pgno - 1]!, isNew: pgno > oldCount);
                if (rc != ResultCode.OK) return rc;
                _images[(int)pgno - 1] = null;
            }

            if (newCount < oldCount)
            {
                var rc = _bt.Pager!.ShrinkImage(newCount);
                if (rc != ResultCode.OK) return rc;
            }
            _bt.NPage = newCount;
            return ResultCode.OK;
        }

        internal void WriteTo(Stream destination)
        {
            foreach (byte[]? image in _images)
                destination.Write(image!);
        }

        private ResultCode ReplacePage(uint pgno, byte[] image, bool isNew)
        {
            if (isNew)
                _bt.NPage = pgno;
            var pager = _bt.Pager!;
            var rc = pager.Get(pgno, out var page, isNew ? PagerGetFlags.NoContent : PagerGetFlags.None);
            if (rc != ResultCode.OK) return rc;
            try
            {
                Span<byte> data = Pager.GetData(page!).AsSpan(0, image.Length);
                if (!isNew && data.SequenceEqual(image))
                    return ResultCode.OK;
                rc = pager.Write(page!);
                if (rc != ResultCode.OK) return rc;
                image.CopyTo(data);
                if (pgno != CatalogRoot)
                    page!.BtPageHelper = null;
                return ResultCode.OK;
            }
            finally
            {
                pager.Unref(page!);
            }
        }

        private ResultCode BuildImages()
        {
            _images.Add(null);
            var catalog = new List<(long Rowid, byte[] Record)>();
            byte catalogFlags = 0;
            var rc = VisitLeafCells(CatalogRoot, ref catalogFlags, depth: 0, (page, offset, cell) =>
            {
                var readRc = ReadPayload(page, offset, cell, out byte[] record);
                catalog.Add((cell.NKey, record));
                return readRc;
            });
            if (rc != ResultCode.OK) return rc;
            if ((catalogFlags & (byte)PageTypeFlags.IntKey) == 0) return ResultCode.Corrupt;

            foreach (var (_, record) in catalog)
            {
                uint root = CatalogRecord.StoredTree(record);
                if (root == 0) continue;
                if (root == CatalogRoot || _newRoots.ContainsKey(root)) return ResultCode.Corrupt;
                rc = CopyTree(root, out uint newRoot);
                if (rc != ResultCode.OK) return rc;
                _newRoots.Add(root, newRoot);
            }

            BuildCatalog(catalog, catalogFlags);
            return ResultCode.OK;
        }

        private ResultCode CopyTree(uint root, out uint newRoot)
        {
            TreeBuilder? builder = null;
            byte leafFlags = 0;
            long previousKey = 0;
            var rc = VisitLeafCells(root, ref leafFlags, depth: 0, (page, offset, cell) =>
            {
                if (page.IntKey && builder != null && cell.NKey <= previousKey)
                    return ResultCode.Corrupt;
                previousKey = cell.NKey;
                builder ??= new TreeBuilder(this, (byte)page.Flags);
                return CopyLeafCell(builder, page, offset, cell);
            });
            builder ??= new TreeBuilder(this, leafFlags);
            newRoot = rc == ResultCode.OK ? builder.Finish() : 0;
            return rc;
        }

        private ResultCode CopyLeafCell(TreeBuilder builder, MemPage page, int offset, CellInfo cell)
        {
            byte[] copy = page.Data!.AsSpan(offset, cell.NSize).ToArray();
            bool overflows = cell.NPayload > cell.NLocal;
            if (overflows)
            {
                Span<byte> pointer = copy.AsSpan(copy.Length - 4);
                var rc = CopyOverflow(BinaryPrimitives.ReadUInt32BigEndian(pointer),
                    cell.NPayload - cell.NLocal, out uint firstPage);
                if (rc != ResultCode.OK) return rc;
                BinaryPrimitives.WriteUInt32BigEndian(pointer, firstPage);
            }
            builder.AddLeafCell(copy, cell.NKey, overflows);
            return ResultCode.OK;
        }

        private void BuildCatalog(List<(long Rowid, byte[] Record)> catalog, byte leafFlags)
        {
            var builder = new TreeBuilder(this, leafFlags);
            foreach (var (rowid, record) in catalog)
            {
                uint root = CatalogRecord.StoredTree(record);
                byte[] current = root == 0 ? record : CatalogRecord.WithRootPage(record, _newRoots[root]);
                builder.AddLeafCell(BuildTableCell(rowid, current, out bool overflows), rowid, overflows);
            }
            MoveRootToFirstPage(builder.Finish());
        }

        private void MoveRootToFirstPage(uint root)
        {
            byte[] rootImage = _images[(int)root - 1]!;
            byte[] first = new byte[_bt.PageSize];
            _bt.Page1!.Data!.AsSpan(0, DbHeader.HeaderSize).CopyTo(first);
            bool leaf = (rootImage[0] & (byte)PageTypeFlags.Leaf) != 0;
            int headerLength = (leaf ? 8 : 12) + 2 * BinaryPrimitives.ReadUInt16BigEndian(rootImage.AsSpan(3));
            int contentStart = BinaryPrimitives.ReadUInt16BigEndian(rootImage.AsSpan(5));
            if (contentStart == 0)
                contentStart = _usable;

            if (DbHeader.HeaderSize + headerLength <= contentStart)
            {
                rootImage.AsSpan(0, headerLength).CopyTo(first.AsSpan(DbHeader.HeaderSize));
                rootImage.AsSpan(contentStart).CopyTo(first.AsSpan(contentStart));
                _images.RemoveAt(_images.Count - 1);
            }
            else
            {
                var parent = new PageBuilder(first, _usable, DbHeader.HeaderSize, leaf: false);
                parent.Seal((byte)(rootImage[0] & ~(byte)PageTypeFlags.Leaf), rightChild: root);
            }

            BinaryPrimitives.WriteUInt32BigEndian(first.AsSpan(DbHeader.FreelistHeadOffset), 0);
            BinaryPrimitives.WriteUInt32BigEndian(first.AsSpan(DbHeader.FreelistCountOffset), 0);
            BinaryPrimitives.WriteUInt32BigEndian(first.AsSpan(DbHeader.DbSizeOffset), (uint)_images.Count);
            _images[0] = first;
        }

        private byte[] BuildTableCell(long rowid, byte[] record, out bool overflows)
        {
            int local = LocalTablePayload(record.Length);
            overflows = local < record.Length;
            Span<byte> prefix = stackalloc byte[18];
            int length = WriteVarInt(prefix, (ulong)record.Length);
            length += WriteVarInt(prefix[length..], (ulong)rowid);
            var cell = new byte[length + local + (overflows ? 4 : 0)];
            prefix[..length].CopyTo(cell);
            record.AsSpan(0, local).CopyTo(cell.AsSpan(length));
            if (overflows)
                BinaryPrimitives.WriteUInt32BigEndian(cell.AsSpan(length + local), StoreOverflow(record.AsSpan(local)));
            return cell;
        }

        private int LocalTablePayload(int payload)
        {
            if (payload <= _bt.MaxLeaf)
                return payload;
            int spilled = _bt.MinLeaf + (payload - _bt.MinLeaf) % (_usable - 4);
            return spilled <= _bt.MaxLeaf ? spilled : _bt.MinLeaf;
        }

        private uint StoreOverflow(ReadOnlySpan<byte> payload)
        {
            uint first = NextPageNumber;
            while (payload.Length > 0)
            {
                byte[] image = NewImage();
                int take = Math.Min(payload.Length, _usable - 4);
                payload[..take].CopyTo(image.AsSpan(4));
                payload = payload[take..];
                _images.Add(image);
                if (payload.Length > 0)
                    BinaryPrimitives.WriteUInt32BigEndian(image, NextPageNumber);
            }
            return first;
        }

        private ResultCode CopyOverflow(uint source, uint length, out uint firstPage)
        {
            firstPage = NextPageNumber;
            while (length > 0)
            {
                var rc = ReadOverflowPage(ref source, ref length, out byte[] content);
                if (rc != ResultCode.OK) return rc;
                byte[] image = NewImage();
                content.CopyTo(image.AsSpan(4));
                _images.Add(image);
                if (length > 0)
                    BinaryPrimitives.WriteUInt32BigEndian(image, NextPageNumber);
            }
            return ResultCode.OK;
        }

        private uint DuplicateOverflow(uint page)
        {
            uint first = NextPageNumber;
            while (page != 0)
            {
                byte[] source = _images[(int)page - 1]!;
                byte[] image = source.AsSpan().ToArray();
                page = BinaryPrimitives.ReadUInt32BigEndian(source);
                _images.Add(image);
                BinaryPrimitives.WriteUInt32BigEndian(image, page == 0 ? 0 : NextPageNumber);
            }
            return first;
        }

        private ResultCode ReadPayload(MemPage page, int offset, CellInfo cell, out byte[] payload)
        {
            payload = new byte[cell.NPayload];
            page.Data!.AsSpan(offset + cell.PayloadOffset, cell.NLocal).CopyTo(payload);
            if (cell.NPayload == cell.NLocal)
                return ResultCode.OK;

            uint source = BinaryPrimitives.ReadUInt32BigEndian(
                page.Data.AsSpan(offset + cell.PayloadOffset + cell.NLocal));
            uint length = cell.NPayload - cell.NLocal;
            while (length > 0)
            {
                int position = payload.Length - (int)length;
                var rc = ReadOverflowPage(ref source, ref length, out byte[] content);
                if (rc != ResultCode.OK) return rc;
                content.CopyTo(payload, position);
            }
            return ResultCode.OK;
        }

        private ResultCode ReadOverflowPage(ref uint source, ref uint length, out byte[] content)
        {
            content = Array.Empty<byte>();
            if (!TryVisit(source)) return ResultCode.Corrupt;
            var rc = _bt.Pager!.Get(source, out var page);
            if (rc != ResultCode.OK) return rc;
            byte[] data = Pager.GetData(page!);
            int take = (int)Math.Min(length, (uint)_usable - 4);
            content = data.AsSpan(4, take).ToArray();
            source = BinaryPrimitives.ReadUInt32BigEndian(data);
            length -= (uint)take;
            _bt.Pager.Unref(page!);
            return ResultCode.OK;
        }

        private ResultCode VisitLeafCells(uint pgno, ref byte leafFlags, int depth, LeafCellVisitor visit)
        {
            if (depth >= BTreeConstants.MaxDepth || !TryVisit(pgno))
                return ResultCode.Corrupt;
            var rc = _tree.GetPage(pgno, out var page);
            if (rc != ResultCode.OK) return rc;
            try
            {
                byte flags = (byte)(page!.Flags | PageTypeFlags.Leaf);
                if (!IsTreePage(flags) || (depth > 0 && flags != leafFlags))
                    return ResultCode.Corrupt;
                leafFlags = flags;
                for (int i = 0; i < page.NCell; i++)
                {
                    int offset = GetCellOffsetStatic(page, i);
                    if (offset < page.CellOffset + page.NCell * 2 || offset >= _usable)
                        return ResultCode.Corrupt;
                    rc = page.Leaf
                        ? VisitLeafCell(page, offset, visit)
                        : VisitLeafCells(BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(offset)),
                            ref leafFlags, depth + 1, visit);
                    if (rc != ResultCode.OK) return rc;
                }

                return page.Leaf
                    ? ResultCode.OK
                    : VisitLeafCells(BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(page.HdrOffset + 8)),
                        ref leafFlags, depth + 1, visit);
            }
            finally
            {
                _tree.ReleasePage(page);
            }
        }

        private ResultCode VisitLeafCell(MemPage page, int offset, LeafCellVisitor visit)
        {
            var cell = ParseCellStatic(page, offset);
            return offset + cell.NSize > _usable ? ResultCode.Corrupt : visit(page, offset, cell);
        }

        private static bool IsTreePage(byte leafFlags)
            => leafFlags is (byte)(PageTypeFlags.IntKey | PageTypeFlags.LeafData | PageTypeFlags.Leaf) or
                (byte)(PageTypeFlags.ZeroData | PageTypeFlags.Leaf);

        private bool TryVisit(uint pgno)
        {
            if (pgno == 0 || pgno > _bt.NPage || _visited[(int)pgno])
                return false;
            _visited[(int)pgno] = true;
            return true;
        }

        private uint NextPageNumber => (uint)_images.Count + 1;

        private byte[] NewImage() => new byte[_bt.PageSize];

        private sealed class TreeBuilder(Compactor owner, byte leafFlags)
        {
            private readonly byte _interiorFlags = (byte)(leafFlags & ~(byte)PageTypeFlags.Leaf);
            private readonly bool _integerKeys = (leafFlags & (byte)PageTypeFlags.IntKey) != 0;
            private readonly List<PageBuilder> _levels = new() { owner.NewPage(leaf: true) };

            internal void AddLeafCell(byte[] cell, long key, bool overflows)
            {
                PageBuilder leaf = _levels[0];
                if (leaf.TryAppend(cell))
                    return;

                uint number = owner.Store(leaf, leafFlags, rightChild: 0);
                _levels[0] = owner.NewPage(leaf: true);
                _levels[0].Append(cell);
                AddSeparator(1, _integerKeys
                    ? IntegerSeparator(number, key)
                    : KeySeparator(number, cell, overflows));
            }

            internal uint Finish()
            {
                uint child = owner.Store(_levels[0], leafFlags, rightChild: 0);
                for (int level = 1; level < _levels.Count; level++)
                    child = owner.Store(_levels[level], _interiorFlags, child);
                return child;
            }

            private void AddSeparator(int level, byte[] cell)
            {
                if (level == _levels.Count)
                    _levels.Add(owner.NewPage(leaf: false));
                PageBuilder page = _levels[level];
                if (page.TryAppend(cell))
                    return;

                byte[] promoted = page.RemoveLast();
                uint number = owner.Store(page, _interiorFlags, BinaryPrimitives.ReadUInt32BigEndian(promoted));
                BinaryPrimitives.WriteUInt32BigEndian(promoted, number);
                _levels[level] = owner.NewPage(leaf: false);
                _levels[level].Append(cell);
                AddSeparator(level + 1, promoted);
            }

            private static byte[] IntegerSeparator(uint leftChild, long key)
            {
                Span<byte> cell = stackalloc byte[13];
                BinaryPrimitives.WriteUInt32BigEndian(cell, leftChild);
                int length = 4 + WriteVarInt(cell[4..], (ulong)key);
                return cell[..length].ToArray();
            }

            private byte[] KeySeparator(uint leftChild, byte[] leafCell, bool overflows)
            {
                var cell = new byte[4 + leafCell.Length];
                BinaryPrimitives.WriteUInt32BigEndian(cell, leftChild);
                leafCell.CopyTo(cell, 4);
                if (overflows)
                {
                    Span<byte> pointer = cell.AsSpan(cell.Length - 4);
                    uint chain = BinaryPrimitives.ReadUInt32BigEndian(pointer);
                    BinaryPrimitives.WriteUInt32BigEndian(pointer, owner.DuplicateOverflow(chain));
                }
                return cell;
            }
        }

        private PageBuilder NewPage(bool leaf) => new(NewImage(), _usable, headerOffset: 0, leaf);

        private uint Store(PageBuilder page, byte flags, uint rightChild)
        {
            uint number = NextPageNumber;
            _images.Add(page.Seal(flags, rightChild));
            return number;
        }

        private sealed class PageBuilder(byte[] image, int usable, int headerOffset, bool leaf)
        {
            private readonly int _pointers = headerOffset + (leaf ? 8 : 12);
            private int _cellCount;
            private int _contentStart = usable;

            internal void Append(byte[] cell)
            {
                if (!TryAppend(cell))
                    throw new OverflowException();
            }

            internal bool TryAppend(byte[] cell)
            {
                int pointer = _pointers + 2 * _cellCount;
                if (_contentStart - cell.Length < pointer + 2)
                    return false;
                _contentStart -= cell.Length;
                cell.CopyTo(image, _contentStart);
                BinaryPrimitives.WriteUInt16BigEndian(image.AsSpan(pointer), (ushort)_contentStart);
                _cellCount++;
                return true;
            }

            internal byte[] RemoveLast()
            {
                if (_cellCount < 2)
                    throw new OverflowException();
                _cellCount--;
                int previousStart = BinaryPrimitives.ReadUInt16BigEndian(
                    image.AsSpan(_pointers + 2 * (_cellCount - 1)));
                Span<byte> last = image.AsSpan(_contentStart, previousStart - _contentStart);
                byte[] cell = last.ToArray();
                last.Clear();
                image.AsSpan(_pointers + 2 * _cellCount, 2).Clear();
                _contentStart = previousStart;
                return cell;
            }

            internal byte[] Seal(byte flags, uint rightChild)
            {
                Span<byte> header = image.AsSpan(headerOffset);
                header[0] = flags;
                BinaryPrimitives.WriteUInt16BigEndian(header[3..], (ushort)_cellCount);
                BinaryPrimitives.WriteUInt16BigEndian(header[5..], (ushort)_contentStart);
                if (!leaf)
                    BinaryPrimitives.WriteUInt32BigEndian(header[8..], rightChild);
                return image;
            }
        }
    }
}
