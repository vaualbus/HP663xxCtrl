using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Serialization;
using Ivi.Visa;

namespace HP663xxCtrl.CommandLine
{
    // Runs the commands of psu.exe with the drivers of the window. Every command answers
    // with one JSON object, and Run returns the exit code. See Help.txt.
    class PsuCommand
    {
        public const int Ok = 0, Failed = 1, WrongUsage = 2, Refused = 3;

        private static readonly CultureInfo CI = CultureInfo.InvariantCulture;
        private const int LockTimeout = 3000; // ms

        private readonly TextWriter output;
        private readonly string folder; // of psu.ini
        private BenchSettings bench;
        private string address;
        private InstrumentLock inUse;
        private IFastSMU dev;
        private volatile bool measuring;
        private volatile bool stopRequested;

        // The tests put a fake instrument here
        public Func<string, IMessageBasedSession> OpenSession = name =>
            (IMessageBasedSession)GlobalResourceManager.Open(name, AccessModes.None, 1000);

        // Where the simulator keeps its settings from one command to the next
        public string SimulatorFile = Path.Combine(Path.GetTempPath(), "psu-simulator.xml");

        public PsuCommand(TextWriter output, string folder)
        {
            this.output = output;
            this.folder = folder;
        }

        // Ends a running measurement. False when there is none.
        public bool Stop()
        {
            stopRequested = true;
            return measuring;
        }

        public int Run(string[] args, TextReader input)
        {
            try
            {
                return RunOne(args, input, 0);
            }
            finally
            {
                Disconnect();
            }
        }

        // indent as in Json.Write
        private int RunOne(string[] args, TextReader input, int indent)
        {
            string error;
            int code;
            try
            {
                var options = new Options(args);
                if (options.Command == null || options.Command == "help")
                {
                    options.Allow();
                    output.WriteLine(HelpText());
                    return Ok;
                }
                if (bench == null)
                {
                    bench = BenchSettings.Load(folder);
                }
                if (options.Command == "shell" && input != null)
                {
                    options.Allow();
                    return Shell(options, input);
                }

                Answer answer = Execute(options);
                bool good = !answer.Any(x => x.Key == "error");
                answer.Insert(0, new KeyValuePair<string, object>("ok", good));
                output.WriteLine(Json.Write(answer, indent));
                return good ? Ok : Failed;
            }
            catch (UsageException ex)
            {
                error = ex.Message + " See \"psu help\".";
                code = WrongUsage;
            }
            catch (RefusedException ex)
            {
                error = ex.Message;
                code = Refused;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                code = Failed;
            }
            var failure = new Answer();
            failure.Add("ok", false);
            failure.Add("error", error);
            output.WriteLine(Json.Write(failure, indent));
            return code;
        }

        // Commands from the input, one on each line, over one connection. Ends at the first
        // that fails: after a refused "set" the next line could be "on".
        private int Shell(Options shell, TextReader input)
        {
            address = shell.Text("address", null);
            string line;
            while ((line = input.ReadLine()) != null)
            {
                line = line.Trim().TrimStart('\uFEFF');
                if (line == "" || line.StartsWith("#"))
                {
                    continue;
                }
                if (line == "exit")
                {
                    break;
                }

                string[] words;
                try
                {
                    words = Options.Split(line);
                }
                catch (UsageException)
                {
                    words = new[] { line }; // reported as an unknown command
                }
                int code = RunOne(words, null, -1);
                output.Flush();
                if (code != Ok)
                {
                    return code;
                }
            }
            return Ok;
        }

        private static string HelpText()
        {
            using (var reader = new StreamReader(typeof(PsuCommand).Assembly.GetManifestResourceStream("Help.txt")))
            {
                return reader.ReadToEnd().TrimEnd();
            }
        }

        private Answer Execute(Options o)
        {
            // Everything typed is checked before connecting
            switch (o.Command)
            {
                case "list": o.Allow(); return List();
                case "info": o.Allow(); Connect(o); return Info();
                case "status": o.Allow(); Connect(o); return Status();
                case "set": return Set(o);
                case "on": return On(o);
                case "off": return Off(o);
                case "clear": o.Allow(); Connect(o); return Clear();
                case "range": return Range(o);
                case "detector": return Detector(o);
                case "comp": return Compensation(o);
                case "reset": return Reset(o);
                case "log": return Log(o);
                case "wave": return Wave(o);
                case "hist": return Hist(o);
                case "shell": throw new UsageException("Already in a shell.");
                default: throw new UsageException("Unknown command \"" + o.Command + "\".");
            }
        }

