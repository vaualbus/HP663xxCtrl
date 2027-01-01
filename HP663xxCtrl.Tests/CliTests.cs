using System;
using System.IO;
using System.Threading;
using HP663xxCtrl.CommandLine;

namespace HP663xxCtrl.Tests
{
    // psu.exe on the simulator and on the fake instrument
    static class CliTests
    {
        static string folder;
        static string answer;
        static FakeInstrument fake; // null: only the simulator

        static int Psu(string line, string input = null)
        {
            var output = new StringWriter();
            var psu = new PsuCommand(output, folder);
            psu.SimulatorFile = Path.Combine(folder, "simulator.xml");
            psu.OpenSession = address =>
            {
                if (fake == null || address != "fake") throw new InvalidOperationException("The tests never open a real instrument.");
                return fake.Session;
            };
            int code = psu.Run(Options.Split(line), input == null ? null : new StringReader(input));
            answer = output.ToString();
            return code;
        }

        static void Expect(int code, string line, params string[] texts)
        {
            int got = Psu(line);
            bool ok = got == code;
            foreach (string text in texts) ok &= answer.Contains(text);
            Program.Check(ok, line + " -> " + code);
            if (!ok) Console.WriteLine("      " + got + ": " + answer);
        }

        static void Ini(string text)
        {
            File.WriteAllText(Path.Combine(folder, "psu.ini"), text);
        }

        static bool Sent(string text)
        {
            return Index(text) >= 0;
        }

        static int Index(string text)
        {
            return Array.FindIndex(fake.Commands(), x => x.Contains(text));
        }

        public static void RunSettings()
        {
            Run(() => { Simulator(); Limits(); });
        }

        public static void RunMeasuring()
        {
            Run(() => { Measuring(); Shell(); });
        }

        public static void RunBus()
        {
            Run(() => { Fake(); OtherModels(); Busy(); });
        }

