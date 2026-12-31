using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace HP663xxCtrl.Tests
{
    // Tests on a real 66319D/66321D, with the program's own worker and driver:
    //   HP663xxCtrl.Tests.exe real GPIB0::5::INSTR [firmware dump to compare]
    // It switches the outputs ON at 1 to 2 V, 50 to 100 mA: disconnect the load.
    static class RealInstrument
    {
        static int failed;
        static InstrumentWorker worker;
        static readonly List<string> errors = new List<string>();
        static InstrumentState state;
        static int states;
        static int detailsRead;
        static ProgramDetails details;
        static int connected;
        static bool disconnected;
        static string instrumentErrors;

        static void Check(bool ok, string what)
        {
            if (!ok) failed++;
            Console.WriteLine((ok ? "   ok    " : "   FAIL  ") + what);
        }

        static bool Wait(Func<bool> condition, int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (!condition() && DateTime.Now < end) Thread.Sleep(10);
            return condition();
        }

        // Empties the error queue of the instrument: every command must have been accepted
        static void CheckErrors(string step)
        {
            for (int i = 0; i < 20; i++)
            {
                instrumentErrors = null;
                worker.RequestErrors();
                if (!Wait(() => instrumentErrors != null, 10))
                {
                    Check(false, step + ": error queue not readable");
                    break;
                }
                if (instrumentErrors.StartsWith("+0") || instrumentErrors.StartsWith("0")) break;
                Check(false, step + ": instrument says " + instrumentErrors);
            }
            lock (errors)
            {
                foreach (string e in errors) Check(false, step + ": program says " + e);
                errors.Clear();
            }
        }

        static void Apply(double v1, double v2, bool on, double ovp)
        {
            var vm = new MainWindowVm();
            vm.HasChannel2 = details.HasOutput2;
            vm.V1 = v1;
            vm.I1 = 0.1;
            vm.V2 = v2;
            vm.I2 = 0.05;
            vm.OVPLevel = ovp;
            worker.RequestProgram(vm.BuildProgram(on, on, false, true));
            CheckErrors($"Apply {v1} V, OVP {ovp} V");
            int n = states;
            Wait(() => states >= n + 2, 10);
            Console.WriteLine($"         {state.V:F4} V {state.I * 1000:F3} mA {MainWindowVm.StatusText1(state)} | " +
                              $"{state.V2:F4} V {state.I2 * 1000:F3} mA {MainWindowVm.StatusText2(state)} | DVM {state.DVM:F4} V");
        }

        static double[] Acquire(SenseModeEnum mode, TriggerSlopeEnum edge, int points, double interval, int segments, out int received)
        {
            var acquisition = new InstrumentWorker.AcquireDetails();
            acquisition.NumPoints = points;
            acquisition.Interval = interval;
            acquisition.SenseMode = mode;
            acquisition.SegmentCount = segments;
            acquisition.triggerEdge = edge;
            acquisition.Level = 5; // never reached
            acquisition.windowType = MeasWindowType.Hanning;
            acquisition.SelectedChannel = OutputEnum.Output_1;

            var data = new List<double[]>();
            EventHandler<MeasArray> handler = (s, e) => { lock (data) data.AddRange(e.Data); };
            worker.DataAcquired += handler;
            int before = connected;
            worker.StopAcquireRequested = false;
            worker.RequestAcquire(acquisition);
            if (edge != TriggerSlopeEnum.Immediate)
            {
                Thread.Sleep(1500);
                worker.StopAcquireRequested = true;
            }
            Check(Wait(() => connected > before, 20), "measurement ends");
            worker.DataAcquired -= handler;
            received = data.Count;
            return data.Count > 0 ? data[0] : new double[0];
        }

        static void Log(SenseModeEnum mode, double interval, int seconds, bool endWithOutputsOff)
        {
            var points = new List<LoggerDatapoint>();
            EventHandler<LoggerDatapoint[]> handler = (s, e) => { lock (points) points.AddRange(e); };
            worker.LogerDatapointAcquired += handler;
            int before = connected;
            worker.StopAcquireRequested = false;
            worker.RequestLog(OutputEnum.Output_1, mode, interval);
            Thread.Sleep(seconds * 1000);
            DateTime stop = DateTime.Now;
            if (endWithOutputsOff) worker.RequestOutputsOff();
            else worker.StopAcquireRequested = true;
            Check(Wait(() => connected > before, 20), $"{mode} log stops, after {(DateTime.Now - stop).TotalSeconds:F1} s");
            worker.LogerDatapointAcquired -= handler;
            Check(points.Count > 3, $"{mode} log: {points.Count} points in {seconds} s");
            if (points.Count > 3)
            {
                var last = points[points.Count - 1];
                bool rising = true;
                for (int i = 1; i < points.Count; i++) if (points[i].t <= points[i - 1].t) rising = false;
                Check(rising, $"time always goes up, last point at {last.t:F2} s");
                Console.WriteLine($"         min {last.Min:G5} mean {last.Mean:G5} max {last.Max:G5} rms {last.RMS:G5}");
            }
            CheckErrors(mode + " log");
        }

        public static int Run(string address, string dump)
        {
            worker = new InstrumentWorker(address);
            worker.ErrorOccurred += (s, e) => { lock (errors) errors.Add(e); };
            worker.ErrorsRead += (s, e) => instrumentErrors = e;
            worker.NewState += (s, e) => { state = e; states++; };
            worker.ProgramDetailsReadback += (s, e) => { details = e; detailsRead++; };
            worker.StateChanged += (s, e) =>
            {
                if (e.State == InstrumentWorker.StateEnum.Connected) connected++;
                if (e.State == InstrumentWorker.StateEnum.Disconnected) disconnected = true;
            };
            var thread = new Thread(worker.ThreadMain);
            thread.Start();
            Wait(() => detailsRead > 0 || disconnected, 20);
            Check(detailsRead > 0, "connected: " + details.ID);
            if (detailsRead == 0)
            {
                foreach (string e in errors) Console.WriteLine("         " + e);
                return failed;
            }
            Console.WriteLine($"         limits {details.MaxV1} V {details.MaxI1} A, {details.MaxV2} V {details.MaxI2} A, ranges {string.Join(" ", details.I1Ranges)}, OVP {details.OVP} {details.OVPVal}");

            try
            {
                CheckErrors("Connect");

                Console.WriteLine("Outputs");
                Apply(1, 1, true, 3);
                Check(Math.Abs(state.V - 1) < 0.05, "output 1 at 1 V");
                Check(!details.HasOutput2 || Math.Abs(state.V2 - 1) < 0.05, "output 2 at 1 V");
                Apply(2, 1, true, 4);
                Check(Math.Abs(state.V - 2) < 0.05 && !MainWindowVm.IsTripped1(state), "up to 2 V without a trip");
                Apply(1, 1, true, 3);
                Check(Math.Abs(state.V - 1) < 0.05 && !MainWindowVm.IsTripped1(state), "back to 1 V without a trip");

                Console.WriteLine("Protection");
                Apply(2, 1, true, 1.5);
                Check(MainWindowVm.StatusText1(state).Contains("TRIPPED: OVP"), "2 V trips a 1.5 V OVP");
                Apply(1, 1, true, 3);
                worker.RequestClearProtection();
                CheckErrors("Clear protection");
                int n = states;
                Wait(() => states >= n + 2, 10);
                Check(!MainWindowVm.IsTripped1(state) && Math.Abs(state.V - 1) < 0.05, "output is back after Clear protection");

                Console.WriteLine("Open sense lead protection");
                worker.RequestOutputsOff();
                worker.RequestSenseProtection(true);
                Apply(1, 1, true, 3);
                Check(Math.Abs(state.V - 1) < 0.05 || MainWindowVm.StatusText1(state).Contains("OPEN SENSE"), "output works, or the trip is shown");
                worker.RequestOutputsOff();
                worker.RequestSenseProtection(false);
                worker.RequestClearProtection();
                Apply(1, 1, true, 3);
                Check(Math.Abs(state.V - 1) < 0.05, "output is back without it");

                Console.WriteLine("Waveform");
                int received;
                double[] wave = Acquire(SenseModeEnum.VOLTAGE, TriggerSlopeEnum.Immediate, 1024, 1e-4, 1, out received);
                Check(received == 1 && wave.Length == 1024 && Math.Abs(wave.Average() - 1) < 0.05, $"voltage: {wave.Length} points");
                CheckErrors("Voltage waveform");
                wave = Acquire(SenseModeEnum.CURRENT, TriggerSlopeEnum.Immediate, 1024, 1e-4, 2, out received);
                Check(received == 2 && wave.Length == 1024 && Math.Abs(wave.Average()) < 0.02, $"current: {received} segments of {wave.Length} points");
                CheckErrors("Current waveform");
                Acquire(SenseModeEnum.VOLTAGE, TriggerSlopeEnum.Positive, 1024, 1e-4, 1, out received);
                Check(received == 0, "stopped while waiting for the trigger");
                CheckErrors("Stopped waveform");

                Console.WriteLine("Logging");
                Log(SenseModeEnum.CURRENT, 0, 3, false);
                Log(SenseModeEnum.VOLTAGE, 0.02, 3, false);
                if (details.HasDVM) Log(SenseModeEnum.DVM, 0, 3, false);
                Log(SenseModeEnum.CURRENT, 0, 2, true);
                n = states;
                Wait(() => states >= n + 2, 10);
                Check(!state.OutputEnabled1 && !state.OutputEnabled2, "Outputs off works during a log");

                Console.WriteLine("Reset");
                int read = detailsRead;
                worker.ExecuteResetInstrument();
                Check(Wait(() => detailsRead > read, 20), "settings read again");
                CheckErrors("Reset");
                wave = Acquire(SenseModeEnum.VOLTAGE, TriggerSlopeEnum.Immediate, 256, 1e-4, 1, out received);
                Check(wave.Length == 256, "waveform after a reset");
                CheckErrors("Waveform after a reset");

                if (dump != null)
                {
                    Console.WriteLine("Firmware");
                    string file = Path.GetTempFileName();
                    File.Delete(file);
                    DateTime start = DateTime.Now;
                    worker.StopAcquireRequested = false;
                    worker.RequestDLFirmware(file);
                    Wait(() => File.Exists(file) && new FileInfo(file).Length == 0x40000 || errors.Count > 0, 540);
                    Thread.Sleep(200);
                    CheckErrors("Firmware download");
                    if (File.Exists(file))
                    {
                        byte[] a = File.ReadAllBytes(file), b = File.ReadAllBytes(dump);
                        int different = 0, first = -1;
                        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
                        {
                            if (a[i] == b[i]) continue;
                            if (first < 0) first = i;
                            different++;
                        }
                        Check(different == 0 && a.Length == b.Length, $"{a.Length} bytes in {(DateTime.Now - start).TotalSeconds:F0} s, {different} different from the dump" + (first < 0 ? "" : $", first at {first:X}"));
                        if (different == 0) File.Delete(file);
                        else Console.WriteLine("         kept in " + file);
                    }
                    else Check(false, "firmware saved");
                }
            }
            finally
            {
                worker.RequestOutputsOff();
                int read = detailsRead;
                Check(Wait(() => detailsRead > read && !details.Enabled1 && !details.Enabled2, 20), "outputs off at the end");
                worker.RequestShutdown();
                Check(thread.Join(10000), "worker ends");
            }
            Console.WriteLine(failed == 0 ? "ALL OK" : failed + " FAILED");
            return failed;
        }
    }
}