        //
        // Connection
        //
        private void Connect(Options o)
        {
            string wanted = o.Text("address", address ?? bench.Address);
            if (string.IsNullOrEmpty(wanted))
            {
                throw new UsageException("No instrument address: use --address, or put \"address = ...\" in " + BenchSettings.FileName + ". \"psu list\" shows the addresses.");
            }
            if (dev != null)
            {
                if (wanted != address) throw new UsageException("Already connected to " + address + ": use one shell for each instrument.");
                return;
            }

            address = wanted;
            if (address.ToUpperInvariant() == SimulatedSupply.Address) address = SimulatedSupply.Address;
            inUse = new InstrumentLock(address, LockTimeout);
            if (address == SimulatedSupply.Address)
            {
                dev = OpenSimulator();
                return;
            }

            IMessageBasedSession session = OpenSession(address);
            try
            {
                dev = InstrumentWorker.CreateDriver(session);
            }
            catch (Exception)
            {
                session.Dispose();
                throw;
            }
        }

        private void Disconnect()
        {
            try
            {
                if (dev is SimulatedSupply)
                {
                    using (var file = File.Create(SimulatorFile))
                    {
                        new XmlSerializer(typeof(ProgramDetails)).Serialize(file, dev.ReadProgramDetails());
                    }
                }
                if (dev != null) dev.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message); // the answer has been given already
            }
            dev = null;
            if (inUse != null) inUse.Dispose();
            inUse = null;
        }

        private SimulatedSupply OpenSimulator()
        {
            try
            {
                using (var file = File.OpenRead(SimulatorFile))
                {
                    return new SimulatedSupply((ProgramDetails)new XmlSerializer(typeof(ProgramDetails)).Deserialize(file));
                }
            }
            catch (Exception)
            {
                return new SimulatedSupply(); // the first time
            }
        }

        private Answer List()
        {
            var found = new List<string>();
            string problem = null;
            try
            {
                found.AddRange(GlobalResourceManager.Find("?*INSTR"));
            }
            catch (Exception ex)
            {
                problem = ex.Message; // also when there is nothing
            }
            var answer = new Answer();
            answer.Add("addresses", found);
            if (problem != null) answer.Add("message", problem);
            answer.Add("simulator", SimulatedSupply.Address);
            return answer;
        }

        //
        // Checks
        //
        private static int Channel(Options o)
        {
            return o.Choice("ch", "1", "1", "2") == "1" ? 1 : 2;
        }

        private void NeedsOutput(int channel)
        {
            if (channel == 2 && !dev.HasOutput2) throw new UsageException("This instrument has no output 2.");
        }

        private static bool IsOn(ProgramDetails now, int channel)
        {
            return channel == 1 ? now.Enabled1 : now.Enabled2;
        }

        private static void NeedsLive(Options o, bool on, string what)
        {
            if (on && !o.Has("live"))
            {
                throw new RefusedException(what + " is on and may be feeding something. Nothing was changed. If the user wants this change now, add --live.");
            }
        }

        private void ThrowIfRefused()
        {
            string errors = dev.GetNewErrors();
            if (errors != "")
            {
                throw new InvalidOperationException("The instrument refused it: " + errors + ". Part of the command may be done, see \"psu status\".");
            }
        }

        //
        // Reading
        //
        private Answer Start()
        {
            var answer = new Answer();
            answer.Add("address", address);
            return answer;
        }

