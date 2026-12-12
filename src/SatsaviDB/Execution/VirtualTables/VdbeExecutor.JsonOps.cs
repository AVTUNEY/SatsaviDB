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
                if (state.CurrentIsRoot)
                {
                    if (!state.TryGetRootKey(out string? rootName, out long rootIndex))
                        destination.SetNull();
                    else if (rootName != null)
                        SetUtf8String(ref destination, rootName);
                    else
                        destination.SetInt64(rootIndex);
                }
                else if (state.CurrentIsArrayIndex)
                    destination.SetInt64(state.CurrentArrayIndex);
                else
                    SetUtf8String(ref destination, state.CurrentName);
                break;
            case 1:
                ReadJsonValue(state, atomOnly: false, ref destination);
                break;
            case 2:
                SetUtf8String(ref destination, JsonTypeName(state));
                break;
            case 3:
                ReadJsonValue(state, atomOnly: true, ref destination);
                break;
            case 4:
                destination.SetInt64(state.CurrentId);
                break;
            case 5:
                if (state.CurrentParentId < 0) destination.SetNull();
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

    private static void ReadJsonValue(JsonTableCursorState state, bool atomOnly,
        ref Mem destination)
    {
        JsonValueKind valueKind = state.CurrentValueKind;
        switch (valueKind)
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
                if (state.TryGetCurrentInt64(out long integer)) destination.SetInt64(integer);
                else destination.SetDouble(state.GetCurrentDouble());
                break;
            case JsonValueKind.String:
                SetUtf8String(ref destination, state.GetCurrentStringValue());
                break;
            case JsonValueKind.Array:
            case JsonValueKind.Object:
                if (atomOnly) destination.SetNull();
                else if (!state.GetCurrentRawValue().IsEmpty)
                    destination.SetStringSpan(SatsaviDB.Functions.JsonFunctions.WithoutWhitespace(state.GetCurrentRawValue()));
                else
                    SetUtf8String(ref destination, SatsaviDB.Functions.JsonFunctions.MinifyJson(state.CurrentValue.GetRawText()));
                break;
            default:
                destination.SetNull();
                break;
        }
    }

    private static string JsonTypeName(JsonTableCursorState state)
        => state.CurrentValueKind switch
        {
            JsonValueKind.Null => "null",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => state.TryGetCurrentInt64(out _) ? "integer" : "real",
            JsonValueKind.String => "text",
            JsonValueKind.Array => "array",
            JsonValueKind.Object => "object",
            _ => "null",
        };
}
