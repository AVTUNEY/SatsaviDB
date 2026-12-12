using Xunit;

namespace SatsaviDB.Tests;

public class DateTimeFunctionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public DateTimeFunctionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact] public void DateNow() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT length(date('now')) > 0"));
    [Fact] public void TimeNow() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT length(time('now')) > 0"));
    [Fact] public void DatetimeNow() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT length(datetime('now')) > 0"));
    [Fact] public void StrftimeYear() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT length(strftime('%Y', 'now')) = 4"));
    [Fact] public void Julianday() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT julianday('2000-01-01') > 2400000"));
    [Fact] public void Unixepoch() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT unixepoch('1970-01-01') = 0"));

    [Fact] public void Date_Literal() => Assert.Equal("2024-03-15", DbHelper.Scalar(_conn, "SELECT date('2024-03-15')"));
    [Fact] public void Time_Literal() => Assert.Equal("14:30:00", DbHelper.Scalar(_conn, "SELECT time('2024-03-15 14:30:00')"));
    [Fact] public void Datetime_Literal() => Assert.Equal("2024-03-15 14:30:00", DbHelper.Scalar(_conn, "SELECT datetime('2024-03-15 14:30:00')"));
    [Fact] public void Date_PlusOneDay() => Assert.Equal("2024-03-16", DbHelper.Scalar(_conn, "SELECT date('2024-03-15', '+1 day')"));
    [Fact] public void Date_MinusOneMonth() => Assert.Equal("2024-02-15", DbHelper.Scalar(_conn, "SELECT date('2024-03-15', '-1 month')"));
    [Fact] public void Date_StartOfMonth() => Assert.Equal("2024-03-01", DbHelper.Scalar(_conn, "SELECT date('2024-03-15', 'start of month')"));
    [Fact] public void Date_StartOfYear() => Assert.Equal("2024-01-01", DbHelper.Scalar(_conn, "SELECT date('2024-03-15', 'start of year')"));
    [Fact] public void Unixepoch_Known() => Assert.Equal("1710473400", DbHelper.Scalar(_conn, "SELECT unixepoch('2024-03-15 03:30:00')"));
    [Fact] public void Julianday_Epoch() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT abs(julianday('1970-01-01') - 2440587.5) < 0.001"));
    [Fact] public void Strftime_YMD() => Assert.Equal("2024/03/15", DbHelper.Scalar(_conn, "SELECT strftime('%Y/%m/%d', '2024-03-15')"));
    [Fact] public void Strftime_HMS() => Assert.Equal("14:30:00", DbHelper.Scalar(_conn, "SELECT strftime('%H:%M:%S', '2024-03-15 14:30:00')"));
    [Fact] public void Strftime_UnixSecs() => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT strftime('%s', '1970-01-01')"));
    [Fact] public void Timediff_Positive() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT timediff('2024-03-15', '2024-03-10') IS NOT NULL"));
    [Fact] public void Date_NullInput() => Assert.Null(DbHelper.Scalar(_conn, "SELECT date(NULL)"));
    [Fact] public void CurrentDate_Format() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT length(current_date) = 10"));
    [Fact] public void CurrentTime_Format() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT length(current_time) = 8"));
    [Fact] public void CurrentTimestamp_Format() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT length(current_timestamp) = 19"));
}