        private Answer Info()
        {
            ProgramDetails now = dev.ReadProgramDetails();
            Answer answer = Start();
            answer.Add("id", now.ID);
            answer.Add("outputs", dev.HasOutput2 ? 2 : 1);
            answer.Add("one_switch_for_both", dev.OutputsTogether);
            answer.Add("max_voltage_1", now.MaxV1);
            answer.Add("max_current_1", now.MaxI1);
            if (dev.HasOutput2)
            {
                answer.Add("max_voltage_2", now.MaxV2);
                answer.Add("max_current_2", now.MaxI2);
            }
            answer.Add("current_ranges", now.I1Ranges);
            answer.Add("has_dvm", dev.HasDVM);
            answer.Add("has_ovp", dev.HasOVP);
            answer.Add("has_wave", dev.HasAcquisition);
            answer.Add("has_hist", dev.HasHistogram);
            answer.Add("compensations", Compensations());

            var limits = new Answer();
            limits.Add("max_voltage_1", bench.MaxVoltage[0]);
            limits.Add("max_current_1", bench.MaxCurrent[0]);
            limits.Add("max_voltage_2", bench.MaxVoltage[1]);
            limits.Add("max_current_2", bench.MaxCurrent[1]);
            answer.Add("user_limits", limits);
            return answer;
        }

        private Answer Status()
        {
            InstrumentState state;
            return Status(out state);
        }

        private Answer Status(out InstrumentState state)
        {
            ProgramDetails now = dev.ReadProgramDetails();
            state = dev.ReadState();

            Answer answer = Start();
            answer.Add("output_1", OutputAnswer(state.OutputEnabled1, MainWindowVm.StatusText1(state), now.V1, now.I1, state.V, state.I));
            if (dev.HasOutput2)
            {
                answer.Add("output_2", OutputAnswer(state.OutputEnabled2, MainWindowVm.StatusText2(state), now.V2, now.I2, state.V2, state.I2));
            }
            if (dev.HasOVP)
            {
                answer.Add("ovp", now.OVP);
                answer.Add("ovp_level", now.OVPVal);
            }
            answer.Add("ocp", now.OCP);
            answer.Add("current_range", now.I1Range);
            answer.Add("detector", now.Detector == CurrentDetectorEnum.DC ? "dc" : "acdc");
            if (now.Compensation.HasValue) answer.Add("compensation", CompensationName(now.Compensation.Value));
            if (dev.HasDVM) answer.Add("dvm", state.DVM);
            if (dev.HasTemperatures)
            {
                answer.Add("air_temperature", state.AirTemperature);
                answer.Add("heatsink_temperature", state.HeatsinkTemperature);
            }
            AddWarning(answer, state.OutputEnabled1 && state.WasLimiting, double.NaN, now.I1);
            return answer;
        }

        private static Answer OutputAnswer(bool on, string text, double setVoltage, double setCurrent, double voltage, double current)
        {
            var answer = new Answer();
            answer.Add("on", on);
            answer.Add("state", text);
            answer.Add("set_voltage", setVoltage);
            answer.Add("set_current", setCurrent);
            answer.Add("voltage", voltage);
            answer.Add("current", current);
            return answer;
        }

        private static void AddWarning(Answer answer, bool limiting, double peak, double limit)
        {
            string text = InstrumentWorker.WarningText(peak, limit, limiting, 0);
            if (text != "") answer.Add("warning", text);
        }

