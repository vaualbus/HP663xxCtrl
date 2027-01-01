using System;
using System.IO;

namespace HP663xxCtrl.CommandLine
{
    // psu.ini next to psu.exe: the usual address, and the most the outputs may be set to.
    // Written by the user. A line that is not understood stops everything: it could be a
    // limit with a typing error.
    class BenchSettings
    {
        public const string FileName = "psu.ini";

        public string Address;
        public readonly double[] MaxVoltage = { double.NaN, double.NaN }; // output 1 and 2, NaN: no limit
        public readonly double[] MaxCurrent = { double.NaN, double.NaN };

        public static BenchSettings Load(string folder)
        {
            var settings = new BenchSettings();
            string file = Path.Combine(folder, FileName);
            if (!File.Exists(file))
            {
                return settings;
            }
            foreach (string raw in File.ReadAllLines(file))
            {
                string line = raw.Trim();
                if (line == "" || line.StartsWith("#"))
                {
                    continue;
                }
                int equal = line.IndexOf('=');
                string name = equal < 0 ? line : line.Substring(0, equal).Trim().ToLowerInvariant();
                string value = equal < 0 ? "" : line.Substring(equal + 1).Trim();
                switch (name)
                {
                    case "address": settings.Address = value; break;
                    case "max_voltage_1": settings.MaxVoltage[0] = Limit(name, value); break;
                    case "max_current_1": settings.MaxCurrent[0] = Limit(name, value); break;
                    case "max_voltage_2": settings.MaxVoltage[1] = Limit(name, value); break;
                    case "max_current_2": settings.MaxCurrent[1] = Limit(name, value); break;
                    default: throw new UsageException("Line not understood in " + file + ": " + line);
                }
            }
            return settings;
        }

        private static double Limit(string name, string value)
        {
            double limit = Options.ParseNumber(name + " in " + FileName, value);
            if (limit < 0) throw new UsageException(name + " in " + FileName + " is negative.");
            return limit;
        }

        public void Check(int channel, double voltage, double current)
        {
            Check("voltage", channel, voltage, MaxVoltage[channel - 1], " V");
            Check("current", channel, current, MaxCurrent[channel - 1], " A");
        }

        private static void Check(string what, int channel, double value, double limit, string unit)
        {
            if (value > limit) // never with NaN
            {
                throw new RefusedException(FormattableString.Invariant(
                    $"The {what} of output {channel} would be {value}{unit}, and the user's limit in {FileName} is {limit}{unit}. Nothing was changed. Ask the user."));
            }
        }
    }
}