public class MathFunctionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public MathFunctionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact] public void Ceil() => Assert.Equal("2.0", DbHelper.Scalar(_conn, "SELECT ceil(1.2)"));
    [Fact] public void Floor() => Assert.Equal("1.0", DbHelper.Scalar(_conn, "SELECT floor(1.9)"));
    [Fact] public void Sqrt() => Assert.Equal("3.0", DbHelper.Scalar(_conn, "SELECT sqrt(9)"));
    [Fact] public void Pow() => Assert.Equal("1024.0", DbHelper.Scalar(_conn, "SELECT pow(2,10)"));
    [Fact] public void AbsNeg() => Assert.Equal("5", DbHelper.Scalar(_conn, "SELECT abs(-5)"));
    [Fact] public void Round2() => Assert.Equal("3.46", DbHelper.Scalar(_conn, "SELECT round(3.456,2)"));
    [Fact] public void Pi() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT pi() > 3.14"));
    [Fact] public void Log10() => Assert.Equal("2.0", DbHelper.Scalar(_conn, "SELECT log10(100)"));
    [Fact] public void Log2() => Assert.Equal("3.0", DbHelper.Scalar(_conn, "SELECT log2(8)"));
    [Fact] public void Exp0() => Assert.Equal("1.0", DbHelper.Scalar(_conn, "SELECT exp(0)"));
    [Fact] public void Sin0() => Assert.Equal("0.0", DbHelper.Scalar(_conn, "SELECT sin(0)"));
    [Fact] public void Cos0() => Assert.Equal("1.0", DbHelper.Scalar(_conn, "SELECT cos(0)"));
    [Fact] public void Mod() => Assert.Equal("1.0", DbHelper.Scalar(_conn, "SELECT mod(10,3)"));
    [Fact] public void Sinh0() => Assert.Equal("0.0", DbHelper.Scalar(_conn, "SELECT sinh(0)"));
    [Fact] public void Cosh0() => Assert.Equal("1.0", DbHelper.Scalar(_conn, "SELECT cosh(0)"));
    [Fact] public void Tanh0() => Assert.Equal("0.0", DbHelper.Scalar(_conn, "SELECT tanh(0)"));
    [Fact] public void Asinh0() => Assert.Equal("0.0", DbHelper.Scalar(_conn, "SELECT asinh(0)"));
    [Fact] public void Acosh1() => Assert.Equal("0.0", DbHelper.Scalar(_conn, "SELECT acosh(1)"));
    [Fact] public void Atanh0() => Assert.Equal("0.0", DbHelper.Scalar(_conn, "SELECT atanh(0)"));
    [Fact] public void Sinh_NonZero() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT abs(sinh(1) - 1.1752) < 0.001"));
    [Fact] public void Cosh_NonZero() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT abs(cosh(1) - 1.5430) < 0.001"));
    [Fact] public void Tanh_NonZero() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT abs(tanh(1) - 0.7616) < 0.001"));
    [Fact] public void Sinh_Null() => Assert.Null(DbHelper.Scalar(_conn, "SELECT sinh(NULL)"));
    [Fact] public void Cosh_Null() => Assert.Null(DbHelper.Scalar(_conn, "SELECT cosh(NULL)"));
    [Fact] public void Tanh_Null() => Assert.Null(DbHelper.Scalar(_conn, "SELECT tanh(NULL)"));
    [Fact] public void Unistr_Ascii() => Assert.Equal("hello", DbHelper.Scalar(_conn, "SELECT unistr('hello')"));
    [Fact] public void Unistr_EscapeU() => Assert.Equal("A", DbHelper.Scalar(_conn, "SELECT unistr('\\u0041')"));
    [Fact] public void Unistr_EscapeBackslash() => Assert.Equal("a\\b", DbHelper.Scalar(_conn, "SELECT unistr('a\\\\b')"));
    [Fact] public void Unistr_Null() => Assert.Null(DbHelper.Scalar(_conn, "SELECT unistr(NULL)"));
    [Fact] public void Unistr_Mixed() => Assert.Equal("A!", DbHelper.Scalar(_conn, "SELECT unistr('\\u0041!')"));
    [Fact] public void Subtype_Integer() => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT subtype(42)"));
    [Fact] public void Subtype_Text() => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT subtype('hello')"));
    [Fact] public void SqliteOffset_ReturnsNull() => Assert.Null(DbHelper.Scalar(_conn, "SELECT sqlite_offset(42)"));
    [Fact] public void If_TrueBranch() => Assert.Equal("yes", DbHelper.Scalar(_conn, "SELECT if(1,'yes','no')"));
    [Fact] public void If_FalseBranch() => Assert.Equal("no", DbHelper.Scalar(_conn, "SELECT if(0,'yes','no')"));
    [Fact] public void If_NullCondition() => Assert.Equal("no", DbHelper.Scalar(_conn, "SELECT if(NULL,'yes','no')"));
}