        //
        // Settings
        //
        private Answer Set(Options o)
        {
            o.Allow("ch", "v", "i", "ovp", "ocp", "live");
            int channel = Channel(o);
            if (!o.Has("v") && !o.Has("i") && !o.Has("ovp") && !o.Has("ocp"))
            {
                throw new UsageException("Nothing to set: use --v, --i, --ovp or --ocp.");
            }
            if (channel == 2 && (o.Has("ovp") || o.Has("ocp")))
            {
                throw new UsageException("--ovp and --ocp belong to output 1.");
            }
            double newV = o.Number("v", double.NaN);
            double newI = o.Number("i", double.NaN);
            bool newOcp = o.Has("ocp") && o.OnOff("ocp");
            bool ovpOff = o.Text("ovp", "").ToLowerInvariant() == "off";
            double ovp = ovpOff ? double.NaN : o.Number("ovp", double.NaN);
            if (newV < 0 || newI < 0 || ovp < 0) throw new UsageException("Voltages and currents must not be negative.");

            Connect(o);
            NeedsOutput(channel);
            if (o.Has("ovp") && !dev.HasOVP) throw new UsageException("This instrument has no OVP.");

            ProgramDetails now = dev.ReadProgramDetails();
            double oldV = channel == 1 ? now.V1 : now.V2;
            double v = o.Has("v") ? newV : oldV;
            double i = o.Has("i") ? newI : channel == 1 ? now.I1 : now.I2;
            double maxV = channel == 1 ? now.MaxV1 : now.MaxV2;
            double maxI = channel == 1 ? now.MaxI1 : now.MaxI2;
            if (o.Has("v") && v > maxV) throw new UsageException("Output " + channel + " only goes up to " + maxV.ToString(CI) + " V.");
            if (o.Has("i") && i > maxI) throw new UsageException("Output " + channel + " only goes up to " + maxI.ToString(CI) + " A.");
            bench.Check(channel, o.Has("v") ? v : double.NaN, o.Has("i") ? i : double.NaN);
            NeedsLive(o, IsOn(now, channel), "Output " + channel);

            double level = o.Has("ovp") ? ovp : now.OVP ? now.OVPVal : double.NaN;
            if (channel == 1 && dev.HasOVP && v > level)
            {
                throw new RefusedException("The voltage would be " + v.ToString(CI) + " V, above the OVP level of " + level.ToString(CI) +
                    " V, and the protection would trip. Nothing was changed. Set --ovp too.");
            }

            // The voltage must never be above the OVP level, not even for a moment
            bool voltageFirst = v < oldV;
            bool writeIV = o.Has("v") || o.Has("i");
            if (writeIV && voltageFirst) dev.SetIV(channel, v, i);
            if (o.Has("ovp")) dev.SetOVP(ovp);
            if (writeIV && !voltageFirst) dev.SetIV(channel, v, i);
            if (o.Has("ocp")) dev.SetOCP(newOcp); // after the current, an old lower limit could trip it
            ThrowIfRefused();
            return Status();
        }

        private Answer On(Options o)
        {
            o.Allow("ch");
            string which = o.Choice("ch", "1", "1", "2", "all");
            Connect(o);
            if (which == "2") NeedsOutput(2);
            if (dev.OutputsTogether && which != "all")
            {
                throw new UsageException("This instrument switches both outputs together: use --ch all.");
            }

            bool first = which != "2";
            bool second = which != "1" && dev.HasOutput2;
            ProgramDetails now = dev.ReadProgramDetails();
            if (first) bench.Check(1, now.V1, now.I1);
            if (second) bench.Check(2, now.V2, now.I2);

            if (first && !now.Enabled1) dev.EnableOutput(OutputEnum.Output_1, true);
            if (second && !now.Enabled2) dev.EnableOutput(OutputEnum.Output_2, true);
            ThrowIfRefused();
            Thread.Sleep(300); // a trip needs a moment to show

            InstrumentState state;
            Answer answer = Status(out state);
            if (first && (!state.OutputEnabled1 || MainWindowVm.IsTripped1(state)))
            {
                answer.Add("error", "Output 1 did not stay on: " + MainWindowVm.StatusText1(state));
            }
            else if (second && (!state.OutputEnabled2 || MainWindowVm.IsTripped2(state)))
            {
                answer.Add("error", "Output 2 did not stay on: " + MainWindowVm.StatusText2(state));
            }
            return answer;
        }

        private Answer Off(Options o)
        {
            o.Allow("ch");
            string which = o.Choice("ch", "all", "1", "2", "all");
            Connect(o);
            if (which == "2") NeedsOutput(2);
            if (dev.OutputsTogether && which != "all")
            {
                throw new UsageException("This instrument switches both outputs together: use --ch all.");
            }

            bool first = which != "2";
            bool second = which != "1" && dev.HasOutput2;
            try
            {
                if (first) dev.EnableOutput(OutputEnum.Output_1, false);
            }
            finally
            {
                if (second) dev.EnableOutput(OutputEnum.Output_2, false);
            }

            OutputEnum on = dev.GetOutputState();
            Answer answer = Start();
            answer.Add("output_1_on", (on & OutputEnum.Output_1) != 0);
            if (dev.HasOutput2) answer.Add("output_2_on", (on & OutputEnum.Output_2) != 0);
            if (first && (on & OutputEnum.Output_1) != 0 || second && (on & OutputEnum.Output_2) != 0)
            {
                answer.Add("error", "The output is still on.");
            }
            return answer;
        }

