using System.Text.Json;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private static void ReadJsonTableColumn(JsonTableCursorState state,
        int column, ref Mem destination)
    {
        if (!state.HasCurrent)
        {
            destination.SetNull();
            return;
        }

        switch (column)
        {
            case 0:
                if (state.CurrentIsArrayIndex)
                    destination.SetInt64(state.CurrentArrayIndex);
                else
                    SetUtf8String(ref destination, state.CurrentName);
                break;
            case 1:
                ReadJsonValue(state.CurrentValue, atomOnly: false, ref destination);
                break;
            case 2:
                SetUtf8String(ref destination, JsonTypeName(state.CurrentValue));
                break;
            case 3:
                ReadJsonValue(state.CurrentValue, atomOnly: true, ref destination);
                break;
            case 4:
                destination.SetInt64(state.CurrentId);
                break;
            case 5:
                if (state.CurrentParentId == 0) destination.SetNull();
                else destination.SetInt64(state.CurrentParentId);
                break;
            case 6:
                SetUtf8String(ref destination, state.CurrentFullKey);
                break;
            case 7:
                SetUtf8String(ref destination, state.CurrentPath);
                break;
            default:
                destination.SetNull();
                break;
        }
    }

    private static void ReadJsonValue(JsonElement value, bool atomOnly,
        ref Mem destination)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                destination.SetNull();
                break;
            case JsonValueKind.True:
                destination.SetInt64(1);
                break;
            case JsonValueKind.False:
                destination.SetInt64(0);
                break;
            case JsonValueKind.Number:
                if (value.TryGetInt64(out long integer)) destination.SetInt64(integer);
                else destination.SetDouble(value.GetDouble());
                break;
            case JsonValueKind.String:
                SetUtf8String(ref destination, value.GetString() ?? "");
                break;
            case JsonValueKind.Array:
            case JsonValueKind.Object:
                if (atomOnly) destination.SetNull();
                else SetUtf8String(ref destination, value.GetRawText());
                break;
            default:
                destination.SetNull();
                break;
        }
    }

    private static string JsonTypeName(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.Null => "null",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => value.TryGetInt64(out _) ? "integer" : "real",
            JsonValueKind.String => "text",
            JsonValueKind.Array => "array",
            JsonValueKind.Object => "object",
            _ => "null",
        };
}
