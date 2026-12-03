using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace OPCWebServer
{
    /// <summary>
    /// Ошибка разбора JSON. Содержит позицию, чтобы в логе было видно,
    /// где именно сломан config.json.
    /// </summary>
    public sealed class JsonFormatException : Exception
    {
        private readonly int _line;
        private readonly int _column;

        public JsonFormatException(string message, int line, int column)
            : base(message + " (строка " + line.ToString(CultureInfo.InvariantCulture) +
                   ", позиция " + column.ToString(CultureInfo.InvariantCulture) + ")")
        {
            _line = line;
            _column = column;
        }

        public int Line { get { return _line; } }
        public int Column { get { return _column; } }
    }

    /// <summary>
    /// Упорядоченный JSON-объект. Нужен только для записи конфигурации,
    /// чтобы порядок полей в файле не "прыгал" между сохранениями.
    /// </summary>
    public sealed class JsonObject
    {
        private readonly List<KeyValuePair<string, object>> _items = new List<KeyValuePair<string, object>>();

        public void Add(string name, object value)
        {
            _items.Add(new KeyValuePair<string, object>(name, value));
        }

        public IList<KeyValuePair<string, object>> Items { get { return _items; } }
    }

    /// <summary>
    /// Минимальный, но строгий JSON: разбор в дерево и запись.
    /// Заменяет System.Text.Json + 7 транзитивных сборок, которых на 32-битной
    /// машине с малым объёмом ОЗУ просто жалко.
    /// Поддерживает: объекты, массивы, строки (с \uXXXX), числа, true/false/null.
    /// </summary>
    public static class Json
    {
        public const int MaxDepth = 64;

        #region Запись

        public static string Serialize(object value)
        {
            return Write(value, -1);
        }

        public static string SerializeIndented(object value)
        {
            return Write(value, 2);
        }

        private static string Write(object value, int indent)
        {
            StringBuilder sb = new StringBuilder(512);
            WriteValue(sb, value, indent, 0);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object value, int indent, int level)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            string s = value as string;
            if (s != null)
            {
                WriteString(sb, s);
                return;
            }

            if (value is bool)
            {
                sb.Append(((bool)value) ? "true" : "false");
                return;
            }

            JsonObject jo = value as JsonObject;
            if (jo != null)
            {
                WriteObject(sb, jo.Items, indent, level);
                return;
            }

            IDictionary<string, object> dict = value as IDictionary<string, object>;
            if (dict != null)
            {
                WriteObject(sb, dict, indent, level);
                return;
            }

            IList<object> list = value as IList<object>;
            if (list != null)
            {
                WriteArray(sb, list, indent, level);
                return;
            }

            if (value is int || value is long || value is short || value is byte || value is sbyte ||
                value is uint || value is ulong || value is ushort)
            {
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }

            if (value is float)
            {
                WriteFloat(sb, (float)value);
                return;
            }

            if (value is double)
            {
                WriteDouble(sb, (double)value);
                return;
            }

            if (value is decimal)
            {
                sb.Append(((decimal)value).ToString(CultureInfo.InvariantCulture));
                return;
            }

            if (value is DateTime)
            {
                WriteString(sb, ((DateTime)value).ToString("o", CultureInfo.InvariantCulture));
                return;
            }

            // Всё остальное — строкой, чтобы никогда не получить битый JSON.
            WriteString(sb, Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        private static void WriteObject(StringBuilder sb, IEnumerable<KeyValuePair<string, object>> items, int indent, int level)
        {
            sb.Append('{');
            bool first = true;
            foreach (KeyValuePair<string, object> kv in items)
            {
                if (!first) sb.Append(',');
                first = false;
                NewLine(sb, indent, level + 1);
                WriteString(sb, kv.Key);
                sb.Append(':');
                if (indent >= 0) sb.Append(' ');
                WriteValue(sb, kv.Value, indent, level + 1);
            }
            if (!first) NewLine(sb, indent, level);
            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, IList<object> items, int indent, int level)
        {
            sb.Append('[');
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(',');
                NewLine(sb, indent, level + 1);
                WriteValue(sb, items[i], indent, level + 1);
            }
            if (items.Count > 0) NewLine(sb, indent, level);
            sb.Append(']');
        }

        private static void NewLine(StringBuilder sb, int indent, int level)
        {
            if (indent < 0) return;
            sb.Append('\n');
            sb.Append(' ', indent * level);
        }

        private static void WriteFloat(StringBuilder sb, float f)
        {
            if (float.IsNaN(f) || float.IsInfinity(f))
            {
                // NaN/Infinity не существуют в JSON; иначе ломается вся страница дашборда.
                sb.Append("null");
                return;
            }
            sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void WriteDouble(StringBuilder sb, double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d))
            {
                sb.Append("null");
                return;
            }
            sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ')
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                        {
                            sb.Append(c);
                            sb.Append(s[i + 1]);
                            i++;
                        }
                        else if (char.IsSurrogate(c))
                        {
                            sb.Append('\uFFFD'); // одиночный суррогат — невалидная строка
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        #endregion

        #region Разбор

        public static object Parse(string text)
        {
            if (text == null) throw new ArgumentNullException("text");

            int index = 0;
            if (text.Length > 0 && text[0] == '\uFEFF') index = 1; // UTF-8 BOM, прочитанный как строка

            index = SkipWhitespace(text, index);
            if (index >= text.Length) throw MakeError(text, index, "пустой документ");

            object value = ParseValue(text, ref index, 0);
            index = SkipWhitespace(text, index);
            if (index < text.Length) throw MakeError(text, index, "лишние данные после значения");
            return value;
        }

        private static object ParseValue(string text, ref int index, int depth)
        {
            if (depth > MaxDepth) throw MakeError(text, index, "слишком большая вложенность");

            if (index >= text.Length) throw MakeError(text, index, "неожиданный конец данных");

            char c = text[index];
            switch (c)
            {
                case '{': return ParseObject(text, ref index, depth);
                case '[': return ParseArray(text, ref index, depth);
                case '"': return ParseString(text, ref index);
                case 't': Match(text, ref index, "true"); return true;
                case 'f': Match(text, ref index, "false"); return false;
                case 'n': Match(text, ref index, "null"); return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(text, ref index);
                    throw MakeError(text, index, "неожиданный символ '" + c + "'");
            }
        }

        private static Dictionary<string, object> ParseObject(string text, ref int index, int depth)
        {
            Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            index++; // {
            index = SkipWhitespace(text, index);

            if (index < text.Length && text[index] == '}')
            {
                index++;
                return result;
            }

            while (true)
            {
                index = SkipWhitespace(text, index);
                if (index >= text.Length || text[index] != '"')
                    throw MakeError(text, index, "ожидалось имя поля в кавычках");

                string name = ParseString(text, ref index);

                index = SkipWhitespace(text, index);
                if (index >= text.Length || text[index] != ':')
                    throw MakeError(text, index, "ожидалось ':' после имени поля");
                index++;

                index = SkipWhitespace(text, index);
                object value = ParseValue(text, ref index, depth + 1);
                result[name] = value;

                index = SkipWhitespace(text, index);
                if (index >= text.Length) throw MakeError(text, index, "не закрыт объект");

                if (text[index] == ',')
                {
                    index++;
                    continue;
                }
                if (text[index] == '}')
                {
                    index++;
                    return result;
                }
                throw MakeError(text, index, "ожидалось ',' или '}'");
            }
        }

        private static List<object> ParseArray(string text, ref int index, int depth)
        {
            List<object> result = new List<object>();
            index++; // [
            index = SkipWhitespace(text, index);

            if (index < text.Length && text[index] == ']')
            {
                index++;
                return result;
            }

            while (true)
            {
                index = SkipWhitespace(text, index);
                result.Add(ParseValue(text, ref index, depth + 1));

                index = SkipWhitespace(text, index);
                if (index >= text.Length) throw MakeError(text, index, "не закрыт массив");

                if (text[index] == ',')
                {
                    index++;
                    continue;
                }
                if (text[index] == ']')
                {
                    index++;
                    return result;
                }
                throw MakeError(text, index, "ожидалось ',' или ']'");
            }
        }

        private static string ParseString(string text, ref int index)
        {
            index++; // "
            StringBuilder sb = new StringBuilder(32);

            while (true)
            {
                if (index >= text.Length) throw MakeError(text, index, "не закрыта строка");

                char c = text[index];
                if (c == '"')
                {
                    index++;
                    return sb.ToString();
                }

                if (c != '\\')
                {
                    if (c < ' ') throw MakeError(text, index, "недопустимый управляющий символ в строке");
                    sb.Append(c);
                    index++;
                    continue;
                }

                index++; // backslash
                if (index >= text.Length) throw MakeError(text, index, "не закрыта escape-последовательность");

                char e = text[index];
                index++;
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (index + 4 > text.Length) throw MakeError(text, index, "обрезанный \\uXXXX");
                        int code = 0;
                        for (int k = 0; k < 4; k++)
                        {
                            int digit = HexDigit(text[index + k]);
                            if (digit < 0) throw MakeError(text, index + k, "неверная цифра в \\uXXXX");
                            code = (code << 4) | digit;
                        }
                        index += 4;
                        sb.Append((char)code);
                        break;
                    default:
                        throw MakeError(text, index - 1, "неизвестная escape-последовательность '\\" + e + "'");
                }
            }
        }

        private static double ParseNumber(string text, ref int index)
        {
            int start = index;
            if (index < text.Length && text[index] == '-') index++;

            int digits = 0;
            while (index < text.Length && text[index] >= '0' && text[index] <= '9')
            {
                index++;
                digits++;
            }

            if (digits == 0) throw MakeError(text, start, "неверное число");

            if (index < text.Length && text[index] == '.')
            {
                index++;
                int frac = 0;
                while (index < text.Length && text[index] >= '0' && text[index] <= '9')
                {
                    index++;
                    frac++;
                }
                if (frac == 0) throw MakeError(text, index, "неверная дробная часть числа");
            }

            if (index < text.Length && (text[index] == 'e' || text[index] == 'E'))
            {
                index++;
                if (index < text.Length && (text[index] == '+' || text[index] == '-')) index++;
                int exp = 0;
                while (index < text.Length && text[index] >= '0' && text[index] <= '9')
                {
                    index++;
                    exp++;
                }
                if (exp == 0) throw MakeError(text, index, "неверная экспонента числа");
            }

            string s = text.Substring(start, index - start);
            double result;
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                throw MakeError(text, start, "число вне допустимого диапазона");
            return result;
        }

        private static void Match(string text, ref int index, string literal)
        {
            if (index + literal.Length > text.Length ||
                string.CompareOrdinal(text, index, literal, 0, literal.Length) != 0)
            {
                throw MakeError(text, index, "ожидалось '" + literal + "'");
            }
            index += literal.Length;
        }

        private static int SkipWhitespace(string text, int index)
        {
            while (index < text.Length)
            {
                char c = text[index];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') index++;
                else break;
            }
            return index;
        }

        private static int HexDigit(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static JsonFormatException MakeError(string text, int index, string message)
        {
            int line = 1;
            int column = 1;
            int limit = Math.Min(index, text.Length);
            for (int i = 0; i < limit; i++)
            {
                if (text[i] == '\n')
                {
                    line++;
                    column = 1;
                }
                else
                {
                    column++;
                }
            }
            return new JsonFormatException(message, line, column);
        }

        #endregion

        #region Доступ к значениям

        public static Dictionary<string, object> AsObject(object value)
        {
            return value as Dictionary<string, object>;
        }

        public static List<object> AsArray(object value)
        {
            return value as List<object>;
        }

        public static Dictionary<string, object> GetObject(Dictionary<string, object> obj, string name)
        {
            object value;
            if (obj == null || !obj.TryGetValue(name, out value)) return null;
            return value as Dictionary<string, object>;
        }

        public static List<object> GetArray(Dictionary<string, object> obj, string name)
        {
            object value;
            if (obj == null || !obj.TryGetValue(name, out value)) return null;
            return value as List<object>;
        }

        public static string GetString(Dictionary<string, object> obj, string name, string fallback)
        {
            object value;
            if (obj == null || !obj.TryGetValue(name, out value) || value == null) return fallback;
            string s = value as string;
            if (s != null) return s;
            if (value is bool) return ((bool)value) ? "true" : "false";
            if (value is double) return ((double)value).ToString(CultureInfo.InvariantCulture);
            return fallback;
        }

        public static bool GetBool(Dictionary<string, object> obj, string name, bool fallback)
        {
            object value;
            if (obj == null || !obj.TryGetValue(name, out value) || value == null) return fallback;
            if (value is bool) return (bool)value;
            if (value is double) return Math.Abs((double)value) > double.Epsilon;
            string s = value as string;
            if (s != null)
            {
                s = s.Trim().ToLowerInvariant();
                return s == "true" || s == "1" || s == "yes" || s == "да";
            }
            return fallback;
        }

        public static double GetDouble(Dictionary<string, object> obj, string name, double fallback)
        {
            object value;
            if (obj == null || !obj.TryGetValue(name, out value) || value == null) return fallback;
            if (value is double)
            {
                double d = (double)value;
                // double.NaN из парсера не появится, но на всякий случай
                return (double.IsNaN(d) || double.IsInfinity(d)) ? fallback : d;
            }
            if (value is bool) return ((bool)value) ? 1 : 0;
            string s = value as string;
            double parsed;
            if (s != null && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) return parsed;
            return fallback;
        }

        public static int GetInt(Dictionary<string, object> obj, string name, int fallback)
        {
            double d = GetDouble(obj, name, double.NaN);
            if (double.IsNaN(d)) return fallback;
            if (d < int.MinValue) return int.MinValue;
            if (d > int.MaxValue) return int.MaxValue;
            return (int)Math.Round(d, MidpointRounding.AwayFromZero);
        }

        #endregion
    }
}
