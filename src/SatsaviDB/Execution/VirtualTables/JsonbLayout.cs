namespace SatsaviDB.Execution;

internal sealed class JsonbLayout
{
    private struct Node
    {
        internal int Start;
        internal long LabelSize;
        internal long HeaderSize;
        internal long PayloadSize;
        internal int Descendants;
        internal int LabelStart;
        internal int LabelLength;
    }

    private Node[] _nodes = new Node[16];
    private int _count;
    private int[] _starts = new int[16];
    private long[] _ids = new long[16];
    private int[] _labelStarts = new int[16];
    private int[] _labelLengths = new int[16];
    private int _entries;

    internal bool IsBuilt { get; private set; }
    internal bool HasLayoutLabels { get; private set; }

    internal void Reset()
    {
        IsBuilt = false;
        _count = 0;
        _entries = 0;
    }

    internal void Build(ReadOnlySpan<byte> parsedText, ReadOnlySpan<byte> layoutText)
    {
        ScanDocument(layoutText);
        int layoutCount = _count;
        EnsureEntryCapacity(layoutCount);
        AssignIds(layoutCount);
        for (int i = 0; i < layoutCount; i++)
        {
            _labelStarts[i] = _nodes[i].LabelStart;
            _labelLengths[i] = _nodes[i].LabelLength;
        }
        HasLayoutLabels = true;
        if (!parsedText.SequenceEqual(layoutText))
        {
            ScanDocument(parsedText);
            if (_count != layoutCount)
            {
                AssignIds(_count);
                HasLayoutLabels = false;
            }
        }

        _entries = _count;
        for (int i = 0; i < _entries; i++)
            _starts[i] = _nodes[i].Start;
        IsBuilt = true;
    }

    internal long IdAt(int sourceStart)
    {
        int index = Array.BinarySearch(_starts, 0, _entries, sourceStart);
        return index >= 0 ? _ids[index] : 0;
    }

    internal bool TryGetLabel(int sourceStart, out int labelStart, out int labelLength)
    {
        int index = Array.BinarySearch(_starts, 0, _entries, sourceStart);
        if (index < 0 || !HasLayoutLabels)
        {
            labelStart = 0;
            labelLength = 0;
            return false;
        }
        labelStart = _labelStarts[index];
        labelLength = _labelLengths[index];
        return true;
    }

    private void ScanDocument(ReadOnlySpan<byte> text)
    {
        _count = 0;
        int position = 0;
        SkipSpace(text, ref position);
        if (position < text.Length)
            ScanValue(text, ref position, 0);
    }

    private void EnsureEntryCapacity(int count)
    {
        if (_starts.Length >= count)
            return;
        int capacity = Math.Max(count, _starts.Length * 2);
        _starts = new int[capacity];
        _ids = new long[capacity];
        _labelStarts = new int[capacity];
        _labelLengths = new int[capacity];
    }

    private void AssignIds(int count)
    {
        EnsureEntryCapacity(count);
        if (count > 0)
            AssignIds(0, 0);
    }

    private void AssignIds(int index, long offset)
    {
        _ids[index] = offset;
        Node node = _nodes[index];
        long childOffset = offset + node.LabelSize + node.HeaderSize;
        int child = index + 1;
        int end = index + 1 + node.Descendants;
        while (child < end)
        {
            AssignIds(child, childOffset);
            Node childNode = _nodes[child];
            childOffset += childNode.LabelSize + childNode.HeaderSize + childNode.PayloadSize;
            child += 1 + childNode.Descendants;
        }
    }

    private int ScanValue(ReadOnlySpan<byte> text, ref int position, long labelSize)
    {
        int index = AddNode(position, labelSize);
        byte first = text[position];
        long payload;
        if (first is (byte)'[' or (byte)'{')
            payload = ScanContainer(text, ref position, first == (byte)'{');
        else if (first is (byte)'"' or (byte)'\'')
            payload = ScanString(text, ref position);
        else if (first is (byte)'t' or (byte)'n' or (byte)'N')
        {
            payload = 0;
            position += first == (byte)'N' ? 3 : 4;
        }
        else if (first == (byte)'f')
        {
            payload = 0;
            position += 5;
        }
        else
            payload = ScanNumber(text, ref position);

        ref Node node = ref _nodes[index];
        node.PayloadSize = payload;
        node.HeaderSize = HeaderSize(payload);
        node.Descendants = _count - index - 1;
        return index;
    }

