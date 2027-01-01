using System;
using System.Collections.Generic;
using System.Globalization;

namespace HP663xxCtrl.CommandLine
{
    // Something is wrong in the command itself
    class UsageException : Exception
    {
        public UsageException(string text) : base(text) { }
    }

    // The command is right, but not safe
    class RefusedException : Exception
    {
        public RefusedException(string text) : base(text) { }
    }

    // One command: "set --ch 2 --v 3.3". Everything must be used: a word that is not
    // understood may be the one that mattered.
    class Options
    {
        public string Command;
        private readonly Dictionary<string, string> values = new Dictionary<string, string>();
        private static readonly string[] Switches = { "live" }; // without a value

        public Options(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string word = args[i];
                if (!word.StartsWith("--"))
                {
                    if (Command != null) throw new UsageException("Unexpected \"" + word + "\" after \"" + Command + "\".");
                    Command = word.ToLowerInvariant();
                    continue;
                }
                string name = word.Substring(2).ToLowerInvariant();
                if (values.ContainsKey(name)) throw new UsageException("--" + name + " is given twice.");
                if (Array.IndexOf(Switches, name) >= 0)
                {
                    values[name] = "";
                    continue;
                }
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--")) throw new UsageException("--" + name + " needs a value.");
                values[name] = args[++i];
            }
        }

        // Must be called with all the options of the command before anything is sent
        public void Allow(params string[] names)
        {
            foreach (string name in values.Keys)
            {
                if (name != "address" && Array.IndexOf(names, name) < 0)
                {
                    throw new UsageException("\"" + Command + "\" has no option --" + name + ".");
                }
            }
        }

        public bool Has(string name)
        {
            return values.ContainsKey(name);
        }

        public string Text(string name, string missing)
        {
            return Has(name) ? values[name] : missing;
        }

        public double Number(string name, double missing)
        {
            return Has(name) ? ParseNumber("--" + name, values[name]) : missing;
        }

        public int Integer(string name, int missing)
        {
            if (!Has(name)) return missing;
            int value;
            if (!int.TryParse(values[name], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
            {
                throw new UsageException("--" + name + " must be a whole number, not \"" + values[name] + "\".");
            }
            return value;
        }

        public bool OnOff(string name)
        {
            string value = values[name].ToLowerInvariant();
            if (value != "on" && value != "off") throw new UsageException("--" + name + " must be on or off.");
            return value == "on";
        }

        // One of the words, given in lower case
        public string Choice(string name, string missing, params string[] words)
        {
            string value = Text(name, missing);
            if (value == null) throw new UsageException("--" + name + " is needed: " + string.Join(", ", words) + ".");
            value = value.ToLowerInvariant();
            if (Array.IndexOf(words, value) < 0)
            {
                throw new UsageException("--" + name + " must be one of " + string.Join(", ", words) + ", not \"" + value + "\".");
            }
            return value;
        }

        // Always with a decimal point, whatever the language of the PC. "3,3" and "3.3V" are refused.
        public static double ParseNumber(string what, string text)
        {
            double value;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || double.IsNaN(value) || double.IsInfinity(value))
            {
                throw new UsageException(what + " must be a plain number with a decimal point, not \"" + text + "\".");
            }
            return value;
        }

        // Words of a line, "..." keeps spaces together
        public static string[] Split(string line)
        {
            var words = new List<string>();
            string word = "";
            bool quoted = false, any = false;
            foreach (char c in line)
            {
                if (c == '"')
                {
                    quoted = !quoted;
                    any = true;
                }
                else if (char.IsWhiteSpace(c) && !quoted)
                {
                    if (any) words.Add(word);
                    word = "";
                    any = false;
                }
                else
                {
                    word += c;
                    any = true;
                }
            }
            if (quoted) throw new UsageException("A quote is not closed.");
            if (any) words.Add(word);
            return words.ToArray();
        }
    }
}