public class StringFunctionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public StringFunctionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact] public void Lpad() => Assert.Equal("000hi", DbHelper.Scalar(_conn, "SELECT lpad('hi',5,'0')"));
    [Fact] public void Rpad() => Assert.Equal("hi000", DbHelper.Scalar(_conn, "SELECT rpad('hi',5,'0')"));
    [Fact] public void Repeat() => Assert.Equal("ababab", DbHelper.Scalar(_conn, "SELECT repeat('ab',3)"));
    [Fact] public void Reverse() => Assert.Equal("olleh", DbHelper.Scalar(_conn, "SELECT reverse('hello')"));
    [Fact] public void Reverse_PreservesCombiningCharacterTextElements() => Assert.Equal("B🙂A\u0301", DbHelper.Scalar(_conn, "SELECT reverse('A\u0301🙂B')"));
    [Fact] public void Reverse_PreservesEmojiGraphemeClusters() => Assert.Equal("B👨‍👩‍👧‍👦A", DbHelper.Scalar(_conn, "SELECT reverse('A👨‍👩‍👧‍👦B')"));
    [Fact] public void Space() => Assert.Equal("5", DbHelper.Scalar(_conn, "SELECT length(space(5))"));
    [Fact] public void Charindex() => Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT charindex('llo','hello')"));
    [Fact] public void Startswith() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT startswith('hello','he')"));
    [Fact] public void Endswith() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT endswith('hello','lo')"));
    [Fact] public void UpperLower_Ascii() => Assert.Equal("ABC|xyz", DbHelper.Scalar(_conn, "SELECT upper('aBc') || '|' || lower('XyZ')"));
    [Fact] public void UpperLower_FoldOnlyAscii() => Assert.Equal("éCOLE|École", DbHelper.Scalar(_conn, "SELECT upper('école') || '|' || lower('ÉCOLE')"));
    [Fact] public void Substr_Ascii() => Assert.Equal("cde", DbHelper.Scalar(_conn, "SELECT substr('abcdef', 3, 3)"));
    [Fact] public void Substr_UnicodeFallsBackWithoutChangingCharacters() => Assert.Equal("🙂b", DbHelper.Scalar(_conn, "SELECT substr('a🙂b', 2, 3)"));
    [Fact] public void Replace_Ascii() => Assert.Equal("n-17", DbHelper.Scalar(_conn, "SELECT replace('name-17', 'name', 'n')"));
    [Fact] public void Replace_Unicode() => Assert.Equal("café🙂", DbHelper.Scalar(_conn, "SELECT replace('café!', '!', '🙂')"));
    [Fact] public void Replace_NullSearchReturnsNull() => Assert.Null(DbHelper.Scalar(_conn, "SELECT replace('abc', NULL, 'x')"));
}

