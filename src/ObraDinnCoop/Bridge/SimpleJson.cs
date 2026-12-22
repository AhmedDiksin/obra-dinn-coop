using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ObraDinnCoop.Bridge
{
    /// <summary>
    /// Minimal zero-dependency JSON parser and serializer targeting .NET 3.5.
    /// </summary>
    public static class SimpleJson
    {
        public static object Parse(string json)
        {
            if (json == null)
            {
                return null;
            }
            Parser p = new Parser(json);
            return p.ParseValue();
        }

        public static string Serialize(object obj)
        {
            StringBuilder sb = new StringBuilder();
            WriteValue(sb, obj);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object val)
        {
            if (val == null)
            {
                sb.Append("null");
                return;
            }

            if (val is string)
            {
                WriteString(sb, (string)val);
                return;
            }

            if (val is bool)
            {
                sb.Append(((bool)val) ? "true" : "false");
                return;
            }

            if (val is int || val is long || val is short || val is byte || val is sbyte || val is uint || val is ushort || val is ulong)
            {
                sb.Append(Convert.ToString(val, CultureInfo.InvariantCulture));
                return;
            }

            if (val is float)
            {
                float f = (float)val;
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    sb.Append("null");
                }
                else
                {
                    sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                }
                return;
            }

            if (val is double)
            {
                double d = (double)val;
                if (double.IsNaN(d) || double.IsInfinity(d))
                {
                    sb.Append("null");
                }
                else
                {
                    sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                }
                return;
            }

            IDictionary dict = val as IDictionary;
            if (dict != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (DictionaryEntry entry in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, entry.Key == null ? string.Empty : entry.Key.ToString());
                    sb.Append(':');
                    WriteValue(sb, entry.Value);
                }
                sb.Append('}');
                return;
            }

            IEnumerable enumerable = val as IEnumerable;
            if (enumerable != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (object item in enumerable)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteValue(sb, item);
                }
                sb.Append(']');
                return;
            }

            WriteString(sb, val.ToString());
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            if (s != null)
            {
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == '"') sb.Append("\\\"");
                    else if (c == '\\') sb.Append("\\\\");
                    else if (c == '\b') sb.Append("\\b");
                    else if (c == '\f') sb.Append("\\f");
                    else if (c == '\n') sb.Append("\\n");
                    else if (c == '\r') sb.Append("\\r");
                    else if (c == '\t') sb.Append("\\t");
                    else if (c < 0x20 || char.IsControl(c))
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4"));
                    }
                    else if (char.IsSurrogate(c))
                    {
                        if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                        {
                            sb.Append(c);
                            sb.Append(s[i + 1]);
                            i++;
                        }
                        else
                        {
                            sb.Append("\\ufffd");
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
            }
            sb.Append('"');
        }

        public static string GetString(Dictionary<string, object> dict, string key, string defaultValue)
        {
            if (dict == null) return defaultValue;
            object v;
            if (!dict.TryGetValue(key, out v) || v == null) return defaultValue;
            return v.ToString();
        }

        public static int GetInt(Dictionary<string, object> dict, string key, int defaultValue)
        {
            if (dict == null) return defaultValue;
            object v;
            if (!dict.TryGetValue(key, out v) || v == null) return defaultValue;
            if (v is int) return (int)v;
            if (v is long) return (int)(long)v;
            if (v is double) return (int)(double)v;
            int parsed;
            if (int.TryParse(v.ToString(), out parsed)) return parsed;
            return defaultValue;
        }

        public static float GetFloat(Dictionary<string, object> dict, string key, float defaultValue)
        {
            if (dict == null) return defaultValue;
            object v;
            if (!dict.TryGetValue(key, out v) || v == null) return defaultValue;
            if (v is float) return (float)v;
            if (v is double) return (float)(double)v;
            if (v is long) return (float)(long)v;
            if (v is int) return (float)(int)v;
            float parsed;
            if (float.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) return parsed;
            return defaultValue;
        }

        public static bool GetBool(Dictionary<string, object> dict, string key, bool defaultValue)
        {
            if (dict == null) return defaultValue;
            object v;
            if (!dict.TryGetValue(key, out v) || v == null) return defaultValue;
            if (v is bool) return (bool)v;
            bool parsed;
            if (bool.TryParse(v.ToString(), out parsed)) return parsed;
            return defaultValue;
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _pos;

            public Parser(string s)
            {
                _s = s;
                _pos = 0;
            }

            private void SkipWhitespace()
            {
                while (_pos < _s.Length)
                {
                    char c = _s[_pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                    {
                        _pos++;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            public object ParseValue()
            {
                SkipWhitespace();
                if (_pos >= _s.Length)
                {
                    throw new FormatException("Unexpected end of JSON");
                }
                char c = _s[_pos];
                if (c == '{') return ParseObject();
                if (c == '[') return ParseArray();
                if (c == '"') return ParseString();
                if (c == 't') return ParseLiteral("true", true);
                if (c == 'f') return ParseLiteral("false", false);
                if (c == 'n') return ParseLiteral("null", null);
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                throw new FormatException("Unexpected character '" + c + "' at position " + _pos);
            }

            private object ParseLiteral(string literal, object value)
            {
                if (_pos + literal.Length > _s.Length || string.CompareOrdinal(_s, _pos, literal, 0, literal.Length) != 0)
                {
                    throw new FormatException("Expected '" + literal + "' at position " + _pos);
                }
                _pos += literal.Length;
                return value;
            }

            private Dictionary<string, object> ParseObject()
            {
                _pos++; // '{'
                Dictionary<string, object> dict = new Dictionary<string, object>();
                SkipWhitespace();
                if (_pos < _s.Length && _s[_pos] == '}')
                {
                    _pos++;
                    return dict;
                }
                while (true)
                {
                    SkipWhitespace();
                    if (_pos >= _s.Length || _s[_pos] != '"')
                    {
                        throw new FormatException("Expected string key at position " + _pos);
                    }
                    string key = ParseString();
                    SkipWhitespace();
                    if (_pos >= _s.Length || _s[_pos] != ':')
                    {
                        throw new FormatException("Expected ':' at position " + _pos);
                    }
                    _pos++;
                    object val = ParseValue();
                    dict[key] = val;
                    SkipWhitespace();
                    if (_pos >= _s.Length)
                    {
                        throw new FormatException("Unterminated JSON object");
                    }
                    char sep = _s[_pos++];
                    if (sep == '}')
                    {
                        return dict;
                    }
                    if (sep != ',')
                    {
                        throw new FormatException("Expected ',' or '}' at position " + (_pos - 1));
                    }
                }
            }

            private List<object> ParseArray()
            {
                _pos++; // '['
                List<object> list = new List<object>();
                SkipWhitespace();
                if (_pos < _s.Length && _s[_pos] == ']')
                {
                    _pos++;
                    return list;
                }
                while (true)
                {
                    list.Add(ParseValue());
                    SkipWhitespace();
                    if (_pos >= _s.Length)
                    {
                        throw new FormatException("Unterminated JSON array");
                    }
                    char sep = _s[_pos++];
                    if (sep == ']')
                    {
                        return list;
                    }
                    if (sep != ',')
                    {
                        throw new FormatException("Expected ',' or ']' at position " + (_pos - 1));
                    }
                }
            }

            private string ParseString()
            {
                _pos++; // '"'
                StringBuilder sb = new StringBuilder();
                while (_pos < _s.Length)
                {
                    char c = _s[_pos++];
                    if (c == '"')
                    {
                        return sb.ToString();
                    }
                    if (c == '\\')
                    {
                        if (_pos >= _s.Length)
                        {
                            throw new FormatException("Unterminated escape sequence");
                        }
                        char esc = _s[_pos++];
                        if (esc == '"') sb.Append('"');
                        else if (esc == '\\') sb.Append('\\');
                        else if (esc == '/') sb.Append('/');
                        else if (esc == 'b') sb.Append('\b');
                        else if (esc == 'f') sb.Append('\f');
                        else if (esc == 'n') sb.Append('\n');
                        else if (esc == 'r') sb.Append('\r');
                        else if (esc == 't') sb.Append('\t');
                        else if (esc == 'u')
                        {
                            if (_pos + 4 > _s.Length)
                            {
                                throw new FormatException("Invalid unicode escape");
                            }
                            string hex = _s.Substring(_pos, 4);
                            _pos += 4;
                            int code = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                            sb.Append((char)code);
                        }
                        else
                        {
                            throw new FormatException("Unknown escape '\\" + esc + "'");
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                throw new FormatException("Unterminated JSON string");
            }

            private object ParseNumber()
            {
                int start = _pos;
                bool isFloat = false;
                if (_s[_pos] == '-') _pos++;
                while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                if (_pos < _s.Length && _s[_pos] == '.')
                {
                    isFloat = true;
                    _pos++;
                    while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                }
                if (_pos < _s.Length && (_s[_pos] == 'e' || _s[_pos] == 'E'))
                {
                    isFloat = true;
                    _pos++;
                    if (_pos < _s.Length && (_s[_pos] == '+' || _s[_pos] == '-')) _pos++;
                    while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                }
                string num = _s.Substring(start, _pos - start);
                if (isFloat)
                {
                    return double.Parse(num, NumberStyles.Float, CultureInfo.InvariantCulture);
                }
                long lv;
                if (long.TryParse(num, NumberStyles.Integer, CultureInfo.InvariantCulture, out lv))
                {
                    if (lv >= int.MinValue && lv <= int.MaxValue)
                    {
                        return (int)lv;
                    }
                    return lv;
                }
                return double.Parse(num, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }
    }
}