        // With the output still enabled this feeds the load again, so it is like "on"
        private Answer Clear()
        {
            if (dev is B296x) throw new UsageException("Not available on this instrument.");
            ProgramDetails now = dev.ReadProgramDetails();
            if (now.Enabled1) bench.Check(1, now.V1, now.I1);
            if (now.Enabled2) bench.Check(2, now.V2, now.I2);
            dev.ClearProtection();
            ThrowIfRefused();
            Thread.Sleep(300);
            return Status();
        }

        private Answer Range(Options o)
        {
            o.Allow("max", "live");
            if (!o.Has("max")) throw new UsageException("--max is needed: the highest current to measure, in amperes.");
            double max = o.Number("max", 0);
            Connect(o);
            ProgramDetails now = dev.ReadProgramDetails();
            if (!(max > 0) || max > now.I1Ranges.Max())
            {
                throw new UsageException("--max must be above 0 and up to " + now.I1Ranges.Max().ToString(CI) + ".");
            }
            if (dev is B296x) NeedsLive(o, now.Enabled1 || now.Enabled2, "An output"); // also the range of the source
            dev.SetCurrentRange(now.I1Ranges.Where(x => x >= max).Min());
            ThrowIfRefused();
            return Status();
        }

        private Answer Detector(Options o)
        {
            o.Allow("type");
            string type = o.Choice("type", null, "dc", "acdc");
            Connect(o);
            if (!(dev is HP663xx || dev is SimulatedSupply)) throw new UsageException("Not available on this instrument.");
            dev.SetCurrentDetector(type == "dc" ? CurrentDetectorEnum.DC : CurrentDetectorEnum.ACDC);
            ThrowIfRefused();
            return Status();
        }

        // The words of the 66319 and 66321, and those of the others
        private string[] Compensations()
        {
            if (!dev.HasOutputComp) return new string[0];
            if (dev.HasLocalRemoteComp) return new[] { "low_local", "low_remote", "high_local", "high_remote" };
            if (dev.HasHighAlwaysComp) return new[] { "low", "high", "high_always" };
            return new[] { "low", "high" };
        }

        private string CompensationName(OutputCompensationEnum comp)
        {
            switch (comp)
            {
                case OutputCompensationEnum.Low: return dev.HasLocalRemoteComp ? "low_local" : "low";
                case OutputCompensationEnum.High: return dev.HasLocalRemoteComp ? "high_remote" : "high";
                case OutputCompensationEnum.Low_Remote: return "low_remote";
                case OutputCompensationEnum.High_Local: return "high_local";
                default: return "high_always";
            }
        }

        private Answer Compensation(Options o)
        {
            o.Allow("type", "live");
            Connect(o);
            string[] names = Compensations();
            if (names.Length == 0) throw new UsageException("This instrument has no output compensation setting.");
            string type = o.Choice("type", null, names);
            ProgramDetails now = dev.ReadProgramDetails();
            NeedsLive(o, now.Enabled1 || now.Enabled2, "An output");
            foreach (OutputCompensationEnum comp in Enum.GetValues(typeof(OutputCompensationEnum)))
            {
                if (CompensationName(comp) == type)
                {
                    dev.SetOutputCompensation(comp);
                    break;
                }
            }
            ThrowIfRefused();
            return Status();
        }

        private Answer Reset(Options o)
        {
            o.Allow("live");
            Connect(o);
            ProgramDetails now = dev.ReadProgramDetails();
            NeedsLive(o, now.Enabled1 || now.Enabled2, "An output");
            dev.Reset();
            Thread.Sleep(500); // time to set up
            return Status();
        }

        //
        // Measuring
        //
        private static SenseModeEnum Mode(Options o)
        {
            string mode = o.Choice("mode", "current", "current", "voltage", "dvm");
            return mode == "current" ? SenseModeEnum.CURRENT : mode == "voltage" ? SenseModeEnum.VOLTAGE : SenseModeEnum.DVM;
        }

        private static double Seconds(Options o)
        {
            double seconds = o.Number("seconds", double.NaN);
            if (!(seconds > 0) || seconds > 7 * 86400) throw new UsageException("--seconds is needed, above 0.");
            return seconds;
        }

        private static double Interval(Options o, double missing)
        {
            double interval = o.Number("interval", missing);
            if (o.Has("interval") && !(interval > 0)) throw new UsageException("--interval must be above 0 (seconds).");
            return interval;
        }