public class JsonFunctionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public JsonFunctionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact] public void JsonValid() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT json_valid('{\"a\":1}')"));
    [Fact] public void JsonExtract() => Assert.Equal("42", DbHelper.Scalar(_conn, "SELECT json_extract('{\"a\":42}','$.a')"));
    [Fact] public void JsonTypeObject() => Assert.Equal("object", DbHelper.Scalar(_conn, "SELECT json_type('{\"a\":1}')"));
    [Fact] public void JsonTypeInteger() => Assert.Equal("integer", DbHelper.Scalar(_conn, "SELECT json_type('[1,2,3]','$[0]')"));
    [Fact] public void JsonArrayLength() => Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT json_array_length('[1,2,3]')"));
    [Fact] public void JsonObject() => Assert.Equal("7", DbHelper.Scalar(_conn, "SELECT json_extract(json_object('k',7),'$.k')"));
    [Fact] public void JsonArray() => Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT json_array_length(json_array(1,2,3))"));
    [Fact] public void JsonKeys() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT json_keys('{\"x\":1,\"y\":2}') IS NOT NULL"));

    [Fact]
    public void JsonPretty_Object()
    {
        var r = DbHelper.Scalar(_conn, "SELECT json_pretty('{\"a\":1,\"b\":2}')");
        Assert.NotNull(r);
        Assert.Contains("\n", r);
        Assert.Contains("\"a\"", r);
    }

    [Fact]
    public void JsonPretty_CustomIndent()
    {
        var r = DbHelper.Scalar(_conn, "SELECT json_pretty('[1,2]', '  ')");
        Assert.NotNull(r);
        Assert.Contains("  1", r);
    }

    [Fact]
    public void JsonPretty_Null_ReturnsNull()
        => Assert.Null(DbHelper.Scalar(_conn, "SELECT json_pretty(NULL)"));

    [Fact]
    public void JsonErrorPosition_ValidJson_ReturnsZero()
        => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT json_error_position('{\"a\":1}')"));

    [Fact]
    public void JsonErrorPosition_InvalidJson_ReturnsPosition()
    {
        var r = DbHelper.Scalar(_conn, "SELECT json_error_position('{bad}')");
        Assert.NotNull(r);
        Assert.NotEqual("0", r);
    }

    [Fact]
    public void JsonErrorPosition_Null_ReturnsZero()
        => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT json_error_position(NULL)"));


    [Fact]
    public void JsonArrayInsert_BeforeFirst()
    {
        var r = DbHelper.Scalar(_conn, "SELECT json_array_insert('[1,2,3]','$[0]',99)");
        Assert.Equal("[99,1,2,3]", r);
    }

    [Fact]
    public void JsonArrayInsert_Middle()
    {
        var r = DbHelper.Scalar(_conn, "SELECT json_array_insert('[1,2,3]','$[1]',99)");
        Assert.Equal("[1,99,2,3]", r);
    }

    [Fact]
    public void JsonArrayInsert_BeyondEnd_AppendsAtEnd()
    {
        var r = DbHelper.Scalar(_conn, "SELECT json_array_insert('[1,2,3]','$[99]',99)");
        Assert.Equal("[1,2,3,99]", r);
    }


    [Fact]
    public void ArrowOp_ExtractsString_ReturnsJsonQuoted()
    {
        var r = DbHelper.Scalar(_conn, "SELECT '{\"name\":\"Alice\"}' -> '$.name'");
        Assert.Equal("\"Alice\"", r);
    }

    [Fact]
    public void ArrowOp_ExtractsInteger_ReturnsInteger()
    {
        var r = DbHelper.Scalar(_conn, "SELECT '{\"x\":42}' -> '$.x'");
        Assert.Equal("42", r);
    }

    [Fact]
    public void ArrowArrowOp_ExtractsString_ReturnsSqlValue()
    {
        var r = DbHelper.Scalar(_conn, "SELECT '{\"name\":\"Alice\"}' ->> '$.name'");
        Assert.Equal("Alice", r);
    }

    [Fact]
    public void ArrowArrowOp_ExtractsInteger_ReturnsInteger()
    {
        var r = DbHelper.Scalar(_conn, "SELECT '{\"x\":42}' ->> '$.x'");
        Assert.Equal("42", r);
    }

    [Fact]
    public void Jsonb_SameAsJson()
        => Assert.Equal(
            DbHelper.Scalar(_conn, "SELECT json('{\"a\":1}')"),
            DbHelper.Scalar(_conn, "SELECT jsonb('{\"a\":1}')"));

    [Fact]
    public void JsonbArray_SameAsJsonArray()
        => Assert.Equal(
            DbHelper.Scalar(_conn, "SELECT json_array(1,2,3)"),
            DbHelper.Scalar(_conn, "SELECT jsonb_array(1,2,3)"));

    [Fact]
    public void JsonbObject_SameAsJsonObject()
        => Assert.Equal(
            DbHelper.Scalar(_conn, "SELECT json_object('k',99)"),
            DbHelper.Scalar(_conn, "SELECT jsonb_object('k',99)"));

    [Fact]
    public void JsonbExtract_SameAsJsonExtract()
        => Assert.Equal(
            DbHelper.Scalar(_conn, "SELECT json_extract('{\"a\":5}','$.a')"),
            DbHelper.Scalar(_conn, "SELECT jsonb_extract('{\"a\":5}','$.a')"));

    [Fact]
    public void JsonbRemove_SameAsJsonRemove()
        => Assert.Equal(
            DbHelper.Scalar(_conn, "SELECT json_remove('{\"a\":1,\"b\":2}','$.a')"),
            DbHelper.Scalar(_conn, "SELECT jsonb_remove('{\"a\":1,\"b\":2}','$.a')"));

    [Fact]
    public void JsonbSet_SameAsJsonSet()
        => Assert.Equal(
            DbHelper.Scalar(_conn, "SELECT json_set('{\"a\":1}','$.a',99)"),
            DbHelper.Scalar(_conn, "SELECT jsonb_set('{\"a\":1}','$.a',99)"));

    [Fact]
    public void JsonbPatch_SameAsJsonPatch()
        => Assert.Equal(
            DbHelper.Scalar(_conn, "SELECT json_patch('{\"a\":1}','{\"b\":2}')"),
            DbHelper.Scalar(_conn, "SELECT jsonb_patch('{\"a\":1}','{\"b\":2}')"));

    [Fact]
    public void JsonSetAndRemove_DeepPathsPreserveNestedBehavior()
    {
        Assert.Equal("7", DbHelper.Scalar(_conn,
            "SELECT json_extract(json_set('{}','$.a.b.c.d.e',7),'$.a.b.c.d.e')"));
        Assert.Equal("2", DbHelper.Scalar(_conn,
            "SELECT json_extract(json_remove('{\"a\":{\"b\":{\"drop\":1,\"keep\":2}}}'," +
            "'$.a.b.drop'),'$.a.b.keep')"));
        Assert.Null(DbHelper.Scalar(_conn,
            "SELECT json_extract(json_remove('{\"a\":{\"b\":{\"drop\":1}}}'," +
            "'$.a.b.drop'),'$.a.b.drop')"));
    }

    [Fact]
    public void JsonPatch_LargeArrayPreservesEveryElement()
    {
        string array = "[" + string.Join(',', Enumerable.Range(0, 64)) + "]";

        Assert.Equal("64", DbHelper.Scalar(_conn,
            $"SELECT json_array_length(json_patch('[]','{array}'))"));
        Assert.Equal("63", DbHelper.Scalar(_conn,
            $"SELECT json_extract(json_patch('[]','{array}'),'$[63]')"));
    }

    [Fact]
    public void JsonArrayInsert_DeepPathPreservesNestedBehavior()
        => Assert.Equal("9", DbHelper.Scalar(_conn,
            "SELECT json_extract(json_array_insert(" +
            "'{\"a\":{\"b\":{\"items\":[1,2]}}}', '$.a.b.items[1]', 9)," +
            "'$.a.b.items[1]')"));

    [Fact]
    public void JsonValid_TwoArgs()
    {
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT json_valid('{\"a\":1}', 1)"));
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Scalar(_conn, "SELECT json_valid('{\"a\":1}', 0)"));
        Assert.Equal("FLAGS parameter to json_valid() must be between 1 and 15", error.Message);
    }
}