    private long ScanContainer(ReadOnlySpan<byte> text, ref int position, bool isObject)
    {
        position++;
        long payload = 0;
        while (true)
        {
            SkipSpace(text, ref position);
            if (position >= text.Length)
                return payload;
            byte next = text[position];
            if (next is (byte)']' or (byte)'}')
            {
                position++;
                return payload;
            }
            if (next == (byte)',')
            {
                position++;
                continue;
            }

            long labelSize = 0;
            int labelStart = 0;
            long keyLength = 0;
            if (isObject)
            {
                labelStart = text[position] is (byte)'"' or (byte)'\'' ? position + 1 : position;
                keyLength = ScanKey(text, ref position);
                labelSize = HeaderSize(keyLength) + keyLength;
                SkipSpace(text, ref position);
                if (position < text.Length && text[position] == (byte)':')
                    position++;
                SkipSpace(text, ref position);
                if (position >= text.Length)
                    return payload;
            }

            int child = ScanValue(text, ref position, labelSize);
            _nodes[child].LabelStart = labelStart;
            _nodes[child].LabelLength = (int)keyLength;
            Node childNode = _nodes[child];
            payload += labelSize + childNode.HeaderSize + childNode.PayloadSize;
        }
    }

    private static long ScanString(ReadOnlySpan<byte> text, ref int position)
    {
        byte quote = text[position++];
        int start = position;
        while (position < text.Length && text[position] != quote)
            position += text[position] == (byte)'\\' ? 2 : 1;
        int length = Math.Min(position, text.Length) - start;
        position++;
        return length;
    }

    private static long ScanKey(ReadOnlySpan<byte> text, ref int position)
    {
        if (text[position] is (byte)'"' or (byte)'\'')
            return ScanString(text, ref position);
        int start = position;
        while (position < text.Length && text[position] is not ((byte)':' or (byte)'/') &&
            SpaceWidth(text, position) == 0)
            position++;
        return position - start;
    }

    private static long ScanNumber(ReadOnlySpan<byte> text, ref int position)
    {
        int start = position;
        bool plus = text[position] == (byte)'+';
        bool minus = text[position] == (byte)'-';
        if (plus || minus)
            position++;
        if (position < text.Length && text[position] == (byte)'I')
        {
            position += 8;
            return minus ? 6 : 5;
        }
        if (position < text.Length && text[position] == (byte)'N')
        {
            position += 3;
            return 0;
        }

        while (position < text.Length && IsNumberByte(text[position]))
            position++;
        if (position == start)
        {
            position++;
            return 0;
        }
        return position - start - (plus ? 1 : 0);
    }

    private static bool IsNumberByte(byte value)
        => value is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or
            >= (byte)'A' and <= (byte)'F' or (byte)'x' or (byte)'X' or (byte)'.' or
            (byte)'+' or (byte)'-';

    private static long HeaderSize(long payload)
        => payload switch
        {
            <= 11 => 1,
            <= 0xFF => 2,
            <= 0xFFFF => 3,
            <= 0xFFFFFFFF => 5,
            _ => 9,
        };

    private int AddNode(int start, long labelSize)
    {
        if (_count == _nodes.Length)
            Array.Resize(ref _nodes, _nodes.Length * 2);
        _nodes[_count] = new Node { Start = start, LabelSize = labelSize };
        return _count++;
    }

    private static void SkipSpace(ReadOnlySpan<byte> text, ref int position)
    {
        while (position < text.Length)
        {
            int width = SpaceWidth(text, position);
            if (width > 0)
            {
                position += width;
                continue;
            }
            if (text[position] != (byte)'/' || position + 1 >= text.Length)
                return;
            if (text[position + 1] == (byte)'/')
                SkipLineComment(text, ref position);
            else if (text[position + 1] == (byte)'*')
                SkipBlockComment(text, ref position);
            else
                return;
        }
    }

    private static void SkipLineComment(ReadOnlySpan<byte> text, ref int position)
    {
        position += 2;
        while (position < text.Length && text[position] is not ((byte)'\n' or (byte)'\r') &&
            !IsLineSeparator(text, position))
            position++;
    }

    private static void SkipBlockComment(ReadOnlySpan<byte> text, ref int position)
    {
        int end = text[(position + 2)..].IndexOf("*/"u8);
        position = end < 0 ? text.Length : position + 2 + end + 2;
    }

    private static bool IsLineSeparator(ReadOnlySpan<byte> text, int position)
        => position + 2 < text.Length && text[position] == 0xE2 && text[position + 1] == 0x80 &&
            text[position + 2] is 0xA8 or 0xA9;

    private static int SpaceWidth(ReadOnlySpan<byte> text, int position)
    {
        byte first = text[position];
        if (first is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C)
            return 1;
        if (first == 0xC2)
            return position + 1 < text.Length && text[position + 1] == 0xA0 ? 2 : 0;
        if (position + 2 >= text.Length)
            return 0;
        byte second = text[position + 1];
        byte third = text[position + 2];
        bool space = first switch
        {
            0xE1 => second == 0x9A && third == 0x80,
            0xE2 => second == 0x80 && (third <= 0x8A && third >= 0x80 || third is 0xA8 or 0xA9 or 0xAF) ||
                second == 0x81 && third == 0x9F,
            0xE3 => second == 0x80 && third == 0x80,
            0xEF => second == 0xBB && third == 0xBF,
            _ => false,
        };
        return space ? 3 : 0;
    }
}
