using System.Globalization;
using System.Numerics;
using System.Text;

namespace SatsaviDB.Functions;

internal static class Json5Text
{
    private const int MaxDepth = 1000;

    internal static bool TryConvert(string text, out string json)
    {
        var parser = new Parser(text);
        if (parser.TryParseDocument(out json))
            return true;
        json = string.Empty;
        return false;
    }

    internal static bool TryConvert(ReadOnlySpan<byte> utf8, out byte[] json)
    {
        json = [];
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(utf8);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (!TryConvert(text, out string converted))
            return false;
        json = Encoding.UTF8.GetBytes(converted);
        return true;
    }

    private ref struct Parser
    {
        private readonly string _text;
        private readonly StringBuilder _out;
        private int _pos;

        internal Parser(string text)
        {
            _text = text;
            _out = new StringBuilder(text.Length);
            _pos = 0;
        }

        internal bool TryParseDocument(out string json)
        {
            json = string.Empty;
            if (!SkipSpace() || !TryValue(0) || !SkipSpace() || _pos != _text.Length)
                return false;
            json = _out.ToString();
            return true;
        }

        private bool SkipSpace()
        {
            while (_pos < _text.Length)
            {
                char c = _text[_pos];
                if (IsSpace(c))
                {
                    _pos++;
                    continue;
                }

                if (c != '/' || _pos + 1 >= _text.Length)
                    return true;
                if (_text[_pos + 1] == '/')
                {
                    _pos += 2;
                    while (_pos < _text.Length && !IsLineTerminator(_text[_pos]))
                        _pos++;
                    continue;
                }

                if (_text[_pos + 1] != '*')
                    return true;
                int end = _text.IndexOf("*/", _pos + 2, StringComparison.Ordinal);
                if (end < 0)
                    return false;
                _pos = end + 2;
            }

            return true;
        }

        private static bool IsSpace(char c)
            => c is ' ' or '\t' or '\n' or '\r' or '\v' or '\f' or '\u00a0' or '\u2028' or '\u2029' or '\ufeff' ||
               (c > 0x7f && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator);

        private static bool IsLineTerminator(char c) => c is '\n' or '\r' or '\u2028' or '\u2029';

        private bool TryValue(int depth)
        {
            if (depth > MaxDepth || _pos >= _text.Length)
                return false;
            char c = _text[_pos];
            switch (c)
            {
                case '{':
                    return TryObject(depth);
                case '[':
                    return TryArray(depth);
                case '"':
                case '\'':
                    return TryString();
                case 't':
                    return TryWord("true", "true");
                case 'f':
                    return TryWord("false", "false");
                case 'n':
                    return TryWord("null", "null");
                case 'N':
                    return TryWord("NaN", "null");
                case 'I':
                    return TryWord("Infinity", "9e999");
                default:
                    return TryNumber();
            }
        }

        private bool TryWord(string word, string output)
        {
            if (string.CompareOrdinal(_text, _pos, word, 0, word.Length) != 0)
                return false;
            int end = _pos + word.Length;
            if (end < _text.Length && IsIdentifierPart(_text[end]))
                return false;
            _pos = end;
            _out.Append(output);
            return true;
        }

        private bool TryObject(int depth)
        {
            _pos++;
            _out.Append('{');
            bool first = true;
            while (true)
            {
                if (!SkipSpace() || _pos >= _text.Length)
                    return false;
                if (_text[_pos] == '}')
                {
                    _pos++;
                    _out.Append('}');
                    return true;
                }

                if (!first)
                    _out.Append(',');
                if (!TryKey() || !SkipSpace() || _pos >= _text.Length || _text[_pos] != ':')
                    return false;
                _pos++;
                _out.Append(':');
                if (!SkipSpace() || !TryValue(depth + 1) || !SkipSpace() || _pos >= _text.Length)
                    return false;
                first = false;
                if (_text[_pos] == ',')
                {
                    _pos++;
                    continue;
                }

                if (_text[_pos] != '}')
                    return false;
            }
        }

        private bool TryKey()
        {
            char c = _text[_pos];
            if (c is '"' or '\'')
                return TryString();
            if (!IsIdentifierStart(c))
                return false;
            int start = _pos;
            while (_pos < _text.Length && IsIdentifierPart(_text[_pos]))
                _pos++;
            _out.Append('"').Append(_text, start, _pos - start).Append('"');
            return true;
        }

        private static bool IsIdentifierStart(char c) => c is '_' or '$' || char.IsAsciiLetter(c) || c > 0x7f;

        private static bool IsIdentifierPart(char c) => IsIdentifierStart(c) || char.IsAsciiDigit(c);

        private bool TryArray(int depth)
        {
            _pos++;
            _out.Append('[');
            bool first = true;
            while (true)
            {
                if (!SkipSpace() || _pos >= _text.Length)
                    return false;
                if (_text[_pos] == ']')
                {
                    _pos++;
                    _out.Append(']');
                    return true;
                }

                if (!first)
                    _out.Append(',');
                if (!TryValue(depth + 1) || !SkipSpace() || _pos >= _text.Length)
                    return false;
                first = false;
                if (_text[_pos] == ',')
                {
                    _pos++;
                    continue;
                }

                if (_text[_pos] != ']')
                    return false;
            }
        }

        private bool TryString()
        {
            char quote = _text[_pos++];
            _out.Append('"');
            while (_pos < _text.Length)
            {
                char c = _text[_pos++];
                if (c == quote)
                {
                    _out.Append('"');
                    return true;
                }

                if (c == '"')
                {
                    _out.Append("\\\"");
                    continue;
                }

                if (c != '\\')
                {
                    if (c < 0x20)
                        AppendUnicodeEscape(c);
                    else
                        _out.Append(c);
                    continue;
                }

                if (_pos >= _text.Length || !TryEscape())
                    return false;
            }

            return false;
        }

        private bool TryEscape()
        {
            char e = _text[_pos++];
            switch (e)
            {
                case '"': _out.Append("\\\""); return true;
                case '\\': _out.Append("\\\\"); return true;
                case '/': _out.Append("\\/"); return true;
                case 'b': _out.Append("\\b"); return true;
                case 'f': _out.Append("\\f"); return true;
                case 'n': _out.Append("\\n"); return true;
                case 'r': _out.Append("\\r"); return true;
                case 't': _out.Append("\\t"); return true;
                case '\'': _out.Append('\''); return true;
                case 'v': _out.Append("\\u0009"); return true;
                case '0':
                    if (_pos < _text.Length && char.IsAsciiDigit(_text[_pos]))
                        return false;
                    _out.Append("\\u0000");
                    return true;
                case 'x':
                    if (!TryHex(2, out int byteValue))
                        return false;
                    AppendUnicodeEscape((char)byteValue);
                    return true;
                case 'u':
                    if (!TryHex(4, out _))
                        return false;
                    _out.Append("\\u").Append(_text, _pos - 4, 4);
                    return true;
                case '\r':
                    if (_pos < _text.Length && _text[_pos] == '\n')
                        _pos++;
                    return true;
                case '\n':
                case '\u2028':
                case '\u2029':
                    return true;
                default:
                    return false;
            }
        }

        private bool TryHex(int digits, out int value)
        {
            value = 0;
            if (_pos + digits > _text.Length)
                return false;
            for (int i = 0; i < digits; i++)
            {
                int digit = HexValue(_text[_pos + i]);
                if (digit < 0)
                    return false;
                value = value * 16 + digit;
            }

            _pos += digits;
            return true;
        }

        private static int HexValue(char c)
            => c is >= '0' and <= '9' ? c - '0'
             : c is >= 'a' and <= 'f' ? c - 'a' + 10
             : c is >= 'A' and <= 'F' ? c - 'A' + 10
             : -1;

        private void AppendUnicodeEscape(char c)
            => _out.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));

        private bool TryNumber()
        {
            int start = _pos;
            bool negative = false;
            if (_text[_pos] is '+' or '-')
            {
                negative = _text[_pos] == '-';
                _pos++;
            }

            if (_pos >= _text.Length)
                return false;
            if (_text[_pos] == 'I')
            {
                int mark = _out.Length;
                if (!TryWord("Infinity", "9e999"))
                    return false;
                if (negative)
                    _out.Insert(mark, '-');
                return true;
            }

            if (_text[_pos] == '0' && _pos + 1 < _text.Length && _text[_pos + 1] is 'x' or 'X')
                return TryHexNumber(negative);

            if (negative)
                _out.Append('-');
            int intStart = _pos;
            while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos]))
                _pos++;
            int intDigits = _pos - intStart;
            if (intDigits > 1 && _text[intStart] == '0')
                return false;
            if (intDigits == 0)
                _out.Append('0');
            else
                _out.Append(_text, intStart, intDigits);

            if (_pos < _text.Length && _text[_pos] == '.')
            {
                _pos++;
                int fracStart = _pos;
                while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos]))
                    _pos++;
                int fracDigits = _pos - fracStart;
                if (intDigits == 0 && fracDigits == 0)
                    return false;
                _out.Append('.');
                if (fracDigits == 0)
                    _out.Append('0');
                else
                    _out.Append(_text, fracStart, fracDigits);
            }
            else if (intDigits == 0)
            {
                return false;
            }

            if (_pos < _text.Length && _text[_pos] is 'e' or 'E')
            {
                _out.Append(_text[_pos++]);
                if (_pos < _text.Length && _text[_pos] is '+' or '-')
                    _out.Append(_text[_pos++]);
                int expStart = _pos;
                while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos]))
                    _pos++;
                if (_pos == expStart)
                    return false;
                _out.Append(_text, expStart, _pos - expStart);
            }

            return _pos > start && (_pos >= _text.Length || !IsIdentifierPart(_text[_pos]));
        }

        private bool TryHexNumber(bool negative)
        {
            _pos += 2;
            int digitsStart = _pos;
            BigInteger value = BigInteger.Zero;
            while (_pos < _text.Length && HexValue(_text[_pos]) >= 0)
            {
                value = value * 16 + HexValue(_text[_pos]);
                _pos++;
            }

            if (_pos == digitsStart || (_pos < _text.Length && IsIdentifierPart(_text[_pos])))
                return false;
            if (negative)
                _out.Append('-');
            _out.Append(value.ToString(CultureInfo.InvariantCulture));
            return true;
        }
    }
}