public class Base64FunctionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public Base64FunctionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Base64_EncodesText()
    {
        var r = DbHelper.Scalar(_conn, "SELECT base64('hello')");
        Assert.Equal(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("hello")), r);
    }

    [Fact]
    public void Base64_RoundTrip()
    {
        var encoded = DbHelper.Scalar(_conn, "SELECT base64('world')");
        Assert.NotNull(encoded);
        Assert.Equal("world", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded!)));
    }

    [Fact]
    public void Unbase64_DecodesBase64()
    {
        var b64 = Convert.ToBase64String(new byte[] { 1, 2, 3 });
        var r = DbHelper.Scalar(_conn, $"SELECT typeof(unbase64('{b64}'))");
        Assert.Equal("blob", r);
    }

    [Fact]
    public void Unbase64_NullOnInvalidInput()
    {
        var r = DbHelper.Scalar(_conn, "SELECT unbase64('!!!invalid!!!')");
        Assert.Null(r);
    }

    [Fact]
    public void Base64_NullInput_ReturnsNull()
    {
        var r = DbHelper.Scalar(_conn, "SELECT base64(NULL)");
        Assert.Null(r);
    }
}

public class NewGapFunctionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public NewGapFunctionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact] public void Jsonb_Valid_Returns1() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT jsonb_valid('[1,2]')"));
    [Fact] public void Jsonb_Quote_WrapsInQuotes() => Assert.Equal("\"hello\"", DbHelper.Scalar(_conn, "SELECT jsonb_quote('hello')"));
    [Fact] public void Jsonb_Type_ReturnsArray() => Assert.Equal("array", DbHelper.Scalar(_conn, "SELECT jsonb_type('[1]')"));
    [Fact] public void Jsonb_Keys_ReturnsKeys() => Assert.Equal("[\"a\",\"b\"]", DbHelper.Scalar(_conn, "SELECT jsonb_keys('{\"a\":1,\"b\":2}')"));
    [Fact] public void Jsonb_ArrayLength() => Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT jsonb_array_length('[1,2,3]')"));
    [Fact] public void Jsonb_ArrayInsert() => Assert.Equal("[1,99,2]", DbHelper.Scalar(_conn, "SELECT jsonb_array_insert('[1,2]','$[1]',99)"));
    [Fact] public void Jsonb_ErrorPosition_ValidJson() => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT jsonb_error_position('{\"a\":1}')"));
    [Fact] public void Jsonb_Pretty_Formats() { var r = DbHelper.Scalar(_conn, "SELECT jsonb_pretty('{\"a\":1}')"); Assert.NotNull(r); Assert.Contains("\n", r!); }
    [Fact] public void Json_Parse_ValidatesJson() => Assert.Equal("[1,2,3]", DbHelper.Scalar(_conn, "SELECT json_parse('[1,2,3]')"));
    [Fact] public void Json_Parse_InvalidFailsWithMalformedJson() => Assert.Equal("malformed JSON", Assert.Throws<SatsaviException>(() => DbHelper.Scalar(_conn, "SELECT json_parse('not-json')")).Message);

    [Fact] public void SqliteVersion_ReturnsString() { var r = DbHelper.Scalar(_conn, "SELECT sqlite_version()"); Assert.NotNull(r); }
    [Fact] public void SqliteSourceId_ReturnsString() { var r = DbHelper.Scalar(_conn, "SELECT sqlite_source_id()"); Assert.NotNull(r); }
    [Fact] public void SqliteLog_IsNoOp() => Assert.Null(DbHelper.Scalar(_conn, "SELECT sqlite_log(0, 'test')"));

    [Fact] public void UnistrQuote_AsciiUnchanged() => Assert.Equal("'hello'", DbHelper.Scalar(_conn, "SELECT unistr_quote('hello')"));
    [Fact] public void UnistrQuote_KeepsNonAscii() => Assert.Equal("'caf\u00e9'", DbHelper.Scalar(_conn, "SELECT unistr_quote('caf\u00e9')"));
    [Fact] public void UnistrQuote_EscapesControlCharacters() => Assert.Equal("unistr('a\\u000ab')", DbHelper.Scalar(_conn, "SELECT unistr_quote('a' || char(10) || 'b')"));
    [Fact] public void UnistrQuote_NullReturnsNULL() => Assert.Equal("NULL", DbHelper.Scalar(_conn, "SELECT unistr_quote(NULL)"));
    [Fact] public void UnistrQuote_SingleQuoteEscaped() => Assert.Equal("'it''s'", DbHelper.Scalar(_conn, "SELECT unistr_quote('it''s')"));

    [Fact] public void Highlight_ReturnsNullWithoutContext() { var r = DbHelper.Scalar(_conn, "SELECT highlight('x', 0, '<b>', '</b>')"); Assert.Null(r); }
    [Fact] public void Snippet_ReturnsNullWithoutContext() { var r = DbHelper.Scalar(_conn, "SELECT snippet('x', 0, '<b>', '</b>', '...', 10)"); Assert.Null(r); }
    [Fact] public void Bm25_ReturnsNumber() { var r = DbHelper.Scalar(_conn, "SELECT bm25('x')"); Assert.NotNull(r); Assert.StartsWith("0", r!); }

    [Fact]
    public void Median_OddCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE IF NOT EXISTS mtest(v REAL)");
        DbHelper.Exec(_conn, "DELETE FROM mtest");
        DbHelper.Exec(_conn, "INSERT INTO mtest VALUES(1),(3),(5)");
        Assert.Equal("3.0", DbHelper.Scalar(_conn, "SELECT median(v) FROM mtest"));
    }

    [Fact]
    public void Median_EvenCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE IF NOT EXISTS mtest2(v REAL)");
        DbHelper.Exec(_conn, "DELETE FROM mtest2");
        DbHelper.Exec(_conn, "INSERT INTO mtest2 VALUES(1),(2),(3),(4)");
        var r = DbHelper.Scalar(_conn, "SELECT median(v) FROM mtest2");
        Assert.Equal("2.5", r);
    }

    [Fact]
    public void Median_NullsIgnored()
    {
        DbHelper.Exec(_conn, "CREATE TABLE IF NOT EXISTS mtest3(v REAL)");
        DbHelper.Exec(_conn, "DELETE FROM mtest3");
        DbHelper.Exec(_conn, "INSERT INTO mtest3 VALUES(1),(NULL),(3)");
        Assert.Equal("2.0", DbHelper.Scalar(_conn, "SELECT median(v) FROM mtest3"));
    }

    [Fact]
    public void Percentile_50th()
    {
        DbHelper.Exec(_conn, "CREATE TABLE IF NOT EXISTS ptest(v REAL)");
        DbHelper.Exec(_conn, "DELETE FROM ptest");
        DbHelper.Exec(_conn, "INSERT INTO ptest VALUES(1),(2),(3),(4),(5)");
        var r = DbHelper.Scalar(_conn, "SELECT percentile(v, 50) FROM ptest");
        Assert.Equal("3.0", r);
    }

    [Fact]
    public void Percentile_100th()
    {
        DbHelper.Exec(_conn, "CREATE TABLE IF NOT EXISTS ptest2(v REAL)");
        DbHelper.Exec(_conn, "DELETE FROM ptest2");
        DbHelper.Exec(_conn, "INSERT INTO ptest2 VALUES(10),(20),(30)");
        Assert.Equal("30.0", DbHelper.Scalar(_conn, "SELECT percentile(v, 100) FROM ptest2"));
    }

    [Fact]
    public void PercentileCont_Half()
    {
        DbHelper.Exec(_conn, "CREATE TABLE IF NOT EXISTS pctest(v REAL)");
        DbHelper.Exec(_conn, "DELETE FROM pctest");
        DbHelper.Exec(_conn, "INSERT INTO pctest VALUES(0),(100)");
        var r = DbHelper.Scalar(_conn, "SELECT percentile_cont(v, 0.5) FROM pctest");
        Assert.Equal("50.0", r);
    }

    [Fact]
    public void PercentileDisc_Half()
    {
        DbHelper.Exec(_conn, "CREATE TABLE IF NOT EXISTS pdtest(v INTEGER)");
        DbHelper.Exec(_conn, "DELETE FROM pdtest");
        DbHelper.Exec(_conn, "INSERT INTO pdtest VALUES(1),(2),(3),(4)");
        var r = DbHelper.Scalar(_conn, "SELECT percentile_disc(v, 0.5) FROM pdtest");
        Assert.Equal("2.0", r);
    }
}
