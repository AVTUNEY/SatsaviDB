using System.Text.Json;

namespace SatsaviDB.Execution;

/// <summary>
/// Statement-cursor-owned traversal state for json_each/json_tree. The current
/// JsonElement is valid only while the owned JsonDocument remains open.
/// </summary>
internal sealed class JsonTableCursorState : IDisposable
{
    private struct Frame
    {
        internal bool IsArray;
        internal int NextArrayIndex;
        internal int ParentId;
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

    internal bool HasCurrent { get; private set; }
    internal bool CurrentIsArrayIndex { get; private set; }
    internal int CurrentArrayIndex { get; private set; }
    internal JsonElement CurrentValue { get; private set; }
    internal int CurrentId { get; private set; }
    internal int CurrentParentId { get; private set; }
    internal string CurrentPath { get; private set; } = "$";

    internal string CurrentName => _currentName ??= _currentProperty.Name;

    internal string CurrentFullKey => _currentFullKey ??=
        CurrentIsArrayIndex
            ? $"{CurrentPath}[{CurrentArrayIndex}]"
            : $"{CurrentPath}.{CurrentName}";

    internal bool TryOpen(string json, string basePath, bool isTree)
    {
        CloseDocument();
        try
        {
            return Initialize(JsonDocument.Parse(json), basePath, isTree);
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

    internal bool TryOpen(ReadOnlySpan<byte> utf8Json, string basePath, bool isTree)
    {
        CloseDocument();
        try
        {
            var reader = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: default);
            JsonDocument document = JsonDocument.ParseValue(ref reader);
            if (reader.Read())
            {
                document.Dispose();
                return false;
            }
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
        if (_document == null)
            return false;
        ResetTraversal();
        return MoveNext();
    }

    internal bool MoveNext()
    {
        HasCurrent = false;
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
            CurrentId = ++_nextId;
            CurrentParentId = frame.ParentId;
            CurrentPath = frame.Path;
            _currentFullKey = null;
            HasCurrent = true;

            if (_isTree && value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                Push(value, CurrentId, CurrentFullKey);
            return true;
        }

        return false;
    }

    internal long CountRows()
    {
        if (_document == null)
            return 0;
        return CountChildren(_root, _isTree);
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
    }

    public void Dispose() => CloseDocument();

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
        ResetTraversal();
        return true;
    }

    private void ResetTraversal()
    {
        _depth = 0;
        _nextId = 0;
        HasCurrent = false;
        if (_root.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            Push(_root, 0, _basePath);
    }

    private void Push(JsonElement container, int parentId, string path)
    {
        if (_depth == _frames.Length)
            Array.Resize(ref _frames, checked(_frames.Length * 2));

        ref Frame frame = ref _frames[_depth++];
        frame.ParentId = parentId;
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

    private static JsonElement? NavigateJsonPath(JsonElement root, string path)
    {
        if (string.IsNullOrEmpty(path) || path == "$")
            return root;

        JsonElement current = root;
        int i = path[0] == '$' ? 1 : 0;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                int start = ++i;
                while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
                if (current.ValueKind != JsonValueKind.Object ||
                    !current.TryGetProperty(path.AsSpan(start, i - start), out current))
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
