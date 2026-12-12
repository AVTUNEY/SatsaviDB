using System.Collections.Generic;
using System.Text.Json;

namespace SatsaviDB.Functions;

internal enum JsonEditMode { Set, Insert, Replace }

internal sealed class JsonArrayNode
{
    internal List<object?> Items { get; } = new();
}

internal sealed class JsonObjectNode
{
    internal List<(string Name, object? Value)> Members { get; } = new();

    internal int IndexOf(string name) => Members.FindIndex(member => member.Name == name);

    internal void SetValue(int index, object? value) => Members[index] = (Members[index].Name, value);
}

internal static class JsonEditor
{
    internal static object? Parse(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.Array:
                var array = new JsonArrayNode();
                foreach (JsonElement item in element.EnumerateArray())
                    array.Items.Add(Parse(item));
                return array;
            case JsonValueKind.Object:
                var members = new JsonObjectNode();
                foreach (JsonProperty property in element.EnumerateObject())
                    members.Members.Add((property.Name, Parse(property.Value)));
                return members;
            default:
                return new RawJson(element.GetRawText());
        }
    }

    internal static object? Apply(
        object? root, (bool isIndex, string? key, int index)[] path, object? value, JsonEditMode mode)
        => TryApply(root, path, 0, value, mode, out object? edited) ? edited : root;

    internal static object? Remove(object? node, (bool isIndex, string? key, int index)[] path, int depth)
    {
        bool last = depth == path.Length - 1;
        if (path[depth].isIndex && node is JsonArrayNode array)
        {
            int index = ResolveIndex(array, path[depth].index);
            if (index < 0 || index >= array.Items.Count)
                return node;
            if (last)
                array.Items.RemoveAt(index);
            else
                array.Items[index] = Remove(array.Items[index], path, depth + 1);
        }
        else if (!path[depth].isIndex && node is JsonObjectNode members)
        {
            int index = members.IndexOf(path[depth].key!);
            if (index < 0)
                return node;
            if (last)
                members.Members.RemoveAt(index);
            else
                members.SetValue(index, Remove(members.Members[index].Value, path, depth + 1));
        }

        return node;
    }

    internal static object? InsertIntoArray(
        object? node, (bool isIndex, string? key, int index)[] path, int depth, object? value)
    {
        if (depth >= path.Length)
            return node;
        if (path[depth].isIndex && node is JsonArrayNode array)
        {
            int index = ResolveIndex(array, path[depth].index);
            if (index < 0)
                return node;
            if (depth == path.Length - 1)
                array.Items.Insert(System.Math.Min(index, array.Items.Count), value);
            else if (index < array.Items.Count)
                array.Items[index] = InsertIntoArray(array.Items[index], path, depth + 1, value);
        }
        else if (!path[depth].isIndex && node is JsonObjectNode members)
        {
            int index = members.IndexOf(path[depth].key!);
            if (index >= 0)
                members.SetValue(index, InsertIntoArray(members.Members[index].Value, path, depth + 1, value));
        }

        return node;
    }

    internal static object? MergePatch(object? target, object? patch)
    {
        if (patch is not JsonObjectNode changes)
            return patch;
        var result = target as JsonObjectNode ?? new JsonObjectNode();
        foreach (var (name, value) in changes.Members)
        {
            int index = result.IndexOf(name);
            if (value == null)
            {
                if (index >= 0)
                    result.Members.RemoveAt(index);
            }
            else if (index >= 0)
            {
                result.SetValue(index, MergePatch(result.Members[index].Value, value));
            }
            else
            {
                result.Members.Add((name, MergePatch(null, value)));
            }
        }

        return result;
    }

    private static bool TryApply(
        object? node, (bool isIndex, string? key, int index)[] path, int depth, object? value, JsonEditMode mode,
        out object? edited)
    {
        edited = value;
        if (depth == path.Length)
            return mode != JsonEditMode.Insert;

        edited = node;
        if (path[depth].isIndex)
        {
            if (node is not JsonArrayNode array)
                return false;
            int index = ResolveIndex(array, path[depth].index);
            if (index < 0 || index > array.Items.Count)
                return false;
            if (index == array.Items.Count)
            {
                if (!TryCreate(path, depth + 1, value, mode, out object? appended))
                    return false;
                array.Items.Add(appended);
                return true;
            }

            if (!TryApply(array.Items[index], path, depth + 1, value, mode, out object? item))
                return false;
            array.Items[index] = item;
            return true;
        }

        if (node is not JsonObjectNode members)
            return false;
        int position = members.IndexOf(path[depth].key!);
        if (position < 0)
        {
            if (!TryCreate(path, depth + 1, value, mode, out object? added))
                return false;
            members.Members.Add((path[depth].key!, added));
            return true;
        }

        if (!TryApply(members.Members[position].Value, path, depth + 1, value, mode, out object? member))
            return false;
        members.SetValue(position, member);
        return true;
    }

    private static bool TryCreate(
        (bool isIndex, string? key, int index)[] path, int depth, object? value, JsonEditMode mode, out object? created)
    {
        created = value;
        if (mode == JsonEditMode.Replace)
            return false;
        return depth == path.Length ||
               TryApply(path[depth].isIndex ? new JsonArrayNode() : new JsonObjectNode(), path, depth, value, mode, out created);
    }

    private static int ResolveIndex(JsonArrayNode array, int index)
        => index >= 0 ? index : array.Items.Count - (-index - 1);
}