        // Never over a file that exists. Null when no file is wanted.
        private static StreamWriter Csv(Options o)
        {
            string file = o.Text("csv", null);
            if (file == null) return null;
            return new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        }

        // After a failure: an empty file would only be in the way of the next try
        private static void DropCsv(StreamWriter csv, Options o)
        {
            if (csv == null) return;
            csv.Dispose();
            File.Delete(o.Text("csv", null));
        }

        private static void AddCsv(Answer answer, Options o)
        {
            if (o.Has("csv")) answer.Add("csv", Path.GetFullPath(o.Text("csv", "")));
        }

        private static string Cell(double value)
        {
            return double.IsNaN(value) ? "" : double.IsInfinity(value) ? "inf" : value.ToString("G7", CI);
        }

        private void NeedsMode(SenseModeEnum mode)
        {
            if (mode == SenseModeEnum.DVM && !dev.HasDVM) throw new UsageException("This instrument has no DVM.");
        }

        // Waits in short steps, to end soon when asked
        private void Wait(double seconds)
        {
            var clock = Stopwatch.StartNew();
            while (!stopRequested && clock.Elapsed.TotalSeconds < seconds)
            {
                Thread.Sleep(20);
            }
        }

        // The instrument must not be left measuring, nor with an output on that was off
        private void EndMeasuring(bool good, OutputEnum? restore)
        {
            try
            {
                if (!good) dev.Recover();
                dev.AbortMeasurement();
            }
            catch (Exception ex)
            {
                if (good) throw;
                Debug.WriteLine(ex.Message); // the first problem is the one to report
            }
            finally
            {
                measuring = false;
                if (restore.HasValue) dev.RestoreOutState(restore.Value);
            }
        }

        private Answer Log(Options o)
        {
            o.Allow("ch", "mode", "seconds", "interval", "csv");
            int channel = Channel(o);
            SenseModeEnum mode = Mode(o);
            double seconds = Seconds(o);
            double interval = Interval(o, 0);
            Connect(o);
            NeedsOutput(channel);
            NeedsMode(mode);
            ProgramDetails now = dev.ReadProgramDetails();
            if (dev is B296x && !IsOn(now, channel))
            {
                throw new RefusedException("This instrument switches the output on to measure, and output " + channel + " is off.");
            }

            OutputEnum output = channel == 1 ? OutputEnum.Output_1 : OutputEnum.Output_2;
            bool limiting = false;
            int count = 0, over = 0;
            double sum = 0, lowest = double.NaN, highest = double.NaN, last = 0;
            StreamWriter csv = Csv(o);
            try
            {
                if (csv != null) csv.WriteLine("seconds,mean,min,max");
                if (dev.HasStatusWhileMeasuring) dev.ReadStatus(); // forget what happened before
                bool good = false, started = false;
                stopRequested = false;
                measuring = true;
                try
                {
                    dev.StartLogging(output, mode, interval);
                    started = true;
                    var clock = Stopwatch.StartNew();
                    while (!stopRequested && clock.Elapsed.TotalSeconds < seconds)
                    {
                        foreach (LoggerDatapoint point in dev.EndLogging(output, mode))
                        {
                            if (point.InstrState.HasValue) limiting |= point.InstrState.Value.WasLimiting;
                            if (point.t > seconds) continue;
                            // Some instruments give single readings
                            bool single = channel == 2 && mode != SenseModeEnum.DVM || dev is K2304 || mode == SenseModeEnum.DVM && double.IsNaN(point.Min);
                            double min = single ? point.Mean : point.Min;
                            double max = single ? point.Mean : point.Max;
                            if (csv != null) csv.WriteLine(Cell(point.t) + "," + Cell(point.Mean) + "," + Cell(min) + "," + Cell(max));
                            last = point.t;
                            count++;
                            if (double.IsInfinity(point.Mean) || double.IsInfinity(max))
                            {
                                over++;
                                continue;
                            }
                            sum += point.Mean;
                            if (!(min >= lowest)) lowest = min;
                            if (!(max <= highest)) highest = max;
                        }
                        // The driver does not always wait by itself
                        if (dev is HP663xx && channel == 1) Thread.Sleep(50);
                    }
                    if (dev.HasStatusWhileMeasuring) limiting |= dev.ReadStatus().WasLimiting;
                    good = true;
                }
                finally
                {
                    EndMeasuring(good, started ? output : (OutputEnum?)null);
                }
            }
            catch (Exception)
            {
                if (count == 0) DropCsv(csv, o);
                throw;
            }
            finally
            {
                if (csv != null) csv.Dispose();
            }

            Answer answer = Start();
            answer.Add("measured", mode.ToString().ToLowerInvariant());
            answer.Add("channel", channel);
            answer.Add("points", count);
            answer.Add("last_point_seconds", last);
            answer.Add("mean", count > over ? sum / (count - over) : double.NaN);
            answer.Add("min", lowest);
            answer.Add("max", highest);
            answer.Add("points_over_range", over);
            AddCsv(answer, o);
            if (stopRequested) answer.Add("stopped_early", true);
            if (channel == 1) AddWarning(answer, limiting, mode == SenseModeEnum.CURRENT ? highest : double.NaN, now.I1);
            if (count == 0) answer.Add("error", "No points: the interval may be longer than --seconds.");
            return answer;
        }

