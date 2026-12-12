using System.Globalization;

namespace SatsaviDB;

internal sealed class ParameterSlotMap
{
    internal static readonly ParameterSlotMap Empty = new(0, [], [], 0);
    private const int LinearLookupLimit = 8;

    private readonly string[] _names;
    private readonly int[] _nameSlots;
    private readonly int _nameCount;
    private readonly bool[]? _namedSlots;
    private readonly Dictionary<string, int>? _named;
    private readonly Dictionary<string, int>? _bare;

    private ParameterSlotMap(int slotCount, string[] names, int[] nameSlots, int nameCount)
    {
        SlotCount = slotCount;
        _names = names;
        _nameSlots = nameSlots;
        _nameCount = nameCount;
        if (nameCount == 0)
            return;
        _namedSlots = new bool[slotCount];
        for (int i = 0; i < nameCount; i++)
            _namedSlots[nameSlots[i] - 1] = true;
        if (nameCount <= LinearLookupLimit)
            return;
        _named = new Dictionary<string, int>(nameCount, StringComparer.Ordinal);
        for (int i = 0; i < nameCount; i++)
            _named.Add(names[i], nameSlots[i]);
        _bare = new Dictionary<string, int>(nameCount, StringComparer.Ordinal);
        for (int i = 0; i < nameCount; i++)
        {
            if (!IsBarePrefix(names[i][0]))
                continue;
            string bare = names[i][1..];
            _bare[bare] = _bare.ContainsKey(bare) ? AmbiguousSlot : nameSlots[i];
        }
    }

    internal const int AmbiguousSlot = -2;

    internal int SlotCount { get; }

    internal bool IsNamedSlot(int slot)
        => _namedSlots != null && slot > 0 && slot <= _namedSlots.Length && _namedSlots[slot - 1];

    internal static ParameterSlotMap Build(string sql)
    {
        if (sql.AsSpan().IndexOfAny("?:@$#") < 0)
            return Empty;

        int slotCount = 0;
        string[] names = [];
        int[] nameSlots = [];
        int nameCount = 0;
        int length = sql.Length;
        int i = 0;
        while (i < length)
        {
            int next = SqlTextScanner.SkipNonCode(sql, i);
            if (next != i)
            {
                i = next;
                continue;
            }
            switch (sql[i])
            {
                case ';':
                    i = length;
                    break;
                case '?':
                    i = ReadNumberedVariable(sql, i + 1, ref slotCount);
                    break;
                case ':' or '@' or '$' or '#':
                    int nameEnd = i + 1;
                    while (nameEnd < length && IsVariableNameChar(sql[nameEnd]))
                        nameEnd++;
                    if (nameEnd > i + 1)
                        AddName(sql.AsSpan(i, nameEnd - i), ref names, ref nameSlots, ref nameCount, ref slotCount);
                    i = nameEnd;
                    break;
                default:
                    i++;
                    break;
            }
        }

        return slotCount == 0 ? Empty : new ParameterSlotMap(slotCount, names, nameSlots, nameCount);
    }

    internal int Resolve(string name)
    {
        if (name.Length == 0)
            return 0;
        char first = name[0];
        if (first == '?')
        {
            return name.Length > 1 &&
                int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                number > 0
                ? number
                : 0;
        }
        bool prefixed = first is ':' or '@' or '$' or '#';
        if (_named != null)
        {
            Dictionary<string, int> lookup = prefixed ? _named : _bare!;
            return lookup.TryGetValue(name, out int slot) ? slot : -1;
        }
        return prefixed ? FindPrefixed(name) : FindBare(name);
    }

    private int FindPrefixed(string name)
    {
        for (int i = 0; i < _nameCount; i++)
        {
            if (string.Equals(_names[i], name, StringComparison.Ordinal))
                return _nameSlots[i];
        }
        return -1;
    }

    private int FindBare(string name)
    {
        int found = -1;
        for (int i = 0; i < _nameCount; i++)
        {
            string candidate = _names[i];
            if (!IsBarePrefix(candidate[0]) || !candidate.AsSpan(1).SequenceEqual(name))
                continue;
            if (found > 0)
                return AmbiguousSlot;
            found = _nameSlots[i];
        }
        return found;
    }

    private static bool IsBarePrefix(char c) => c is '@' or '$' or ':';

    private static void AddName(ReadOnlySpan<char> name, ref string[] names, ref int[] nameSlots,
        ref int nameCount, ref int slotCount)
    {
        for (int i = 0; i < nameCount; i++)
        {
            if (name.SequenceEqual(names[i]))
                return;
        }
        if (nameCount == names.Length)
        {
            int capacity = Math.Max(4, nameCount * 2);
            Array.Resize(ref names, capacity);
            Array.Resize(ref nameSlots, capacity);
        }
        names[nameCount] = name.ToString();
        nameSlots[nameCount] = ++slotCount;
        nameCount++;
    }

    private static int ReadNumberedVariable(string sql, int start, ref int slotCount)
    {
        int end = start;
        while (end < sql.Length && char.IsDigit(sql[end]))
            end++;
        if (end == start)
            slotCount++;
        else if (int.TryParse(sql.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out int number))
            slotCount = Math.Max(slotCount, number);
        return end;
    }

    private static bool IsVariableNameChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == ':';
}
