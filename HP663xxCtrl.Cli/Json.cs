using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace HP663xxCtrl.CommandLine
{
    // The answers of the program. Keeps the order in which the values were added.
    class Answer : List<KeyValuePair<string, object>>
    {
        public void Add(string name, object value)
        {
            Add(new KeyValuePair<string, object>(name, value));
        }
    }

    static class Json
    {
        // indent < 0: all on one line
        public static string Write(object value, int indent)
        {
            var text = new StringBuilder();
            WriteValue(text, value, indent);
            return text.ToString();
        }

        private static void WriteValue(StringBuilder text, object value, int indent)
        {
            if (value == null) text.Append("null");
            else if (value is bool) text.Append((bool)value ? "true" : "false");
            else if (value is string) WriteText(text, (string)value);
            else if (value is double) text.Append(Number((double)value));
            else if (value is Answer) WriteAnswer(text, (Answer)value, indent);
            else if (value is IEnumerable) WriteList(text, (IEnumerable)value);
            else text.Append(Convert.ToString(value, CultureInfo.InvariantCulture)); // int and long
        }

        // JSON has no number for "not measured" and "over the range"
        private static string Number(double value)
        {
            if (double.IsNaN(value)) return "null";
            if (double.IsInfinity(value)) return "\"over range\"";
            return value.ToString("G6", CultureInfo.InvariantCulture);
        }

        private static void WriteAnswer(StringBuilder text, Answer answer, int indent)
        {
            int inside = indent < 0 ? -1 : indent + 1;
            text.Append("{");
            for (int i = 0; i < answer.Count; i++)
            {
                if (i > 0) text.Append(indent < 0 ? ", " : ",");
                NewLine(text, inside);
                WriteText(text, answer[i].Key);
                text.Append(": ");
                WriteValue(text, answer[i].Value, inside);
            }
            NewLine(text, indent);
            text.Append("}");
        }

        // Always on one line
        private static void WriteList(StringBuilder text, IEnumerable list)
        {
            bool first = true;
            text.Append("[");
            foreach (object value in list)
            {
                if (!first) text.Append(", ");
                first = false;
                WriteValue(text, value, -1);
            }
            text.Append("]");
        }

        private static void NewLine(StringBuilder text, int indent)
        {
            if (indent < 0) return;
            text.Append(Environment.NewLine);
            text.Append(' ', indent * 2);
        }

        private static void WriteText(StringBuilder text, string value)
        {
            text.Append('"');
            foreach (char c in value)
            {
                if (c == '"' || c == '\\') text.Append('\\').Append(c);
                else if (c < ' ' || c > '~') text.Append("\\u" + ((int)c).ToString("X4"));
                else text.Append(c);
            }
            text.Append('"');
        }
    }
}