        private Answer Wave(Options o)
        {
            o.Allow("mode", "points", "interval", "level", "edge", "hysteresis", "offset", "timeout", "csv");
            SenseModeEnum mode = Mode(o);
            if (mode == SenseModeEnum.DVM) throw new UsageException("The DVM cannot capture a waveform, use log.");
            int points = o.Integer("points", 2048);
            if (points < 1 || points > 4096) throw new UsageException("--points must be from 1 to 4096.");
            int offset = o.Integer("offset", 0);
            if (offset <= -points) throw new UsageException("--offset must not go back more than the number of points.");
            double interval = Interval(o, 15.6e-6);
            double level = o.Number("level", double.NaN);
            if ((o.Has("edge") || o.Has("hysteresis") || o.Has("offset")) && !o.Has("level"))
            {
                throw new UsageException("--edge, --hysteresis and --offset need --level.");
            }
            string edgeName = o.Choice("edge", "rising", "rising", "falling", "either");
            TriggerSlopeEnum edge = !o.Has("level") ? TriggerSlopeEnum.Immediate :
                edgeName == "rising" ? TriggerSlopeEnum.Positive :
                edgeName == "falling" ? TriggerSlopeEnum.Negative : TriggerSlopeEnum.Either;
            double hysteresis = o.Number("hysteresis", 0);
            double timeout = o.Number("timeout", 10);
            if (!(timeout > 0)) throw new UsageException("--timeout must be above 0 (seconds).");
            Connect(o);
            if (!dev.HasAcquisition) throw new UsageException("This instrument has no waveforms, use log.");

            MeasArray data = new MeasArray();
            StreamWriter csv = Csv(o);
            try
            {
                bool good = false;
                stopRequested = false;
                measuring = true;
                try
                {
                    dev.StartMeasure(OutputEnum.Output_1, mode, points, interval, level, hysteresis, 1, edge, offset);
                    var clock = Stopwatch.StartNew();
                    double most = timeout + (points + Math.Max(0, offset)) * interval;
                    while (!dev.IsMeasurementFinished())
                    {
                        if (stopRequested) throw new InvalidOperationException("Stopped before the end.");
                        if (clock.Elapsed.TotalSeconds > most)
                        {
                            throw new InvalidOperationException(o.Has("level") ? "No trigger: the signal never crossed the level." : "The measurement did not end.");
                        }
                        Thread.Sleep(20);
                    }
                    data = dev.EndMeasure(OutputEnum.Output_1, mode, 1);
                    good = true;
                }
                finally
                {
                    EndMeasuring(good, null);
                }
                if (csv != null)
                {
                    csv.WriteLine("seconds," + mode.ToString().ToLowerInvariant());
                    for (int i = 0; i < data.Data[0].Length; i++)
                    {
                        csv.WriteLine(Cell((i + offset) * data.TimeInterval) + "," + Cell(data.Data[0][i]));
                    }
                }
            }
            catch (Exception)
            {
                DropCsv(csv, o);
                throw;
            }
            finally
            {
                if (csv != null) csv.Dispose();
            }

            double[] inside = data.Data[0].Where(x => !double.IsInfinity(x)).ToArray();
            Answer answer = Start();
            answer.Add("measured", mode.ToString().ToLowerInvariant());
            answer.Add("points", data.Data[0].Length);
            answer.Add("interval", data.TimeInterval);
            answer.Add("mean", inside.Length > 0 ? inside.Average() : double.NaN);
            answer.Add("min", inside.Length > 0 ? inside.Min() : double.NaN);
            answer.Add("max", inside.Length > 0 ? inside.Max() : double.NaN);
            answer.Add("points_over_range", data.Data[0].Length - inside.Length);
            AddCsv(answer, o);
            return answer;
        }

