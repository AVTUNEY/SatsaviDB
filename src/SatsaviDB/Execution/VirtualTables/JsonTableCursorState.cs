using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SatsaviDB.Execution;

internal sealed class JsonTableCursorState : IDisposable
{
    private struct Frame
    {
        internal bool IsArray;
        internal int NextArrayIndex;
        internal bool HasParent;
        internal JsonElement Container;
        internal string Path;
        internal JsonElement.ArrayEnumerator Array;
        internal JsonElement.ObjectEnumerator Object;
    }

    private JsonDocument? _document;
    private JsonElement _root;
    private Frame[] _frames = new Frame[8];
    private int _depth;
    private int _nextId;
    private bool _isTree;
    private string _basePath = "$";
    private JsonProperty _currentProperty;
    private string? _currentName;
    private string? _currentFullKey;
    private readonly string?[] _smallStringCache = new string[16];
    private int _smallStringCacheCount;
    private byte[]? _streamJson;
    private int _streamStart;
    private int _streamOffset;
    private int _streamLength;
    private bool _streamingArray;
    private JsonValueKind _streamKind;
    private string? _streamString;
    private long _streamInteger;
    private double _streamDouble;
    private bool _streamNumberIsInteger;
    private int _streamRawOffset;
    private int _streamRawLength;
    private string? _streamPathCache;
    private string? _streamPropertyNameCache;
    private bool _rootPending;
    private byte[]? _parsedText;
    private int _parsedLength;
    private byte[]? _rentedText;
    private byte[]? _layoutText;
    private int _layoutLength;
    private JsonElement _currentParent;
    private readonly JsonbLayout _layout = new();
    private int _rootKeyStart;

    internal bool HasCurrent { get; private set; }
    internal bool CurrentIsRoot { get; private set; }
    internal bool CurrentIsArrayIndex { get; private set; }
    internal int CurrentArrayIndex { get; private set; }
    internal JsonElement CurrentValue { get; private set; }
    internal bool CurrentHasParent { get; private set; }
    internal long CurrentId => _streamingArray ? LayoutId(_streamRawOffset) : IdOf(CurrentValue);
    internal long CurrentParentId => IdOf(_currentParent);
    internal string CurrentPath { get; private set; } = "$";
    internal JsonValueKind CurrentValueKind =>
        _streamingArray ? _streamKind : CurrentValue.ValueKind;

    internal string CurrentName => _currentName ??= _currentProperty.Name;

    internal string CurrentFullKey => _currentFullKey ??=
        CurrentIsRoot
            ? _basePath
            : CurrentIsArrayIndex
            ? $"{CurrentPath}[{CurrentArrayIndex}]"
            : $"{CurrentPath}.{PathKey()}";

    internal string GetCurrentStringValue()
    {
        if (_streamingArray)
            return _streamString ?? string.Empty;

        JsonElement value = CurrentValue;
        for (int i = 0; i < _smallStringCacheCount; i++)
        {
            string cached = _smallStringCache[i]!;
            if (value.ValueEquals(cached))
                return cached;
        }

        string result = value.GetString() ?? string.Empty;
        if (result.Length <= 64 && _smallStringCacheCount < _smallStringCache.Length)
            _smallStringCache[_smallStringCacheCount++] = result;
        return result;
    }

    internal bool TryGetCurrentInt64(out long value)
    {
        if (_streamingArray)
        {
            value = _streamInteger;
            return _streamNumberIsInteger;
        }
        return CurrentValue.TryGetInt64(out value);
    }

    internal double GetCurrentDouble()
        => _streamingArray ? _streamDouble : CurrentValue.GetDouble();

    internal ReadOnlySpan<byte> GetCurrentRawValue()
        => _streamJson == null
            ? ReadOnlySpan<byte>.Empty
            : _streamJson.AsSpan(_streamRawOffset, _streamRawLength);

    internal bool TryOpen(byte[] utf8Json, int length, string basePath, bool isTree)
        => TryOpen(utf8Json, length, ReadOnlySpan<byte>.Empty, basePath, isTree);

    internal bool TryOpen(byte[] utf8Json, int length, ReadOnlySpan<byte> originalText,
        string basePath, bool isTree)
    {
        CloseDocument();
        KeepLayoutText(originalText);
        if (!isTree && TryInitializeStreamingArray(utf8Json, length, basePath))
            return true;
        ReadOnlySpan<byte> text = utf8Json.AsSpan(0, length);
        byte[] owned = RentParsedText(length);
        text.CopyTo(owned);
        return ParseOwnedText(length, basePath, isTree);
    }