        static void Run(Action tests)
        {
            folder = Path.Combine(Path.GetTempPath(), "psu-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                tests();
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        static void Simulator()
        {
            Console.WriteLine("psu: settings and outputs");
            Expect(0, "help", "psu status");
            Expect(2, "status", "No instrument address");
            Ini("# comment\naddress = SIMULATOR\n");
            Expect(0, "info", "66319D", "\"outputs\": 2", "low_local", "\"max_voltage_1\": null");
            Expect(0, "status", "\"on\": false", "\"state\": \"OFF\"");
            Expect(0, "set --v 3.3 --i 1 --ovp 4 --ocp on", "\"set_voltage\": 3.3", "\"ovp_level\": 4", "\"ocp\": true", "\"on\": false");
            Expect(0, "set --i 0.9", "\"set_voltage\": 3.3", "\"set_current\": 0.9");
            Expect(0, "set --ch 2 --v 2 --i 0.1", "\"set_voltage\": 2");
            Expect(0, "on", "ON  CV", "\"voltage\": 3.2");
            Expect(3, "set --v 3", "--live");
            Expect(3, "reset", "--live");
            Expect(3, "comp --type low_local", "--live");
            Expect(0, "status", "\"set_voltage\": 3.3");
            Expect(0, "set --ch 2 --v 2.5", "\"set_voltage\": 2.5");
            Expect(0, "set --v 3 --live", "\"set_voltage\": 3,");
            Expect(3, "set --v 5 --live", "OVP level");
            Expect(0, "set --i 0.3 --live", "reached its current limit");
            Expect(0, "off", "\"output_1_on\": false", "\"output_2_on\": false");
            Expect(0, "on --ch all", "\"ok\": true");
            Expect(0, "off --ch 2", "\"output_1_on\": true", "\"output_2_on\": false");
            Expect(0, "off");
            Expect(0, "set --i 0.01 --ocp on");
            Expect(1, "on", "TRIPPED: OCP", "\"ok\": false");
            Expect(0, "off");
            Expect(0, "range --max 0.5", "\"current_range\": 1");
            Expect(0, "comp --type low_remote", "\"compensation\": \"low_remote\"");
            Expect(0, "detector --type dc", "\"detector\": \"dc\"");

            Console.WriteLine("psu: wrong commands change nothing");
            Expect(2, "set --v 3,3", "decimal point");
            Expect(2, "set --v 3.3V", "decimal point");
            Expect(2, "set --v -1", "negative");
            Expect(2, "set --v 16", "only goes up to");
            Expect(2, "set --v NaN");
            Expect(2, "set --v 1 --v 2", "twice");
            Expect(2, "set --volt 5", "no option --volt");
            Expect(2, "set --v", "needs a value");
            Expect(2, "set", "Nothing to set");
            Expect(2, "set 5", "Unexpected");
            Expect(2, "set --ch 3 --v 1");
            Expect(2, "set --ch 2 --ovp 5", "output 1");
            Expect(2, "range --max 5");
            Expect(2, "comp --type high", "low_local");
            Expect(2, "fly", "Unknown command");
            Expect(0, "status", "\"set_voltage\": 3,", "\"ovp_level\": 4");
        }

        static void Limits()
        {
            Console.WriteLine("psu: limits of the user");
            Expect(0, "set --v 3 --i 0.5");
            Ini("address = SIMULATOR\nmax_voltage_1 = 5\nmax_current_1 = 1\nmax_voltage_2 = 3\n");
            Expect(3, "set --v 5.1 --ovp 6", "user's limit");
            Expect(3, "set --i 1.1", "user's limit");
            Expect(3, "set --ch 2 --v 3.1", "user's limit");
            Expect(0, "set --v 5 --i 1 --ovp 6");
            Ini("address = SIMULATOR\nmax_voltage_1 = 4\n");
            Expect(3, "on", "user's limit");
            Expect(0, "status", "\"on\": false");
            Expect(0, "set --i 0.7", "\"set_current\": 0.7");
            foreach (string bad in new[] { "max_voltage_1 = 4,5", "max_volt_1 = 4", "max_voltage_1", "max_voltage_1 = -1" })
            {
                Ini("address = SIMULATOR\n" + bad + "\n");
                Expect(2, "on", "psu.ini");
            }
            Ini("address = SIMULATOR\n");
        }

        static void Measuring()
        {
            Console.WriteLine("psu: measuring");
            Ini("address = SIMULATOR\n");
            Expect(0, "set --v 4 --i 1 --ocp off");
            Expect(0, "range --max 3");
            Expect(0, "on");
            string file = Path.Combine(folder, "a log.csv");
            Expect(0, "log --seconds 1 --interval 0.05 --csv \"" + file + "\"", "\"mean\": 0.1", "\"max\": 0.60", "a log.csv");
            string[] lines = File.ReadAllLines(file);
            Program.Check(lines.Length > 12 && lines.Length < 23 && lines[0] == "seconds,mean,min,max", "log file");
            Expect(1, "log --seconds 1 --csv \"" + file + "\"", "exists");
            Program.Check(File.ReadAllLines(file).Length == lines.Length, "an old file is kept");
            Expect(0, "log --seconds 0.5 --ch 2 --mode voltage --interval 0.1", "\"channel\": 2");
            Expect(0, "log --seconds 0.5 --mode dvm", "\"mean\": 1.23");
            Expect(2, "log", "--seconds");
            Expect(0, "wave --points 1000 --level 0.3", "\"points\": 1000", "\"max\": 0.60");
            Expect(2, "wave --edge falling", "--level");
            Expect(2, "wave --points 5000");
            Expect(0, "hist --seconds 1 --bins 256", "\"median\": 0.0", "\"highest\": 0.");
            Expect(2, "hist --seconds 1 --low 2 --high 1");

            var output = new StringWriter();
            var psu = new PsuCommand(output, folder) { SimulatorFile = Path.Combine(folder, "simulator.xml") };
            var stopper = new Thread(() => { while (!psu.Stop()) Thread.Sleep(50); }); // what Ctrl+C does
            stopper.Start();
            int code = psu.Run(new[] { "log", "--seconds", "60" }, null);
            stopper.Join();
            Program.Check((code == 0 || code == 1) && output.ToString().Contains("stopped_early"), "a log can be stopped before its end");

            Expect(0, "range --max 0.02");
            Expect(0, "log --seconds 0.3", "\"mean\": null");
            Expect(0, "range --max 3");
            Expect(0, "off");
        }

        static void Shell()
        {
            Console.WriteLine("psu: shell");
            int code = Psu("shell", "# comment\nset --v 2\n\non\nstatus\noff\nexit\nfly\n");
            Program.Check(code == 0 && answer.Split('\n').Length == 5, "one line for each command");
            code = Psu("shell", "set --v 99\non\n");
            Program.Check(code == 2 && answer.Split('\n').Length == 2, "ends at the first that fails");
            Expect(0, "status", "\"on\": false");
            code = Psu("shell", "status\nstatus --address OTHER\n");
            Program.Check(code == 2 && answer.Contains("Already connected"), "one instrument only");
        }

        static void Fake()
        {
            Console.WriteLine("psu: commands on the bus");
            fake = new FakeInstrument("HEWLETT-PACKARD,66319D,0,A.03.01");
            Expect(3, "set --v 1 --address fake");
            Expect(0, "status --address fake");
            bool changed = Array.Exists(fake.Commands(), x => x.StartsWith("VOLT 1") || x.StartsWith("OUTPUT") || x.StartsWith("*RST") || x.StartsWith("CURR:PROT:STAT "));
            Program.Check(!changed, "nothing set by a refused set or by status");
            Program.Check(fake.Disposed, "session closed");
            // The fake always says that its outputs are on
            Expect(1, "off --address fake --ch 2", "still on");
            Program.Check(Sent("OUTPUT2 OFF") && !Sent("OUTPUT1 OFF"), "only output 2 switched");
            Expect(1, "off --address fake", "still on");
            Program.Check(Sent("OUTPUT1 OFF"), "and both without --ch");

            fake = new FakeInstrument("HEWLETT-PACKARD,66319D,0,A.03.01");
            Expect(0, "set --address fake --v 0.5 --ovp 0.8 --ocp on --live");
            Program.Check(Index("VOLT 0.5") < Index("VOLTAGE:PROTECTION 0.8"), "going down: voltage before OVP level");
            Program.Check(Index("VOLTAGE:PROTECTION 0.8") < Index("CURR:PROT:STAT 1"), "OCP last");

            fake.RefuseOn = "CURR:PROT:STAT 1";
            Expect(1, "set --address fake --ocp on --live", "refused it", "out of range");
            fake.RefuseOn = null;

            fake = new FakeInstrument("HEWLETT-PACKARD,66319D,0,A.03.01");
            for (int i = 0; i < 3; i++) fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(0.5f, 1.5f));
            Expect(0, "log --address fake --seconds 0.4", "\"mean\": 1,", "\"min\": 0.375", "\"max\": 1.75");
            Program.Check(Index("INIT:NAME DLOG") < Array.FindLastIndex(fake.Commands(), x => x.StartsWith("ABORT")), "the log is stopped");

            string file = Path.Combine(folder, "failed.csv");
            fake = new FakeInstrument("HEWLETT-PACKARD,66319D,0,A.03.01") { RefuseHistogramRead = true };
            Expect(1, "hist --address fake --seconds 0.1 --csv \"" + file + "\"");
            Program.Check(!File.Exists(file), "no empty file left behind");
            Program.Check(Index("INIT:NAME HIST") < Array.FindLastIndex(fake.Commands(), x => x.StartsWith("ABORT")), "the histogram is stopped");
            Program.Check(fake.Disposed, "session closed");

            fake = new FakeInstrument("HEWLETT-PACKARD,66319D,0,A.03.01") { Dead = true };
            Expect(1, "status --address fake", "\"ok\": false");
            Expect(1, "status --address other", "never open");
        }

        static void OtherModels()
        {
            Console.WriteLine("psu: other models");
            fake = new FakeInstrument("HEWLETT-PACKARD,66309D,0,A.02.03");
            Expect(0, "info --address fake", "\"one_switch_for_both\": true");
            Expect(2, "off --address fake --ch 2", "--ch all");
            Expect(2, "on --address fake", "--ch all");
            Program.Check(!Sent("OUTPUT"), "one switch: nothing sent for a single output");
            Expect(1, "off --address fake", "still on");
            Program.Check(Sent("OUTPUT OFF"), "both off with the one command");

            fake = new FakeInstrument("HEWLETT-PACKARD,66332A,0,A.01.03");
            Expect(0, "status --address fake", "\"output_1\"");
            Program.Check(!answer.Contains("output_2"), "66332A has one output");
            Expect(2, "hist --address fake --seconds 1", "use log");
            Expect(2, "comp --address fake --type low");
            Expect(2, "set --address fake --ch 2 --v 1", "no output 2");

            fake = new FakeInstrument("KEITHLEY INSTRUMENTS INC.,MODEL 2304A,0,A01");
            Expect(0, "status --address fake");
            Expect(0, "log --address fake --seconds 0.2", "\"mean\": 1");
            Expect(2, "wave --address fake", "use log");
            Expect(2, "set --address fake --ovp 1 --live", "no OVP");

            fake = new FakeInstrument("Keysight Technologies,B2961A,0,1.0");
            Expect(0, "status --address fake");
            Expect(0, "log --address fake --seconds 0.2", "\"mean\": 1");
            Expect(2, "clear --address fake");
            Expect(3, "range --address fake --max 1", "--live");
        }

        static void Busy()
        {
            Console.WriteLine("psu: the window is connected");
            fake = new FakeInstrument("HEWLETT-PACKARD,66319D,0,A.03.01");
            using (var taken = new ManualResetEvent(false))
            using (var free = new ManualResetEvent(false))
            {
                var other = new Thread(() =>
                {
                    using (new InstrumentLock("fake", 1000))
                    {
                        taken.Set();
                        free.WaitOne();
                    }
                });
                other.Start();
                taken.WaitOne();
                Expect(1, "status --address fake", "in use by another program");
                Program.Check(fake.Commands().Length == 0, "and nothing is sent");
                free.Set();
                other.Join();
            }
            Expect(0, "status --address fake");
        }
    }
}
