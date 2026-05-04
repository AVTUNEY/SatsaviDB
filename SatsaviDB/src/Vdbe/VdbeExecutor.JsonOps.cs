using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Functions;
using SatsaviDB.Storage;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Utils.Common;
using SatsaviDB.Utils.Memory;
using SatsaviDB.Utils.Statistics;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    private static void JsonEachPopulate(
        System.Text.Json.JsonElement root,
        List<byte[]> rows, ref int id, int parentId, string path, bool isTree)
    {
        if (root.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var el in root.EnumerateArray())
            {
                int myId = ++id;
                string fk = $"{path}[{idx}]";
                rows.Add(SerializeMemRow(BuildJsonRow(idx, el, myId, parentId, fk, path)));
                if (isTree && (el.ValueKind == System.Text.Json.JsonValueKind.Array ||
                               el.ValueKind == System.Text.Json.JsonValueKind.Object))
                    JsonEachPopulate(el, rows, ref id, myId, fk, isTree);
                idx++;
            }
        }
        else if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
            {
                int myId = ++id;
                string fk = $"{path}.{prop.Name}";
                rows.Add(SerializeMemRow(BuildJsonRow(prop.Name, prop.Value, myId, parentId, fk, path)));
                if (isTree && (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Array ||
                               prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object))
                    JsonEachPopulate(prop.Value, rows, ref id, myId, fk, isTree);
            }
        }
    }

    private static Mem[] BuildJsonRow(object key,
        System.Text.Json.JsonElement value, int id, int parentId,
        string fullkey, string path)
    {
        var row = MemArrayPool.Rent(8);

        if (key is int ik)
        {
            row[0] = MemValuePool.RentInt();
            row[0].Flags = MemFlags.Int;
            row[0].I = ik;
        }
        else if (key is string sk)
        {
            row[0] = MakeStrMem(sk);
        }
        else
        {
            row[0] = MemValuePool.RentInt();
            row[0].Flags = MemFlags.Null;
        }

        switch (value.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Null:
                row[1] = MemValuePool.RentInt();
                row[1].Flags = MemFlags.Null;
                row[2] = MakeStrMem("null");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Null;
                break;
            case System.Text.Json.JsonValueKind.True:
                row[1] = MemValuePool.RentInt();
                row[1].Flags = MemFlags.Int;
                row[1].I = 1;
                row[2] = MakeStrMem("true");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Int;
                row[3].I = 1;
                break;
            case System.Text.Json.JsonValueKind.False:
                row[1] = MemValuePool.RentInt();
                row[1].Flags = MemFlags.Int;
                row[1].I = 0;
                row[2] = MakeStrMem("false");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Int;
                row[3].I = 0;
                break;
            case System.Text.Json.JsonValueKind.Number:
                if (value.TryGetInt64(out long lv))
                {
                    row[1] = MemValuePool.RentInt();
                    row[1].Flags = MemFlags.Int;
                    row[1].I = lv;
                    row[2] = MakeStrMem("integer");
                    row[3] = MemValuePool.RentInt();
                    row[3].Flags = MemFlags.Int;
                    row[3].I = lv;
                }
                else
                {
                    var dv = value.GetDouble();
                    row[1] = MemValuePool.RentReal();
                    row[1].Flags = MemFlags.Real;
                    row[1].R = dv;
                    row[2] = MakeStrMem("real");
                    row[3] = MemValuePool.RentReal();
                    row[3].Flags = MemFlags.Real;
                    row[3].R = dv;
                }

                break;
            case System.Text.Json.JsonValueKind.String:
                var sv = value.GetString() ?? "";
                row[1] = MakeStrMem(sv);
                row[2] = MakeStrMem("text");
                row[3] = MakeStrMem(sv);
                break;
            case System.Text.Json.JsonValueKind.Array:
                row[1] = MakeStrMem(value.GetRawText());
                row[2] = MakeStrMem("array");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Null;
                break;
            case System.Text.Json.JsonValueKind.Object:
                row[1] = MakeStrMem(value.GetRawText());
                row[2] = MakeStrMem("object");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Null;
                break;
            default:
                row[1] = MemValuePool.RentInt();
                row[1].Flags = MemFlags.Null;
                row[2] = MakeStrMem("null");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Null;
                break;
        }

        row[4] = MemValuePool.RentInt();
        row[4].Flags = MemFlags.Int;
        row[4].I = id;

        row[5] = parentId == 0 ? MemValuePool.RentInt() : MemValuePool.RentInt();
        row[5].Flags = parentId == 0 ? MemFlags.Null : MemFlags.Int;
        if (parentId != 0) row[5].I = parentId;

        row[6] = MakeStrMem(fullkey);

        row[7] = MakeStrMem(path);

        return row;
    }

    private static System.Text.Json.JsonElement? NavigateJsonPath(
        System.Text.Json.JsonElement root, string path)
    {
        if (string.IsNullOrEmpty(path) || path == "$")
            return root;

        var current = root;
        int i = 0;
        if (i < path.Length && path[i] == '$') i++;

        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                i++;
                int start = i;
                while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
                string key = path[start..i];
                if (current.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
                if (!current.TryGetProperty(key, out current)) return null;
            }
            else if (path[i] == '[')
            {
                i++;
                int start = i;
                while (i < path.Length && path[i] != ']') i++;
                string idxStr = path[start..i];
                if (i < path.Length) i++;
                if (!int.TryParse(idxStr, out int idx)) return null;
                if (current.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
                if (idx < 0 || idx >= current.GetArrayLength()) return null;
                current = current[idx];
            }
            else return null;
        }

        return current;
    }
}
