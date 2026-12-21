using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal static class JsonFunctions
{
    [ThreadStatic]
    private static StringBuilder? _jsonSb;

    [ThreadStatic]
    private static PathStringCacheEntry[]? _pathStringCache;

    [ThreadStatic]
    private static int _pathStringCacheNext;

    private struct PathStringCacheEntry
    {
        internal byte[]? Buffer;
        internal int Length;
        internal string? Value;
    }

    private static readonly ConcurrentDictionary<string, (bool isIndex, string? key, int index)[]>
        s_pathCache = new(StringComparer.Ordinal);
    internal static void RegisterAll()
    {
        R("json", 1, JsonValidate);
        R("json_valid", 1, JsonValid);
        R("json_valid", 2, JsonValid);
        R("json_quote", 1, JsonQuote);
        R("json_type", -1, JsonType);
        R("json_extract", -1, JsonExtract);
        R("json_extract_json", -1, JsonExtractJson);
        R("->", 2, JsonArrowJson);
        R("->>", 2, JsonArrowValue);
        R("json_object", -1, JsonObject);
        R("json_array", -1, JsonArray);
        R("json_array_length", -1, JsonArrayLength);
        R("json_array_insert", -1, JsonArrayInsert);
        R("json_keys", -1, JsonKeys);
        R("json_remove", -1, JsonRemove);
        R("json_set", -1, JsonSet);
        R("json_insert", -1, JsonInsert);
        R("json_replace", -1, JsonReplace);
        R("json_patch", 2, JsonPatch);
        R("json_pretty", 1, JsonPretty);
        R("json_pretty", 2, JsonPretty);
        R("json_error_position", 1, JsonErrorPosition);
        R("jsonb", 1, JsonValidate);
        R("jsonb_array", -1, JsonArray);
        R("jsonb_object", -1, JsonObject);
        R("jsonb_insert", -1, JsonInsert);
        R("jsonb_patch", 2, JsonPatch);
        R("jsonb_remove", -1, JsonRemove);
        R("jsonb_replace", -1, JsonReplace);
        R("jsonb_set", -1, JsonSet);
        R("jsonb_extract", -1, JsonExtract);
        R("jsonb_each", -1, JsonbTvfScalarError);
        R("jsonb_tree", -1, JsonbTvfScalarError);

        R("jsonb_valid", 1, JsonValid);
        R("jsonb_valid", 2, JsonValid);
        R("jsonb_quote", 1, JsonQuote);
        R("jsonb_type", -1, JsonType);
        R("jsonb_keys", -1, JsonKeys);
        R("jsonb_array_length", -1, JsonArrayLength);
        R("jsonb_array_insert", -1, JsonArrayInsert);
        R("jsonb_error_position", 1, JsonErrorPosition);
        R("jsonb_pretty", 1, JsonPretty);
        R("jsonb_pretty", 2, JsonPretty);

        R("json_parse", 1, JsonValidate);
    }

    private static void R(string name, int nArg, SatsaviScalarFunc fn)
        => FunctionRegistry.Register(new FuncDef(name, nArg, fn));

    private static string? MemStr(Mem m)
    {
        if ((m.Flags & MemFlags.Null) != 0) return null;
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return m.I.ToString(CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Real) != 0)
            return VdbeMem.FormatDouble(m.R);
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        return null;
    }

    private static string? PathStr(in Mem value)
    {
        if ((value.Flags & MemFlags.Str) == 0 || value.Z == null)
            return MemStr(value);

        const int CacheSize = 8;
        var cache = _pathStringCache ??= new PathStringCacheEntry[CacheSize];
        ReadOnlySpan<byte> utf8 = value.Z.AsSpan(0, value.N);
        for (int i = 0; i < cache.Length; i++)
        {
            ref PathStringCacheEntry entry = ref cache[i];
            if (entry.Length == value.N && entry.Buffer != null &&
                utf8.SequenceEqual(entry.Buffer))
                return entry.Value;
        }

        string decoded = Encoding.UTF8.GetString(utf8);
        ref PathStringCacheEntry replacement =
            ref cache[_pathStringCacheNext++ & (CacheSize - 1)];
        replacement.Buffer = utf8.ToArray();
        replacement.Length = value.N;
        replacement.Value = decoded;
        return decoded;
    }

    private const string MalformedJson = "malformed JSON";

    private static bool TryParseJson(ref string? text, out JsonDocument? doc)
    {
        doc = null;
        if (text == null) return false;
        try { doc = JsonDocument.Parse(text); return true; }
        catch (JsonException) { }
        if (!Json5Text.TryConvert(text, out string converted))
            return false;
        text = converted;
        doc = JsonDocument.Parse(converted);
        return true;
    }

    private static JsonDocument ParseJsonInput(ref string text)
    {
        string? input = text;
        if (!TryParseJson(ref input, out var doc))
            throw new JsonException(MalformedJson);
        text = input!;
        return doc!;
    }

    private static bool TryGetStrictJson(ref ReadOnlySpan<byte> json)
    {
        if (IsWellFormedJson(json))
            return true;
        if (!Json5Text.TryConvert(json, out byte[] converted))
            return false;
        json = converted;
        return true;
    }

    private static bool TryParseJsonOrFail(SatsaviContext ctx, ref string? text, out JsonDocument? doc)
    {
        if (TryParseJson(ref text, out doc))
            return true;
        if (text == null)
            ctx.SetNull();
        else
            ctx.SetError(MalformedJson);
        return false;
    }

    internal static ReadOnlySpan<byte> WithoutWhitespace(ReadOnlySpan<byte> json)
    {
        if (json.IndexOfAny(" \t\n\r"u8) < 0)
            return json;

        var compact = new byte[json.Length];
        int length = 0;
        bool inString = false;
        for (int i = 0; i < json.Length; i++)
        {
            byte c = json[i];
            if (!inString && IsJsonWhitespace((char)c))
                continue;
            compact[length++] = c;
            if (c == (byte)'"')
                inString = !inString;
            else if (inString && c == (byte)'\\')
                compact[length++] = json[++i];
        }

        return compact.AsSpan(0, length);
    }

    internal static string MinifyJson(string json)
    {
        bool needsCopy = false;
        bool inString = false;
        for (int k = 0; k < json.Length; k++)
        {
            char c = json[k];
            if (inString)
            {
                if (c == '\\')
                    k++;
                else if (c == '"')
                    inString = false;
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if (IsJsonWhitespace(c))
            {
                needsCopy = true;
                break;
            }
        }

        if (!needsCopy)
            return json;

        var builder = new StringBuilder(json.Length);
        inString = false;
        for (int k = 0; k < json.Length; k++)
        {
            char c = json[k];
            if (inString)
            {
                builder.Append(c);
                if (c == '\\' && k + 1 < json.Length)
                    builder.Append(json[++k]);
                else if (c == '"')
                    inString = false;
            }
            else if (c == '"')
            {
                inString = true;
                builder.Append(c);
            }
            else if (!IsJsonWhitespace(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static bool IsJsonWhitespace(char c) => c is ' ' or '\t' or '\n' or '\r';

    internal static bool IsWellFormedJson(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, isFinalBlock: true, state: default);
            if (!reader.Read())
                return false;
            reader.Skip();
            return !reader.Read();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonElement? NavigatePath(JsonElement root, string path)
    {
        var parts = GetPathParts(path);
        return parts == null ? null : NavigateParts(root, parts);
    }

    private static JsonElement? NavigateParts(JsonElement root, (bool isIndex, string? key, int index)[] parts)
    {
        var cur = root;
        foreach (var part in parts)
        {
            if (part.isIndex)
            {
                if (cur.ValueKind != JsonValueKind.Array) return null;
                int length = cur.GetArrayLength();
                long idx = part.index >= 0 ? part.index : length - (-(long)part.index - 1);
                if (idx < 0 || idx >= length) return null;
                cur = cur[(int)idx];
            }
            else
            {
                if (cur.ValueKind != JsonValueKind.Object) return null;
                if (!cur.TryGetProperty(part.key!, out cur)) return null;
            }
        }
        return cur;
    }

    private static (bool isIndex, string? key, int index)[]? GetPathParts(string path)
    {
        if (s_pathCache.TryGetValue(path, out var cached))
            return cached;

        var parsed = ParseLookupPath(path);
        if (parsed != null && s_pathCache.Count < 256)
            s_pathCache.TryAdd(path, parsed);
        return parsed;
    }

    private static (bool isIndex, string? key, int index)[]? ParseLookupPath(string path)
    {
        if (path.Length == 0 || path[0] != '$')
            return null;
        var parts = new List<(bool isIndex, string? key, int index)>();
        int i = 1;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                i++;
                string key;
                if (i < path.Length && path[i] == '"')
                {
                    int close = JsonPathKey.FindClosingQuote(path, i);
                    if (close < 0)
                        return null;
                    key = JsonPathKey.Decode(path[(i + 1)..close]);
                    i = close + 1;
                }
                else
                {
                    int start = i;
                    while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
                    if (i == start)
                        return null;
                    key = JsonPathKey.Decode(path[start..i]);
                }
                parts.Add((false, key, 0));
            }
            else if (path[i] == '[')
            {
                i++;
                int index;
                if (i < path.Length && path[i] == '#')
                {
                    i++;
                    long fromEnd = 0;
                    if (i < path.Length && path[i] == '-')
                    {
                        i++;
                        if (!TryReadPathDigits(path, ref i, out fromEnd))
                            return null;
                    }
                    index = -(int)Math.Min(fromEnd, int.MaxValue - 1) - 1;
                }
                else
                {
                    if (!TryReadPathDigits(path, ref i, out long position))
                        return null;
                    index = (int)Math.Min(position, int.MaxValue);
                }
                if (i >= path.Length || path[i] != ']')
                    return null;
                i++;
                parts.Add((true, null, index));
            }
            else
            {
                return null;
            }
        }
        return parts.ToArray();
    }

    private static bool TryReadPathDigits(string path, ref int i, out long value)
    {
        value = 0;
        int start = i;
        while (i < path.Length && path[i] >= '0' && path[i] <= '9')
        {
            if (value < int.MaxValue)
                value = value * 10 + (path[i] - '0');
            i++;
        }
        return i > start;
    }

    private static bool HasIndexFromEnd((bool isIndex, string? key, int index)[] parts)
    {
        foreach (var part in parts)
        {
            if (part.isIndex && part.index < 0)
                return true;
        }
        return false;
    }

    private static (bool isIndex, string? key, int index)[]? LookupParts(SatsaviContext ctx, in Mem pathArgument, out bool isNull)
    {
        isNull = (pathArgument.Flags & MemFlags.Null) != 0;
        if (isNull)
            return null;
        string path = PathStr(in pathArgument) ?? string.Empty;
        var parts = GetPathParts(path);
        if (parts == null)
            ctx.SetError($"bad JSON path: '{path}'");
        return parts;
    }

    private static string AbbreviatedPath(in Mem pathArgument)
    {
        string path = PathStr(in pathArgument) ?? string.Empty;
        if (path.Length > 0 && path[0] == '$')
            return path;
        if ((pathArgument.Flags & MemFlags.Int) != 0)
            return path.StartsWith('-') ? "$[#" + path + "]" : "$[" + path + "]";
        bool alphanumeric = true;
        foreach (char c in path)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                alphanumeric = false;
                break;
            }
        }
        if (alphanumeric)
            return "$." + path;
        if (path.Length >= 3 && path[0] == '[' && path[^1] == ']')
            return "$" + path;
        return "$.\"" + path + "\"";
    }

    private static void SetFromJsonElement(SatsaviContext ctx, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Null:
                ctx.SetNull();
                break;
            case JsonValueKind.True:
                ctx.SetInt64(1);
                break;
            case JsonValueKind.False:
                ctx.SetInt64(0);
                break;
            case JsonValueKind.Number:
                if (el.TryGetInt64(out long lv)) ctx.SetInt64(lv);
                else ctx.SetDouble(el.GetDouble());
                break;
            case JsonValueKind.String:
                ctx.SetText(el.GetString() ?? "");
                break;
            default:
                ctx.SetJson(MinifyJson(el.GetRawText()));
                break;
        }
    }

    private static bool TryExtractWithReader(
        SatsaviContext ctx,
        ReadOnlySpan<byte> json,
        (bool isIndex, string? key, int index)[] path)
    {
        if (!TryGetStrictJson(ref json))
        {
            ctx.SetError(MalformedJson);
            return true;
        }

        try
        {
            var reader = new Utf8JsonReader(json, isFinalBlock: true, state: default);
            if (!reader.Read() || !TryNavigate(ref reader, json, path, 0, ctx))
            {
                ctx.SetNull();
                return true;
            }
            return true;
        }
        catch (JsonException)
        {
            ctx.SetNull();
            return true;
        }
    }

    private static bool TryNavigate(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> json,
        (bool isIndex, string? key, int index)[] path,
        int depth,
        SatsaviContext ctx)
    {
        if (depth == path.Length)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    ctx.SetNull();
                    return true;
                case JsonTokenType.True:
                    ctx.SetInt64(1);
                    return true;
                case JsonTokenType.False:
                    ctx.SetInt64(0);
                    return true;
                case JsonTokenType.Number:
                    if (reader.TryGetInt64(out long integer)) ctx.SetInt64(integer);
                    else ctx.SetDouble(reader.GetDouble());
                    return true;
                case JsonTokenType.String:
                    ctx.SetText(reader.GetString() ?? string.Empty);
                    return true;
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    int start = checked((int)reader.TokenStartIndex);
                    reader.Skip();
                    int end = checked((int)reader.BytesConsumed);
                    ctx.SetJson(MinifyJson(Encoding.UTF8.GetString(json.Slice(start, end - start))));
                    return true;
                default:
                    return false;
            }
        }

        var part = path[depth];
        if (!part.isIndex && reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    return false;
                bool matches = reader.ValueTextEquals(part.key!);
                if (!reader.Read()) return false;
                if (matches)
                    return TryNavigate(ref reader, json, path, depth + 1, ctx);
                reader.Skip();
            }
            return false;
        }

        if (part.isIndex && reader.TokenType == JsonTokenType.StartArray)
        {
            int index = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (index++ == part.index)
                    return TryNavigate(ref reader, json, path, depth + 1, ctx);
                reader.Skip();
            }
        }
        return false;
    }

    private static bool TryGetArrayLengthWithReader(
        ReadOnlySpan<byte> json,
        (bool isIndex, string? key, int index)[] path,
        out int length)
    {
        length = 0;
        try
        {
            var reader = new Utf8JsonReader(json, isFinalBlock: true, state: default);
            return reader.Read() && TryNavigateToArray(
                ref reader, path, 0, out length);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryNavigateToArray(
        ref Utf8JsonReader reader,
        (bool isIndex, string? key, int index)[] path,
        int depth,
        out int length)
    {
        length = 0;
        if (depth == path.Length)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
                return true;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                length++;
                reader.Skip();
            }
            return reader.TokenType == JsonTokenType.EndArray;
        }

        var part = path[depth];
        if (!part.isIndex && reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    return false;
                bool matches = reader.ValueTextEquals(part.key!);
                if (!reader.Read()) return false;
                if (matches)
                    return TryNavigateToArray(ref reader, path, depth + 1, out length);
                reader.Skip();
            }
            return false;
        }

        if (part.isIndex && reader.TokenType == JsonTokenType.StartArray)
        {
            int index = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (index++ == part.index)
                    return TryNavigateToArray(ref reader, path, depth + 1, out length);
                reader.Skip();
            }
        }
        return false;
    }

    internal const string BlobNotAllowed = "JSON cannot hold BLOB values";

    private static string MemToJsonValue(Mem m)
    {
        if (m.IsJson)
            return Encoding.UTF8.GetString(m.Z!, 0, m.N);
        if ((m.Flags & MemFlags.Null) != 0) return "null";
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return m.I.ToString(CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Real) != 0)
            return VdbeMem.FormatDouble(m.R);
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
        {
            string s = Encoding.UTF8.GetString(m.Z, 0, m.N);
            return JsonValueWriter.Serialize(s);
        }
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            throw new SatsaviException(BlobNotAllowed);
        return "null";
    }

    private static void JsonValidate(SatsaviContext ctx, Mem[] args)
    {
        if ((args[0].Flags & MemFlags.Null) != 0) { ctx.SetNull(); return; }
        string? text = MemStr(args[0]);
        if (!TryParseJsonOrFail(ctx, ref text, out var doc)) return;
        doc!.Dispose();
        ctx.SetJson(MinifyJson(text!));
    }

    private static void JsonValid(SatsaviContext ctx, Mem[] args)
    {
        if ((args[0].Flags & MemFlags.Null) != 0) { ctx.SetNull(); return; }
        long flags = 1;
        if (ctx.ArgCount > 1)
        {
            if ((args[1].Flags & MemFlags.Null) != 0) { ctx.SetNull(); return; }
            flags = SqlNumericText.ValueInt64(in args[1]);
        }

        if (flags < 1 || flags > 15)
        {
            ctx.SetError("FLAGS parameter to json_valid() must be between 1 and 15");
            return;
        }

        bool valid = false;
        if ((args[0].Flags & MemFlags.Blob) != 0 && args[0].Z != null)
        {
            ReadOnlySpan<byte> blob = args[0].Z.AsSpan(0, args[0].N);
            if (JsonbValidity.MightBeJsonb(blob))
            {
                if ((flags & 0x04) != 0)
                {
                    valid = true;
                }
                else if ((flags & 0x08) != 0)
                {
                    ctx.SetInt64(JsonbValidity.IsStrictlyValid(blob) ? 1 : 0);
                    return;
                }
            }
        }

        if (!valid && (flags & 0x03) != 0)
        {
            string? text = MemStr(args[0]);
            if (text != null)
            {
                try
                {
                    using var strict = JsonDocument.Parse(text);
                    valid = true;
                }
                catch (JsonException)
                {
                    valid = (flags & 0x02) != 0 && Json5Text.TryConvert(text, out _);
                }
            }
        }

        ctx.SetInt64(valid ? 1 : 0);
    }

    private static void JsonQuote(SatsaviContext ctx, Mem[] args)
    {
        ctx.SetJson(MemToJsonValue(args[0]));
    }

    private static void JsonType(SatsaviContext ctx, Mem[] args)
    {
        string? text = MemStr(args[0]);
        if (text == null) { ctx.SetNull(); return; }
        var parts = Array.Empty<(bool isIndex, string? key, int index)>();
        if (ctx.ArgCount > 1)
        {
            parts = LookupParts(ctx, in args[1], out bool isNull);
            if (parts == null)
            {
                if (isNull) ctx.SetNull();
                return;
            }
        }
        if (!TryParseJsonOrFail(ctx, ref text, out var doc)) return;
        using (doc)
        {
            var nav = NavigateParts(doc!.RootElement, parts);
            if (nav == null) { ctx.SetNull(); return; }
            JsonElement el = nav.Value;
            ctx.SetText(el.ValueKind switch
            {
                JsonValueKind.Object => "object",
                JsonValueKind.Array => "array",
                JsonValueKind.String => "text",
                JsonValueKind.Number => el.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') < 0 ? "integer" : "real",
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => "null",
                _ => "null",
            });
        }
    }

    private static void JsonExtract(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount < 2 || (args[0].Flags & MemFlags.Null) != 0) { ctx.SetNull(); return; }
        var paths = new (bool isIndex, string? key, int index)[ctx.ArgCount - 1][];
        for (int i = 1; i < ctx.ArgCount; i++)
        {
            var parts = LookupParts(ctx, in args[i], out bool isNull);
            if (parts == null)
            {
                if (isNull) ctx.SetNull();
                return;
            }
            paths[i - 1] = parts;
        }

        ExtractParts(ctx, args, paths, asJson: false);
    }

    private static void JsonArrowJson(SatsaviContext ctx, Mem[] args) => JsonArrow(ctx, args, asJson: true);

    private static void JsonArrowValue(SatsaviContext ctx, Mem[] args)
    {
        JsonArrow(ctx, args, asJson: false);
        ctx.Result.Flags &= ~MemFlags.Subtype;
    }

    private static void JsonArrow(SatsaviContext ctx, Mem[] args, bool asJson)
    {
        if ((args[0].Flags & MemFlags.Null) != 0 || (args[1].Flags & MemFlags.Null) != 0) { ctx.SetNull(); return; }
        string label = PathStr(in args[1]) ?? "";
        var parts = label.Contains('"', StringComparison.Ordinal) && label[0] != '$' && label[0] != '['
            ? [(false, label, 0)]
            : GetPathParts(AbbreviatedPath(in args[1]));
        if (parts == null)
        {
            ctx.SetError($"bad JSON path: '{PathStr(in args[1])}'");
            return;
        }

        ExtractParts(ctx, args, new[] { parts }, asJson);
    }

    private static void ExtractParts(SatsaviContext ctx, Mem[] args, (bool isIndex, string? key, int index)[][] paths, bool asJson)
    {
        if (paths.Length == 1 && !asJson && !HasIndexFromEnd(paths[0]) &&
            (args[0].Flags & MemFlags.Str) != 0 && args[0].Z != null)
        {
            TryExtractWithReader(ctx, args[0].Z.AsSpan(0, args[0].N), paths[0]);
            return;
        }

        JsonDocument? ownedDocument = null;
        JsonDocument? doc;
        if (ctx.Db is SatsaviConnection connection &&
            (args[0].Flags & MemFlags.Str) != 0 && args[0].Z != null)
        {
            if (!connection.TryGetCachedJsonDocument(
                    args[0].Z.AsSpan(0, args[0].N), out doc))
            {
                ctx.SetError(MalformedJson);
                return;
            }
        }
        else
        {
            string? text = MemStr(args[0]);
            if (!TryParseJsonOrFail(ctx, ref text, out ownedDocument))
                return;
            doc = ownedDocument;
        }

        try
        {
            if (paths.Length == 1)
            {
                var el = NavigateParts(doc!.RootElement, paths[0]);
                if (el == null) ctx.SetNull();
                else if (asJson) SetFromJsonElementAsJson(ctx, el.Value);
                else SetFromJsonElement(ctx, el.Value);
            }
            else
            {
                var sb = _jsonSb ??= new StringBuilder(256);
                sb.Clear();
                sb.Append('[');
                for (int i = 0; i < paths.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    var el = NavigateParts(doc!.RootElement, paths[i]);
                    sb.Append(el.HasValue ? MinifyJson(el.Value.GetRawText()) : "null");
                }
                sb.Append(']');
                ctx.SetJson(sb.ToString());
            }
        }
        finally
        {
            ownedDocument?.Dispose();
        }
    }

    private static void JsonObject(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount % 2 != 0)
            ctx.SetError("json_object() requires an even number of arguments");
        var sb = _jsonSb ??= new StringBuilder(256);
        sb.Clear();
        sb.Append('{');
        for (int i = 0; i < ctx.ArgCount; i += 2)
        {
            if (i > 0) sb.Append(',');
            if ((args[i].Flags & MemFlags.Str) == 0)
                ctx.SetError("json_object() labels must be TEXT");
            string key = MemStr(args[i]) ?? "";
            JsonValueWriter.AppendQuoted(sb, key);
            sb.Append(':');
            sb.Append(MemToJsonValue(args[i + 1]));
        }
        sb.Append('}');
        ctx.SetJson(sb.ToString());
    }

    private static void JsonArray(SatsaviContext ctx, Mem[] args)
    {
        var sb = _jsonSb ??= new StringBuilder(256);
        sb.Clear();
        sb.Append('[');
        for (int i = 0; i < ctx.ArgCount; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(MemToJsonValue(args[i]));
        }
        sb.Append(']');
        ctx.SetJson(sb.ToString());
    }

    private static void JsonArrayLength(SatsaviContext ctx, Mem[] args)
    {
        if ((args[0].Flags & MemFlags.Null) != 0) { ctx.SetNull(); return; }
        var parts = Array.Empty<(bool isIndex, string? key, int index)>();
        if (ctx.ArgCount > 1)
        {
            parts = LookupParts(ctx, in args[1], out bool isNull);
            if (parts == null)
            {
                if (isNull) ctx.SetNull();
                return;
            }
        }

        if ((args[0].Flags & MemFlags.Str) != 0 && args[0].Z != null && !HasIndexFromEnd(parts))
        {
            ReadOnlySpan<byte> input = args[0].Z.AsSpan(0, args[0].N);
            if (!TryGetStrictJson(ref input))
                ctx.SetError(MalformedJson);
            else if (TryGetArrayLengthWithReader(input, parts, out int directLength))
                ctx.SetInt64(directLength);
            else
                ctx.SetNull();
            return;
        }

        JsonDocument? ownedDocument = null;
        JsonDocument? doc;
        if (ctx.Db is SatsaviConnection connection &&
            (args[0].Flags & MemFlags.Str) != 0 && args[0].Z != null)
        {
            if (!connection.TryGetCachedJsonDocument(
                    args[0].Z.AsSpan(0, args[0].N), out doc))
            {
                ctx.SetError(MalformedJson);
                return;
            }
        }
        else
        {
            string? text = MemStr(args[0]);
            if (!TryParseJsonOrFail(ctx, ref text, out ownedDocument))
                return;
            doc = ownedDocument;
        }

        try
        {
            var el = NavigateParts(doc!.RootElement, parts);
            if (el == null) { ctx.SetNull(); return; }
            ctx.SetInt64(el.Value.ValueKind == JsonValueKind.Array ? el.Value.GetArrayLength() : 0);
        }
        finally
        {
            ownedDocument?.Dispose();
        }
    }

    private static void JsonKeys(SatsaviContext ctx, Mem[] args)
    {
        string? text = MemStr(args[0]);
        if (!TryParseJsonOrFail(ctx, ref text, out var doc)) return;
        using (doc)
        {
            JsonElement el = doc!.RootElement;
            if (ctx.ArgCount > 1)
            {
                string? path = PathStr(in args[1]);
                var nav = path != null ? NavigatePath(el, path) : (JsonElement?)el;
                if (nav == null) { ctx.SetNull(); return; }
                el = nav.Value;
            }
            if (el.ValueKind != JsonValueKind.Object) { ctx.SetNull(); return; }
            var sb = _jsonSb ??= new StringBuilder(256);
            sb.Clear();
            sb.Append('[');
            bool first = true;
            foreach (var prop in el.EnumerateObject())
            {
                if (!first) sb.Append(',');
                JsonValueWriter.AppendQuoted(sb, prop.Name);
                first = false;
            }
            sb.Append(']');
            ctx.SetText(sb.ToString());
        }
    }

    private static void JsonRemove(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount < 2) { ctx.SetNull(); return; }
        string? text = MemStr(args[0]);
        if (text == null) { ctx.SetNull(); return; }
        try
        {
            using var doc = ParseJsonInput(ref text);

            var node = JsonEditor.Parse(doc.RootElement);
            for (int i = 1; i < ctx.ArgCount; i++)
            {
                var path = LookupParts(ctx, in args[i], out _);
                if (path == null || path.Length == 0)
                {
                    ctx.SetNull();
                    return;
                }

                node = JsonEditor.Remove(node, path, 0);
            }
            ctx.SetJson(SerializeNode(node));
        }
        catch (JsonException)
        {
            ctx.SetError(MalformedJson);
        }
        catch (Exception exception) when (IsJsonInputError(exception))
        {
            ctx.SetNull();
        }
    }

    private static void JsonSetCore(SatsaviContext ctx, Mem[] args, JsonEditMode mode)
    {
        if (ctx.ArgCount % 2 == 0)
            ctx.SetError($"json_{mode.ToString().ToLowerInvariant()}() needs an odd number of arguments");
        string? text = MemStr(args[0]);
        if (text == null) { ctx.SetNull(); return; }
        try
        {
            using var doc = ParseJsonInput(ref text);
            var node = JsonEditor.Parse(doc.RootElement);
            for (int i = 1; i + 1 < ctx.ArgCount; i += 2)
            {
                var path = LookupParts(ctx, in args[i], out _);
                if (path == null) continue;
                node = JsonEditor.Apply(node, path, new RawJson(MemToJsonValue(args[i + 1])), mode);
            }
            ctx.SetJson(SerializeNode(node));
        }
        catch (JsonException)
        {
            ctx.SetError(MalformedJson);
        }
        catch (Exception exception) when (IsJsonInputError(exception))
        {
            ctx.SetNull();
        }
    }

    private static void JsonSet(SatsaviContext ctx, Mem[] args) => JsonSetCore(ctx, args, JsonEditMode.Set);
    private static void JsonInsert(SatsaviContext ctx, Mem[] args) => JsonSetCore(ctx, args, JsonEditMode.Insert);
    private static void JsonReplace(SatsaviContext ctx, Mem[] args) => JsonSetCore(ctx, args, JsonEditMode.Replace);

    private static void JsonPatch(SatsaviContext ctx, Mem[] args)
    {
        string? base_ = MemStr(args[0]);
        string? patch = MemStr(args[1]);
        if (base_ == null || patch == null) { ctx.SetNull(); return; }
        try
        {
            using var baseDoc = ParseJsonInput(ref base_);
            using var patchDoc = ParseJsonInput(ref patch);
            var node = JsonEditor.MergePatch(
                JsonEditor.Parse(baseDoc.RootElement), JsonEditor.Parse(patchDoc.RootElement));
            ctx.SetJson(SerializeNode(node));
        }
        catch (JsonException)
        {
            ctx.SetError(MalformedJson);
        }
        catch (Exception exception) when (IsJsonInputError(exception))
        {
            ctx.SetNull();
        }
    }

    private static string SerializeNode(object? node)
    {
        return JsonValueWriter.Serialize(node);
    }

    private static void SetFromJsonElementAsJson(SatsaviContext ctx, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Null: ctx.SetJson("null"); break;
            case JsonValueKind.True: ctx.SetJson("true"); break;
            case JsonValueKind.False: ctx.SetJson("false"); break;
            case JsonValueKind.Number:
                ctx.SetJson(el.GetRawText());
                break;
            case JsonValueKind.String:
                ctx.SetJson(JsonValueWriter.Serialize(el.GetString()));
                break;
            default:
                ctx.SetJson(MinifyJson(el.GetRawText()));
                break;
        }
    }

    private static void JsonExtractJson(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount < 2) { ctx.SetNull(); return; }
        string? text = MemStr(args[0]);
        if (!TryParseJsonOrFail(ctx, ref text, out var doc)) return;
        using (doc)
        {
            if (ctx.ArgCount == 2)
            {
                string? path = PathStr(in args[1]);
                var el = path != null ? NavigatePath(doc!.RootElement, path) : null;
                if (el == null) ctx.SetNull();
                else SetFromJsonElementAsJson(ctx, el.Value);
            }
            else
            {
                var sb = _jsonSb ??= new StringBuilder(256);
                sb.Clear();
                sb.Append('[');
                for (int i = 1; i < ctx.ArgCount; i++)
                {
                    if (i > 1) sb.Append(',');
                    string? path = PathStr(in args[i]);
                    var el = path != null ? NavigatePath(doc!.RootElement, path) : null;
                    sb.Append(el.HasValue ? MinifyJson(el.Value.GetRawText()) : "null");
                }
                sb.Append(']');
                ctx.SetJson(sb.ToString());
            }
        }
    }

    private static void JsonPretty(SatsaviContext ctx, Mem[] args)
    {
        string? text = MemStr(args[0]);
        if (text == null) { ctx.SetNull(); return; }
        if (!TryParseJsonOrFail(ctx, ref text, out var doc)) return;
        using (doc)
        {
            string indent = ctx.ArgCount > 1 ? (MemStr(args[1]) ?? "    ") : "    ";
            ctx.SetText(PrettyPrint(doc!.RootElement, indent, 0));
        }
    }

    private static string RepeatString(string s, int n)
    {
        if (n <= 0) return "";
        if (n == 1) return s;
        if (s.Length == 1) return new string(s[0], n);
        var sb = new StringBuilder(s.Length * n);
        for (int i = 0; i < n; i++) sb.Append(s);
        return sb.ToString();
    }

    private static string PrettyPrint(JsonElement el, string indent, int depth)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                {
                    int count = 0;
                    foreach (var _ in el.EnumerateObject()) count++;
                    if (count == 0) return "{}";
                    string padInner = RepeatString(indent, depth + 1);
                    string pad = RepeatString(indent, depth);
                    var sb = new StringBuilder("{\n");
                    int idx = 0;
                    foreach (var prop in el.EnumerateObject())
                    {
                        sb.Append(padInner);
                        JsonValueWriter.AppendQuoted(sb, prop.Name);
                        sb.Append(": ")
                          .Append(PrettyPrint(prop.Value, indent, depth + 1));
                        if (idx < count - 1) sb.Append(',');
                        sb.Append('\n');
                        idx++;
                    }
                    return sb.Append(pad).Append('}').ToString();
                }
            case JsonValueKind.Array:
                {
                    var count = el.GetArrayLength();
                    if (count == 0) return "[]";
                    string padInner = RepeatString(indent, depth + 1);
                    string pad = RepeatString(indent, depth);
                    var sb = new StringBuilder("[\n");
                    int idx = 0;
                    foreach (var item in el.EnumerateArray())
                    {
                        sb.Append(padInner)
                          .Append(PrettyPrint(item, indent, depth + 1));
                        if (idx < count - 1) sb.Append(',');
                        sb.Append('\n');
                        idx++;
                    }
                    return sb.Append(pad).Append(']').ToString();
                }
            default:
                return el.GetRawText();
        }
    }

    private static void JsonErrorPosition(SatsaviContext ctx, Mem[] args)
    {
        if ((args[0].Flags & MemFlags.Null) != 0) { ctx.SetInt64(0); return; }
        string? text = MemStr(args[0]);
        if (text == null) { ctx.SetInt64(0); return; }
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = false });
            while (reader.Read()) { }
            ctx.SetInt64(0);
        }
        catch (JsonException ex)
        {
            ctx.SetInt64(Json5Text.TryConvert(text, out _)
                ? 0
                : ex.BytePositionInLine.HasValue ? ex.BytePositionInLine.Value + 1 : 1);
        }
    }

    private static void JsonArrayInsert(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount < 3 || ctx.ArgCount % 2 == 0) { ctx.SetNull(); return; }
        string? text = MemStr(args[0]);
        if (text == null) { ctx.SetNull(); return; }
        try
        {
            using var doc = ParseJsonInput(ref text);
            var node = JsonEditor.Parse(doc.RootElement);
            for (int i = 1; i + 1 < ctx.ArgCount; i += 2)
            {
                var path = LookupParts(ctx, in args[i], out _);
                if (path == null) continue;
                node = JsonEditor.InsertIntoArray(node, path, 0, new RawJson(MemToJsonValue(args[i + 1])));
            }
            ctx.SetJson(SerializeNode(node));
        }
        catch (JsonException)
        {
            ctx.SetError(MalformedJson);
        }
        catch (Exception exception) when (IsJsonInputError(exception))
        {
            ctx.SetNull();
        }
    }

    private static bool IsJsonInputError(Exception exception) => exception is
        JsonException or FormatException or ArgumentException or InvalidOperationException;

    private static void JsonbTvfScalarError(SatsaviContext ctx, Mem[] args)
        => ctx.SetError("json_each() and json_tree() must be used as table-valued functions in a FROM clause");
}