    internal bool TryOpen(string json, string basePath, bool isTree)
    {
        CloseDocument();
        int length = System.Text.Encoding.UTF8.GetByteCount(json);
        byte[] owned = RentParsedText(length);
        System.Text.Encoding.UTF8.GetBytes(json, 0, json.Length, owned, 0);
        return ParseOwnedText(length, basePath, isTree);
    }

    private bool ParseOwnedText(int length, string basePath, bool isTree)
    {
        try
        {
            JsonDocument document = JsonDocument.Parse(
                new ReadOnlyMemory<byte>(_rentedText, 0, length));
            return Initialize(document, basePath, isTree);
        }
        catch (JsonException)
        {
            CloseDocument();
            return false;
        }
        catch (ArgumentException)
        {
            CloseDocument();
            return false;
        }
    }

    internal bool Rewind()
    {
        if (_streamingArray)
        {
            _streamOffset = _streamStart;
            _nextId = 0;
            HasCurrent = false;
            return MoveNextStreamingArray();
        }
        if (_document == null)
            return false;
        ResetTraversal();
        return MoveNext();
    }

    internal bool MoveNext()
    {
        if (_streamingArray)
            return MoveNextStreamingArray();

        HasCurrent = false;
        CurrentIsRoot = false;
        if (_rootPending)
            return MoveToRoot();
        while (_depth > 0)
        {
            ref Frame frame = ref _frames[_depth - 1];
            JsonElement value;
            if (frame.IsArray)
            {
                if (!frame.Array.MoveNext())
                {
                    _depth--;
                    continue;
                }

                value = frame.Array.Current;
                CurrentIsArrayIndex = true;
                CurrentArrayIndex = frame.NextArrayIndex++;
                _currentProperty = default;
                _currentName = null;
            }
            else
            {
                if (!frame.Object.MoveNext())
                {
                    _depth--;
                    continue;
                }

                _currentProperty = frame.Object.Current;
                value = _currentProperty.Value;
                CurrentIsArrayIndex = false;
                CurrentArrayIndex = 0;
                _currentName = null;
            }

            CurrentValue = value;
            CurrentHasParent = frame.HasParent;
            _currentParent = frame.Container;
            CurrentPath = frame.Path;
            _currentFullKey = null;
            HasCurrent = true;

            if (_isTree && value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                Push(value, true, CurrentFullKey);
            return true;
        }

        return false;
    }

    internal long CountRows()
    {
        if (_streamingArray)
        {
            int savedOffset = _streamOffset;
            int savedNextId = _nextId;
            bool savedCurrent = HasCurrent;
            JsonValueKind savedKind = _streamKind;
            string? savedString = _streamString;
            long savedInteger = _streamInteger;
            double savedDouble = _streamDouble;
            bool savedNumberIsInteger = _streamNumberIsInteger;
            int savedRawOffset = _streamRawOffset;
            int savedRawLength = _streamRawLength;
            int savedArrayIndex = CurrentArrayIndex;
            _streamOffset = _streamStart;
            long count = 0;
            while (MoveNextStreamingArray()) count++;
            _streamOffset = savedOffset;
            _nextId = savedNextId;
            HasCurrent = savedCurrent;
            _streamKind = savedKind;
            _streamString = savedString;
            _streamInteger = savedInteger;
            _streamDouble = savedDouble;
            _streamNumberIsInteger = savedNumberIsInteger;
            _streamRawOffset = savedRawOffset;
            _streamRawLength = savedRawLength;
            CurrentArrayIndex = savedArrayIndex;
            return count;
        }
        if (_document == null)
            return 0;
        if (_root.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            return 1;
        return CountChildren(_root, _isTree) + (_isTree ? 1 : 0);
    }

    internal void CloseDocument()
    {
        _document?.Dispose();
        _document = null;
        _root = default;
        _depth = 0;
        _nextId = 0;
        HasCurrent = false;
        CurrentValue = default;
        _currentProperty = default;
        _currentName = null;
        _currentFullKey = null;
        _streamJson = null;
        _streamStart = 0;
        _streamOffset = 0;
        _streamLength = 0;
        _streamingArray = false;
        _streamString = null;
        _streamRawOffset = 0;
        _streamRawLength = 0;
        _currentParent = default;
        _parsedText = null;
        _parsedLength = 0;
        _layout.Reset();
        ReturnRented(ref _rentedText);
        ReturnRented(ref _layoutText);
        _layoutLength = 0;
    }

    private byte[] RentParsedText(int length)
    {
        _rentedText = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        _parsedText = _rentedText;
        _parsedLength = length;
        return _rentedText;
    }

    private void KeepLayoutText(ReadOnlySpan<byte> originalText)
    {
        if (originalText.IsEmpty)
            return;
        _layoutText = ArrayPool<byte>.Shared.Rent(originalText.Length);
        originalText.CopyTo(_layoutText);
        _layoutLength = originalText.Length;
    }

    private static void ReturnRented(ref byte[]? buffer)
    {
        if (buffer != null)
            ArrayPool<byte>.Shared.Return(buffer);
        buffer = null;
    }

    private long IdOf(JsonElement element) => LayoutId(SourceStart(element));

    private int SourceStart(JsonElement element)
    {
        ReadOnlySpan<byte> raw = JsonMarshal.GetRawUtf8Value(element);
        return (int)Unsafe.ByteOffset(
            ref MemoryMarshal.GetArrayDataReference(_parsedText!),
            ref MemoryMarshal.GetReference(raw));
    }

    private long LayoutId(int start)
    {
        EnsureLayout();
        return _layout.IdAt(start);
    }

    private void EnsureLayout()
    {
        if (_layout.IsBuilt)
            return;
        ReadOnlySpan<byte> parsed = _parsedText.AsSpan(0, _parsedLength);
        _layout.Build(parsed, _layoutText == null
            ? parsed
            : _layoutText.AsSpan(0, _layoutLength));
    }

    private string PathKey()
    {
        ReadOnlySpan<byte> raw = RawCurrentName();
        string text = System.Text.Encoding.UTF8.GetString(raw);
        return IsPlainPathKey(raw) ? text : "\"" + text + "\"";
    }

    private ReadOnlySpan<byte> RawCurrentName()
    {
        if (_layoutText != null)
        {
            EnsureLayout();
            if (_layout.TryGetLabel(SourceStart(CurrentValue), out int start, out int length))
                return _layoutText.AsSpan(start, length);
        }
        return JsonMarshal.GetRawUtf8PropertyName(_currentProperty);
    }

    private static bool IsPlainPathKey(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty || !char.IsAsciiLetter((char)key[0]))
            return false;
        foreach (byte value in key)
        {
            if (!char.IsAsciiLetterOrDigit((char)value))
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        CloseDocument();
        Array.Clear(_smallStringCache, 0, _smallStringCacheCount);
        _smallStringCacheCount = 0;
    }

    private bool Initialize(JsonDocument document, string basePath, bool isTree)
    {
        _document = document;
        JsonElement? start = NavigateJsonPath(document.RootElement, basePath);
        if (!start.HasValue)
        {
            CloseDocument();
            return false;
        }

        _root = start.Value;
        _basePath = basePath;
        _isTree = isTree;
        _rootKeyStart = ComputeRootKeyStart(document.RootElement);
        ResetTraversal();
        return true;
    }

    private bool TryInitializeStreamingArray(byte[] utf8Json, int length, string basePath)
    {
        if (length <= 0 || basePath.Length <= 2 ||
            basePath[0] != '$' || basePath[1] != '.' ||
            basePath.AsSpan(2).IndexOfAny('.', '[', ']') >= 0)
            return false;

        try
        {
            var reader = new Utf8JsonReader(utf8Json.AsSpan(0, length),
                isFinalBlock: true, state: default);
            string propertyName;
            if (string.Equals(_streamPathCache, basePath, StringComparison.Ordinal))
            {
                propertyName = _streamPropertyNameCache!;
            }
            else
            {
                propertyName = basePath[2..];
                _streamPathCache = basePath;
                _streamPropertyNameCache = propertyName;
            }
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName ||
                    reader.CurrentDepth != 1 || !reader.ValueTextEquals(propertyName))
                    continue;
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    return false;

                _streamJson = utf8Json;
                _streamLength = length;
                _parsedText = utf8Json;
                _parsedLength = length;
                _streamStart = checked((int)reader.BytesConsumed);
                _streamOffset = _streamStart;
                _streamingArray = true;
                _basePath = basePath;
                _isTree = false;
                _nextId = 0;
                CurrentPath = basePath;
                HasCurrent = false;
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }

    private bool MoveNextStreamingArray()
    {
        HasCurrent = false;
        if (_streamJson == null || _streamOffset >= _streamLength)
            return false;

        while (_streamOffset < _streamLength)
        {
            byte current = _streamJson[_streamOffset];
            if (current == (byte)',' || current is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                _streamOffset++;
                continue;
            }
            if (current == (byte)']')
                return false;
            break;
        }
        if (_streamOffset >= _streamLength)
            return false;

        var reader = new Utf8JsonReader(
            _streamJson.AsSpan(_streamOffset, _streamLength - _streamOffset),
            isFinalBlock: true, state: default);
        if (!reader.Read() || reader.TokenType == JsonTokenType.EndArray)
            return false;

        int tokenStart = checked(_streamOffset + (int)reader.TokenStartIndex);
        _streamString = null;
        _streamNumberIsInteger = false;
        _streamRawOffset = tokenStart;

        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                _streamKind = JsonValueKind.String;
                for (int i = 0; i < _smallStringCacheCount; i++)
                {
                    string cached = _smallStringCache[i]!;
                    if (reader.ValueTextEquals(cached))
                    {
                        _streamString = cached;
                        break;
                    }
                }
                if (_streamString == null)
                {
                    _streamString = reader.GetString() ?? string.Empty;
                    if (_streamString.Length <= 64 &&
                        _smallStringCacheCount < _smallStringCache.Length)
                        _smallStringCache[_smallStringCacheCount++] = _streamString;
                }
                break;
            case JsonTokenType.Number:
                _streamKind = JsonValueKind.Number;
                _streamNumberIsInteger = reader.TryGetInt64(out _streamInteger);
                _streamDouble = _streamNumberIsInteger ? _streamInteger : reader.GetDouble();
                break;
            case JsonTokenType.True:
                _streamKind = JsonValueKind.True;
                break;
            case JsonTokenType.False:
                _streamKind = JsonValueKind.False;
                break;
            case JsonTokenType.Null:
                _streamKind = JsonValueKind.Null;
                break;
            case JsonTokenType.StartArray:
                _streamKind = JsonValueKind.Array;
                reader.Skip();
                break;
            case JsonTokenType.StartObject:
                _streamKind = JsonValueKind.Object;
                reader.Skip();
                break;
            default:
                return false;
        }

        int consumed = checked((int)reader.BytesConsumed);
        _streamRawLength = checked(_streamOffset + consumed - tokenStart);
        _streamOffset += consumed;
        CurrentIsArrayIndex = true;
        CurrentArrayIndex = _nextId++;
        CurrentHasParent = false;
        CurrentPath = _basePath;
        _currentFullKey = null;
        HasCurrent = true;
        return true;
    }

    private void ResetTraversal()
    {
        _depth = 0;
        _nextId = 0;
        HasCurrent = false;
        CurrentIsRoot = false;
        bool container = _root.ValueKind is JsonValueKind.Array or JsonValueKind.Object;
        _rootPending = _isTree || !container;
        if (!_rootPending)
            Push(_root, false, _basePath);
    }

    private bool MoveToRoot()
    {
        _rootPending = false;
        CurrentValue = _root;
        CurrentHasParent = false;
        CurrentIsRoot = true;
        _currentProperty = default;
        _currentName = null;
        _currentFullKey = null;
        CurrentIsArrayIndex = false;
        CurrentArrayIndex = 0;
        CurrentPath = _isTree ? ParentPath(_basePath) : _basePath;
        HasCurrent = true;
        if (_isTree && _root.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            Push(_root, true, _basePath);
        return true;
    }

    internal bool TryGetRootKey(out string? name, out long index)
    {
        name = null;
        index = 0;
        int j = _isTree ? _rootKeyStart : _basePath.Length;
        int n = _basePath.Length - j;
        if (n == 0)
            return false;
        if (_basePath[j] == '[')
        {
            int close = _basePath.IndexOf(']', j);
            long.TryParse(_basePath.AsSpan(j + 1, (close < 0 ? _basePath.Length : close) - j - 1),
                System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture,
                out index);
            return true;
        }

        name = j + 1 < _basePath.Length && _basePath[j + 1] == '"' && n >= 3
            ? _basePath.Substring(j + 2, n - 3)
            : _basePath[(j + 1)..];
        return true;
    }

    private int ComputeRootKeyStart(JsonElement documentRoot)
    {
        if (_basePath.Length < 2)
            return _basePath.Length;
        int separator = LastPathSeparator(_basePath);
        if (separator <= 0)
            return 1;
        JsonElement? parent = NavigateJsonPath(documentRoot, _basePath[..separator]);
        if (!parent.HasValue)
            return 1;
        if (_basePath[separator] == '[')
        {
            bool first = parent.Value.ValueKind == JsonValueKind.Array &&
                         _basePath.AsSpan(separator).SequenceEqual("[0]");
            return first ? separator : 1;
        }

        if (parent.Value.ValueKind != JsonValueKind.Object)
            return 1;
        string key = UnquotePathKey(_basePath[(separator + 1)..]);
        foreach (var property in parent.Value.EnumerateObject())
            return property.NameEquals(key) ? separator : 1;
        return 1;
    }

    private static int LastPathSeparator(string path)
    {
        bool quoted = false;
        int last = -1;
        for (int i = 1; i < path.Length; i++)
        {
            char c = path[i];
            if (quoted && c == '\\')
                i++;
            else if (c == '"')
                quoted = !quoted;
            else if (!quoted && c is '.' or '[')
                last = i;
        }

        return last;
    }

    private static string UnquotePathKey(string key)
        => SatsaviDB.Functions.JsonPathKey.Decode(
            key.Length >= 2 && key[0] == '"' && key[^1] == '"' ? key[1..^1] : key);

    private string ParentPath(string path) => path[.._rootKeyStart];


    private void Push(JsonElement container, bool hasParent, string path)
    {
        if (_depth == _frames.Length)
            Array.Resize(ref _frames, checked(_frames.Length * 2));

        ref Frame frame = ref _frames[_depth++];
        frame.HasParent = hasParent;
        frame.Container = container;
        frame.Path = path;
        frame.NextArrayIndex = 0;
        frame.IsArray = container.ValueKind == JsonValueKind.Array;
        if (frame.IsArray)
        {
            frame.Array = container.EnumerateArray();
            frame.Object = default;
        }
        else
        {
            frame.Object = container.EnumerateObject();
            frame.Array = default;
        }
    }

    private static long CountChildren(JsonElement root, bool recursive)
    {
        long count = 0;
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement value in root.EnumerateArray())
            {
                count++;
                if (recursive && value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    count += CountChildren(value, true);
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in root.EnumerateObject())
            {
                count++;
                if (recursive && property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    count += CountChildren(property.Value, true);
            }
        }
        return count;
    }

    private static bool TryGetFirstProperty(JsonElement container, string name,
        out JsonElement value)
    {
        foreach (JsonProperty property in container.EnumerateObject())
        {
            if (property.NameEquals(name))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static JsonElement? NavigateJsonPath(JsonElement root, string path)
    {
        if (string.IsNullOrEmpty(path) || path == "$")
            return root;

        JsonElement current = root;
        int i = path[0] == '$' ? 1 : 0;
        while (i < path.Length)
        {
            if (path[i] == '.' && i + 1 < path.Length && path[i + 1] == '"')
            {
                int start = i + 2;
                int close = SatsaviDB.Functions.JsonPathKey.FindClosingQuote(path, i + 1);
                if (close < 0 || current.ValueKind != JsonValueKind.Object ||
                    !TryGetFirstProperty(current,
                        SatsaviDB.Functions.JsonPathKey.Decode(path[start..close]), out current))
                    return null;
                i = close + 1;
            }
            else if (path[i] == '.')
            {
                int start = ++i;
                while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
                if (current.ValueKind != JsonValueKind.Object ||
                    !TryGetFirstProperty(current,
                        SatsaviDB.Functions.JsonPathKey.Decode(path[start..i]), out current))
                    return null;
            }
            else if (path[i] == '[')
            {
                int start = ++i;
                while (i < path.Length && path[i] != ']') i++;
                int length = i - start;
                if (i < path.Length) i++;
                if (!int.TryParse(path.AsSpan(start, length), out int index) ||
                    current.ValueKind != JsonValueKind.Array || index < 0 ||
                    index >= current.GetArrayLength())
                    return null;
                current = current[index];
            }
            else
            {
                return null;
            }
        }
        return current;
    }
}