        private Answer Hist(Options o)
        {
            o.Allow("mode", "seconds", "interval", "bins", "low", "high", "csv");
            SenseModeEnum mode = Mode(o);
            double seconds = Seconds(o);
            double interval = Interval(o, 15.6e-6);
            int bins = o.Integer("bins", 1024);
            if (bins < 8 || bins > 2048) throw new UsageException("--bins must be from 8 to 2048.");
            if (o.Has("low") != o.Has("high")) throw new UsageException("--low and --high go together.");
            double low = o.Number("low", 0), high = o.Number("high", 0);
            if (o.Has("low") && !(low < high)) throw new UsageException("--low must be below --high.");
            Connect(o);
            if (!dev.HasHistogram) throw new UsageException("This instrument has no histogram, use log.");
            NeedsMode(mode);
            ProgramDetails now = dev.ReadProgramDetails();

            Histogram histogram;
            bool limiting = false;
            StreamWriter csv = Csv(o);
            try
            {
                if (dev.HasStatusWhileMeasuring) dev.ReadStatus(); // forget what happened before
                bool good = false;
                stopRequested = false;
                measuring = true;
                try
                {
                    dev.StartHistogram(mode, interval, bins, low, high);
                    Wait(seconds);
                    histogram = dev.ReadHistogram();
                    if (dev.HasStatusWhileMeasuring) limiting = dev.ReadStatus().WasLimiting;
                    good = true;
                }
                finally
                {
                    EndMeasuring(good, null);
                }
                if (csv != null)
                {
                    csv.WriteLine("from,to,count,percent");
                    double[] share = histogram.Percent();
                    for (int i = 0; i < share.Length; i++)
                    {
                        csv.WriteLine(Cell(histogram.Level(i)) + "," + Cell(histogram.Level(i + 1)) + "," + histogram.Counts[i] + "," + Cell(share[i]));
                    }
                }
            }
            catch (Exception)
            {
                DropCsv(csv, o);
                throw;
            }
            finally
            {
                if (csv != null) csv.Dispose();
            }

            double mean, top;
            histogram.Since(null, out mean, out top);
            Answer answer = Start();
            answer.Add("measured", mode.ToString().ToLowerInvariant());
            answer.Add("readings", histogram.Total);
            answer.Add("seconds", histogram.Seconds);
            answer.Add("from", histogram.Low);
            answer.Add("to", histogram.High);
            answer.Add("bin_width", histogram.BinWidth);
            answer.Add("mean", mean);
            answer.Add("median", Percentile(histogram, 50));
            answer.Add("level_99_percent", Percentile(histogram, 99));
            answer.Add("highest", top);
            answer.Add("percent_in_first_bin", histogram.Percent()[0]);
            answer.Add("percent_in_last_bin", histogram.Percent()[histogram.Counts.Length - 1]);
            AddCsv(answer, o);
            if (stopRequested) answer.Add("stopped_early", true);
            AddWarning(answer, limiting, mode == SenseModeEnum.CURRENT ? top : double.NaN, now.I1);
            return answer;
        }

        // The level that this share of the readings does not exceed
        private static double Percentile(Histogram histogram, double percent)
        {
            double wanted = histogram.Total * percent / 100, sum = 0;
            if (wanted == 0) return double.NaN;
            for (int i = 0; i < histogram.Counts.Length; i++)
            {
                sum += histogram.Counts[i];
                if (sum >= wanted) return histogram.Level(i) + histogram.BinWidth / 2;
            }
            return double.NaN;
        }
    }
}
