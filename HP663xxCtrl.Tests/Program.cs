using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using Ivi.Visa;

namespace HP663xxCtrl.Tests
{
    // Runs the real worker thread and drivers on a fake instrument and checks the
    // commands they send. Returns the number of failed checks.
    static class Program
    {
        const string A66319D = "HEWLETT-PACKARD,66319D,0,A.03.01";
        const string A66319D_NoDLog = "HEWLETT-PACKARD,66319D,0,A.02.01";
        const string A66309D = "HEWLETT-PACKARD,66309D,0,A.02.03";
        const string A66321D = "HEWLETT-PACKARD,66321D,0,A.03.01";
        const string K2304A = "KEITHLEY INSTRUMENTS INC.,MODEL 2304A,0,A01";
        const string B2962A = "Keysight Technologies,B2962A,0,1.0";
        const string B2961A = "Keysight Technologies,B2961A,0,1.0";

        static int failed;

        class TestWorker : InstrumentWorker
        {
            public FakeInstrument Fake;
            public Thread Thread;
            public List<string> Errors = new List<string>();
            public List<StateEnum> States = new List<StateEnum>();
            public StateEventData LastState;
            public int DetailsRead;
            private int newStates;
            public int NewStates() { return newStates; }

            public TestWorker(string idn) : base("fake " + Guid.NewGuid()) // several test programs may run at once
            {
                Fake = new FakeInstrument(idn);
                refreshDelay_ms = 50;
                ErrorOccurred += (s, e) => { lock (Errors) Errors.Add(e); };
                StateChanged += (s, e) => { LastState = e; lock (States) States.Add(e.State); };
                NewState += (s, e) => newStates++;
                ProgramDetailsReadback += (s, e) => DetailsRead++;
            }

            internal override IMessageBasedSession OpenSession() { return Fake.Session; }

            public TestWorker Start()
            {
                Thread = new Thread(ThreadMain);
                Thread.IsBackground = true;
                Thread.Start();
                Wait(() => DetailsRead > 0, "settings read after connecting");
                return this;
            }

            public void Stop()
            {
                RequestShutdown();
                Check(Thread.Join(5000), "worker ends");
                Check(!Fake.OverlapSeen, "only one thread talks to the instrument");
                Check(Fake.Disposed, "session closed");
            }

            public int Count(StateEnum state)
            {
                int n = 0;
                lock (States) foreach (StateEnum s in States) if (s == state) n++;
                return n;
            }
        }

        internal static void Check(bool ok, string what)
        {
            if (!ok) failed++;
            Console.WriteLine((ok ? "   ok    " : "   FAIL  ") + what);
        }

        static void Wait(Func<bool> condition, string what)
        {
            for (int i = 0; i < 500 && !condition(); i++) Thread.Sleep(10);
            Check(condition(), what);
        }

        static int Find(string[] log, string text, int from = 0)
        {
            for (int i = from; i < log.Length; i++) if (log[i].Contains(text)) return i;
            return -1;
        }

        static void WaitFor(TestWorker w, string command, string what)
        {
            Wait(() => Find(w.Fake.Commands(), command) >= 0, what);
        }

        // Apply, from the values in the window to the commands on the bus
        static string[] Apply(TestWorker w, double v, bool en1, bool en2, bool ovp, double level, bool twoOutputs)
        {
            var vm = new MainWindowVm();
            vm.HasChannel2 = twoOutputs;
            vm.OutputsTogether = w.LastState.OutputsTogether;
            vm.V1 = v;
            vm.I1 = 0.5;
            vm.OVPLevel = level;
            int start = w.Fake.Commands().Length;
            w.RequestProgram(vm.BuildProgram(en1, en2, false, ovp));
            w.RequestErrors(); // marks the end
            Wait(() => Find(w.Fake.Commands(), "SYSTem:ERRor?", start) >= 0, "Apply finished");
            string[] all = w.Fake.Commands();
            int end = Find(all, "SYSTem:ERRor?", start);
            var part = new string[end - start];
            Array.Copy(all, start, part, 0, part.Length);
            return part;
        }

        static void TestApply()
        {
            foreach (string idn in new[] { A66321D, K2304A, B2961A })
            {
                Console.WriteLine("Apply on one output: " + idn);
                TestWorker w = new TestWorker(idn).Start();
                string[] log = Apply(w, 4, true, false, false, 0, false);
                Check(Find(log, "OFF") < 0 || !log[Find(log, "OFF")].StartsWith("OUTPUT"), "output is not switched off");
                Check(Find(log, "OUTPUT ON") >= 0, "output is on");
                w.Stop();
            }

            Console.WriteLine("Apply on 66319D");
            TestWorker d = new TestWorker(A66319D).Start();
            string[] up = Apply(d, 12, true, false, true, 14, true);
            Check(Find(up, "VOLTAGE:PROTECTION 14") >= 0, "OVP level sent");
            Check(Find(up, "PROTection:STATe ON") >= 0 && Find(up, "PROTection:STATe OFF") < 0, "OVP on");
            Check(Find(up, "VOLTAGE:PROTECTION 14") < Find(up, "VOLT 12"), "going up: OVP level before voltage");
            Check(Find(up, "OUTPUT2 OFF") >= 0, "output 2 off");
            string[] down = Apply(d, 4, true, true, true, 5, true);
            Check(Find(down, "VOLT 4") < Find(down, "VOLTAGE:PROTECTION 5"), "going down: voltage before OVP level");
            Check(Find(down, "OUTPUT2 ON") >= 0, "output 2 on");
            string[] off = Apply(d, 4, true, true, false, 5, true);
            Check(Find(off, "PROTection:STATe OFF") >= 0, "OVP off when not ticked");
            d.Stop();
        }

        static void TestStatusText()
        {
            Console.WriteLine("Status text");
            var state = new InstrumentState();
            state.OVP = true;
            Check(MainWindowVm.StatusText1(state) == "OFF", "OVP enabled is not a trip");
            state.OutputEnabled1 = true;
            state.Flags.CV = true;
            Check(MainWindowVm.StatusText1(state) == "ON  CV", "constant voltage shown");
            state.Flags.OVP = true;
            Check(MainWindowVm.StatusText1(state).Contains("TRIPPED: OVP"), "OVP trip shown");
            state.Flags.OVP = false;
            state.Flags.OpenSenseLead = true;
            Check(MainWindowVm.StatusText1(state).Contains("TRIPPED: OPEN SENSE"), "open sense lead shown");
            state.OutputEnabled2 = true;
            Check(MainWindowVm.StatusText2(state).StartsWith("OFF"), "output 2 is off when output 1 trips");
            state.Flags.OCP2 = true;
            Check(MainWindowVm.StatusText2(state).Contains("TRIPPED: OCP"), "output 2 OCP trip shown");
        }

        static InstrumentWorker.AcquireDetails Acquisition(TriggerSlopeEnum edge)
        {
            var details = new InstrumentWorker.AcquireDetails();
            details.NumPoints = 4;
            details.Interval = 1e-4;
            details.SenseMode = SenseModeEnum.CURRENT;
            details.SegmentCount = 1;
            details.triggerEdge = edge;
            details.SelectedChannel = OutputEnum.Output_1;
            return details;
        }

        static void TestResetAndAcquire()
        {
            Console.WriteLine("Acquire after Reset");
            TestWorker w = new TestWorker(A66319D).Start();
            int points = 0;
            w.DataAcquired += (s, e) => points = e.Data[0].Length;
            w.ExecuteResetInstrument();
            w.RequestAcquire(Acquisition(TriggerSlopeEnum.Immediate));
            Wait(() => points == 4, "data received");
            Check(w.DetailsRead == 2, "settings read again after Reset");
            Check(w.Errors.Count == 0, "no errors");
            w.Stop();
        }

        static void TestTemperatures()
        {
            Console.WriteLine("Temperatures");
            foreach (bool missing in new[] { false, true })
            {
                TestWorker w = new TestWorker(A66319D);
                w.Fake.NoTemperatures = missing;
                var state = new InstrumentState();
                int reads = 0;
                w.NewState += (s, e) => { state = e; reads++; };
                w.Start();
                Wait(() => reads > 1, "readings go on");
                Check(w.LastState.HasTemperatures == !missing, missing ? "not offered without the command" : "offered");
                Check(missing || (state.AirTemperature == 26.5625 && state.HeatsinkTemperature == 34), "air and heatsink");
                Check(w.Errors.Count == 0, "no errors");
                w.Stop();
            }
            TestWorker k = new TestWorker(K2304A).Start();
            Check(!k.LastState.HasTemperatures && Find(k.Fake.Commands(), "DIAG:TEMP") < 0, "2304A is not asked");
            k.Stop();
        }

        static void TestDvmLogging()
        {
            Console.WriteLine("Data log of the DVM");
            TestWorker w = new TestWorker(A66319D);
            w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(-1.5f, 12f));
            var log = new List<LoggerDatapoint>();
            w.LogerDatapointAcquired += (s, e) => { lock (log) log.AddRange(e); };
            w.Start();
            w.RequestLog(OutputEnum.Output_2, SenseModeEnum.DVM, 0.01); // whatever the output
            Wait(() => { lock (log) return log.Count == 2; }, "points received");
            Check(Find(w.Fake.Commands(), "CONF:DLOG DVM,1,ACDC,0.01,1024,IMM") >= 0, "command");
            Check(log[0].Mean == -1.5 && log[0].Min == -1.625 && log[0].Max == -1.25 && log[1].Mean == 12, "minimum, mean and maximum, also below zero");
            w.StopAcquireRequested = true;
            w.Stop();

            Console.WriteLine("No DVM");
            w = new TestWorker("HEWLETT-PACKARD,66319B,0,A.03.01").Start();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.DVM, 0);
            Wait(() => w.Errors.Count == 1 && w.Errors[0].Contains("DVM"), "says so");
            w.Stop();

            Console.WriteLine("Interval over 1 s");
            w = new TestWorker(A66319D);
            w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(1f, 2f, 3f, 5f));
            w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(6f, 7f, 8f));
            var slow = new List<LoggerDatapoint>();
            w.LogerDatapointAcquired += (s, e) => { lock (slow) slow.AddRange(e); };
            w.Start();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.DVM, 2.5);
            Wait(() => { lock (slow) return slow.Count == 2; }, "seven points of the instrument make two");
            Check(Find(w.Fake.Commands(), "CONF:DLOG DVM,1,ACDC,0.833333333333333,1024,IMM") >= 0, "three points for each interval");
            Check(slow[0].Mean == 2 && slow[0].Min == 0.875 && slow[0].Max == 3.25, "first point");
            Check(Math.Abs(slow[1].Mean - 6) < 1e-9 && Math.Abs(slow[1].t - 2.5) < 1e-6, "second point, across two blocks, at " + slow[1].t + " s");
            w.StopAcquireRequested = true;
            w.Stop();

            Console.WriteLine("Interval without data log firmware");
            w = new TestWorker(A66309D);
            var old = new List<LoggerDatapoint>();
            w.LogerDatapointAcquired += (s, e) => { lock (old) old.AddRange(e); };
            w.Start();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.DVM, 0.2);
            Wait(() => { lock (old) return old.Count >= 5; }, "points received");
            double period = (old[4].t - old[0].t) / 4;
            Check(period > 0.18 && period < 0.25, "interval kept: " + period.ToString("F3") + " s");
            w.StopAcquireRequested = true;
            w.Stop();
        }

        static void TestLogging()
        {
            Console.WriteLine("Logging without data log firmware");
            TestWorker w = new TestWorker(A66319D_NoDLog).Start();
            int batches = 0;
            w.LogerDatapointAcquired += (s, e) => batches++;
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.DVM, 0);
            Wait(() => batches > 2, "points received");
            Check(Find(w.Fake.Commands(), "SENSe:SWEEP:POINTS 2048;TINTerval 4.68E-05;OFFSET:POINTS 0") >= 0, "sweep command");
            Check(Find(w.Fake.Commands(), "MEAS:DVM?;:FETCH:DVM:ACDC?") >= 0, "DVM query");
            int start = w.Fake.Commands().Length;
            int connected = w.Count(InstrumentWorker.StateEnum.Connected);
            w.StopAcquireRequested = true;
            Wait(() => w.Count(InstrumentWorker.StateEnum.Connected) > connected, "back to connected after stop");
            Check(Find(w.Fake.Commands(), "ABORT;*OPC?", start) >= 0, "abort sent");
            Check(!w.StopAcquireRequested, "stop request cleared");
            w.Stop();

            foreach (string idn in new[] { A66319D, A66319D_NoDLog })
            {
                Console.WriteLine("Logging output 2: " + idn);
                w = new TestWorker(idn).Start();
                var points = new List<LoggerDatapoint>();
                w.LogerDatapointAcquired += (s, e) => { lock (points) points.AddRange(e); };
                start = w.Fake.Commands().Length;
                w.RequestLog(OutputEnum.Output_2, SenseModeEnum.CURRENT, 0.05);
                Wait(() => { lock (points) return points.Count >= 10; }, "points received");
                w.StopAcquireRequested = true;
                w.Stop();
                Check(points.TrueForAll(p => p.Mean == 0.5), "the current is the one of output 2");
                double period = (points[9].t - points[0].t) / 9;
                Check(period > 0.045 && period < 0.08, "interval kept: " + period.ToString("F3") + " s");
                Check(Find(w.Fake.Commands(), "DLOG", start) < 0, "output 1 is not logged");
            }

            Console.WriteLine("Data log of output 1 at 0.5 A");
            w = new TestWorker(A66319D);
            w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(0.5f, 0.5f));
            w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(0.75f));
            var log1 = new List<LoggerDatapoint>();
            w.LogerDatapointAcquired += (s, e) => { lock (log1) log1.AddRange(e); };
            w.Start();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0.01);
            Wait(() => { lock (log1) return log1.Count >= 3; }, "points received");
            Check(log1[0].Mean == 0.5 && log1[1].Mean == 0.5 && log1[2].Mean == 0.75, "mean");
            Check(log1[0].Min == 0.375 && log1[0].Max == 0.75, "minimum and maximum");
            w.StopAcquireRequested = true;
            w.Stop();

            Console.WriteLine("Data log over the range");
            w = new TestWorker(A66319D);
            w.Fake.SplitNewline = true;
            w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(0.5f, 9.91e37f));
            w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(0.75f));
            var log2 = new List<LoggerDatapoint>();
            w.LogerDatapointAcquired += (s, e) => { lock (log2) log2.AddRange(e); };
            w.Start();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0);
            Wait(() => { lock (log2) return log2.Count >= 3; }, "points received, the newline in a read of its own");
            Check(double.IsInfinity(log2[1].Mean) && double.IsInfinity(log2[1].Max), "9.91E+37 is not a current");
            Check(log2[0].Mean == 0.5 && log2[2].Mean == 0.75, "the other points stay");
            w.StopAcquireRequested = true;
            w.Stop();
            var pane = new ZedGraph.GraphPane(new System.Drawing.RectangleF(0, 0, 800, 500), "", "", "");
            var curve = pane.AddCurve("Mean", new double[0], new double[0], System.Drawing.Color.Red);
            foreach (LoggerDatapoint p in log2) curve.AddPoint(p.t, p.Mean);
            using (var bitmap = new System.Drawing.Bitmap(800, 500))
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap)) pane.AxisChange(graphics);
            Check(pane.YAxis.Scale.Max < 1, "the graph keeps its scale, up to " + pane.YAxis.Scale.Max);
            Check(MainWindowVm.ReadingText(log2[1].Mean, "F3") == "OVER", "shown as OVER");

            Console.WriteLine("Log settings refused");
            w = new TestWorker(A66319D).Start();
            w.Fake.RefuseDLogConfig = true;
            w.Fake.DLogConfig = "VOLT,3.07125,ACDC,0.0050076,1024,IMM"; // after power on
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0.01);
            Wait(() => w.Errors.Count == 1, "reported, instead of logging volts as current");
            w.Stop();

            Console.WriteLine("Data log, PC set to Italian");
            CultureInfo old = CultureInfo.DefaultThreadCurrentCulture;
            CultureInfo.DefaultThreadCurrentCulture = new CultureInfo("it-IT");
            w = new TestWorker(A66319D).Start();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0.01);
            WaitFor(w, "CONF:DLOG CURR,1,ACDC,0.01,1024,IMM", "interval sent with a point");
            Wait(() => w.Errors.Count > 0, "log stops when no data ever comes");
            CultureInfo.DefaultThreadCurrentCulture = old;
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0);
            WaitFor(w, "CONF:DLOG CURR,1,ACDC,0.0050076,1024,IMM", "empty interval uses the shortest");
            w.StopAcquireRequested = true;
            w.Stop();
        }

        static InstrumentWorker.HistogramDetails HistogramOf(SenseModeEnum mode, double low, double high)
        {
            var details = new InstrumentWorker.HistogramDetails();
            details.SenseMode = mode;
            details.Bins = 8;
            details.Low = low;
            details.High = high;
            return details;
        }

        static void TestHistogram()
        {
            Console.WriteLine("Histogram");
            TestWorker w = new TestWorker(A66319D).Start();
            Check(w.LastState.HasHistogram, "offered");
            Histogram read = null;
            int reads = 0;
            w.HistogramRead += (s, e) => { read = e; reads++; };
            int start = w.Fake.Commands().Length;
            w.RequestHistogram(HistogramOf(SenseModeEnum.CURRENT, 0, 0));
            Wait(() => reads >= 2, "read again and again");
            int connected = w.Count(InstrumentWorker.StateEnum.Connected);
            w.StopAcquireRequested = true;
            Wait(() => w.Count(InstrumentWorker.StateEnum.Connected) > connected, "stops");
            string[] log = w.Fake.Commands();
            int conf = Find(log, "CONF:HIST CURR,1,ACDC,1.56E-05,8,IMM,MIN,MAX", start);
            int init = Find(log, "INIT:NAME HIST", start), trigger = Find(log, "TRIG:ACQ", init), abort = Find(log, "ABORT;*OPC?", start);
            Check(conf >= 0 && conf < init && init < trigger && trigger < abort, "set, started and stopped");
            bool quiet = true;
            for (int i = init; i < abort; i++) if (log[i].Contains("MEAS")) quiet = false;
            Check(quiet, "nothing else measured in between");
            Check(read.Counts.Length == 8 && read.Counts[2] == 70000 && read.Counts[7] == 0x80000001, "counts, also over 2^31");
            Check(Math.Abs(read.Level(8) - 3.07125) < 1e-9 && read.Level(0) == 0, "levels");
            double sum = 0;
            foreach (double p in read.Percent()) sum += p;
            Check(Math.Abs(sum - 100) < 1e-9, "100 % in all");
            Check(!w.Fake.IntegerFormat, "waveforms in the usual format again");

            w.RequestHistogram(HistogramOf(SenseModeEnum.DVM, -1.5, 1.5));
            WaitFor(w, "CONF:HIST DVM,1,ACDC,1.56E-05,8,IMM,-1.5,1.5", "DVM, with limits");
            w.RequestOutputsOff();
            WaitFor(w, "OUTPUT2 OFF", "outputs off stops it");

            w.RequestHistogram(HistogramOf(SenseModeEnum.VOLTAGE, 5, 1));
            Wait(() => w.Errors.Count == 1 && w.Errors[0].Contains("below"), "limits the wrong way round");
            w.Fake.RefuseOn = "CONF:HIST";
            w.RequestHistogram(HistogramOf(SenseModeEnum.VOLTAGE, 1, 5));
            Wait(() => w.Errors.Count == 2 && w.Errors[1].Contains("-222"), "refused settings reported");
            w.Fake.RefuseOn = null;
            w.Fake.RefuseHistogramRead = true;
            w.RequestHistogram(HistogramOf(SenseModeEnum.VOLTAGE, 1, 5));
            Wait(() => w.Errors.Count == 3, "no data: reported");
            Wait(() => !w.Fake.IntegerFormat, "and the usual format is back");
            w.Stop();

            w = new TestWorker(A66319D_NoDLog).Start();
            Check(!w.LastState.HasHistogram, "not offered before A.03");
            w.Stop();
            w = new TestWorker(A66309D).Start();
            Check(!w.LastState.HasHistogram, "not offered on 66309D");
            w.Stop();

            var file = new StringWriter();
            MainWindowVm.WriteHistogram(file, read);
            string[] lines = file.ToString().Trim().Split('\n');
            Check(lines.Length == 4 + 8 && lines[6].Contains("70000"), "file");

            Console.WriteLine("Histogram of the simulator");
            var sim = new SimulatedSupply();
            sim.SetIV(1, 4, 1);
            sim.EnableOutput(OutputEnum.Output_1, true);
            sim.StartHistogram(SenseModeEnum.CURRENT, 0, 100, 0, 1);
            Thread.Sleep(600);
            Histogram h = sim.ReadHistogram();
            double idle = 0, pulse = 0;
            for (int i = 0; i < 100; i++)
            {
                if (h.Level(i) < 0.1) idle += h.Percent()[i];
                if (h.Level(i) > 0.55 && h.Level(i) < 0.65) pulse += h.Percent()[i];
            }
            Check(Math.Abs(pulse - 12.5) < 1 && Math.Abs(idle + pulse - 100) < 1e-6, $"0.6 A for {pulse:F1} % of the time, the rest idle");
            Check(h.Seconds > 0.55 && h.Seconds < 2, $"{h.Seconds:F2} s counted");
        }

        static void TestLive()
        {
            Console.WriteLine("Warning text");
            Check(InstrumentWorker.WarningText(0.6, 3.07, false, 0) == "", "none far from the limit");
            Check(InstrumentWorker.WarningText(3.05, 3.07, false, 0).Contains("peaks"), "peaks near the limit");
            Check(InstrumentWorker.WarningText(0.6, 3.07, true, 0).Contains("reached"), "limit reached");
            Check(InstrumentWorker.WarningText(0.6, 3.07, false, 0.11).Contains("top"), "readings over the histogram");

            Console.WriteLine("Readings during a data log");
            TestWorker w = new TestWorker(A66319D);
            for (int i = 0; i < 200; i++) w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(0.5f));
            var states = new List<InstrumentState>();
            string warning = "";
            w.NewState += (s, e) => { lock (states) states.Add(e); };
            w.WarningChanged += (s, e) => warning = e;
            w.Start();
            w.LogerDatapointAcquired += (s, e) => Thread.Sleep(20); // the pace of a real one
            int start = w.Fake.Commands().Length;
            lock (states) states.Clear();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0.01);
            Wait(() => Find(w.Fake.Commands(), "INIT:NAME DLOG", start) >= 0, "log started");
            lock (states) states.Clear();
            Wait(() => { lock (states) return states.Count >= 2; }, "readings go on");
            InstrumentState live;
            lock (states) live = states[1];
            Check(live.I == 0.5 && double.IsNaN(live.DVM), "current from the log, no DVM");
            Check(live.PeakI == 0.75 && live.OutputEnabled1 && live.Flags.CV, "highest current and status");
            Check(live.V == 4.96 && live.RoughV && live.AirTemperature == 26.5625, "rough voltage and temperatures meanwhile");
            Check(warning == "", "no warning yet");
            w.Fake.LimitedOnce = true;
            Wait(() => warning.Contains("reached its current limit"), "a short time in current limit gives a warning");
            int now = w.NewStates();
            Wait(() => w.NewStates() > now + 1, "more readings");
            Check(warning != "", "and the warning stays");
            string[] log = w.Fake.Commands();
            int init = Find(log, "INIT:NAME DLOG", start);
            bool quiet = true;
            for (int i = init; i < log.Length; i++) if (log[i].Contains("MEAS") || log[i].Contains("SENS:SWE") || log[i].Contains("ABORT")) quiet = false;
            Check(quiet, "nothing that would stop the log");
            w.StopAcquireRequested = true;
            int connected = w.Count(InstrumentWorker.StateEnum.Connected);
            Wait(() => w.Count(InstrumentWorker.StateEnum.Connected) > connected, "stops");
            w.RequestHistogram(HistogramOf(SenseModeEnum.VOLTAGE, 1, 5));
            Wait(() => warning == "" || !warning.Contains("reached"), "gone with the next measurement");
            w.StopAcquireRequested = true;
            w.Stop();

            Console.WriteLine("Histogram up to 7 A");
            w = new TestWorker(A66319D);
            w.Fake.CurrentRange = "3.07125";
            w.WarningChanged += (s, e) => warning = e;
            InstrumentState seen = new InstrumentState();
            w.NewState += (s, e) => { if (e.Approximate) seen = e; };
            w.Start();
            w.RequestHistogram(HistogramOf(SenseModeEnum.CURRENT, 0, 0));
            WaitFor(w, "CONF:HIST CURR,3.07125,ACDC,1.56E-05,8,IMM,0,7", "the whole 3 A range");
            Wait(() => seen.PeakI > 6, "highest current from the bins");
            Wait(() => warning.Contains("top of the histogram"), "readings in the last bin give a warning");
            w.StopAcquireRequested = true;
            w.Stop();

            w = new TestWorker(A66319D);
            w.Fake.NoRoughVoltage = true;
            for (int i = 0; i < 100; i++) w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(4));
            seen = new InstrumentState();
            w.NewState += (s, e) => { if (w.LastState.State == InstrumentWorker.StateEnum.Measuring) seen = e; };
            w.LogerDatapointAcquired += (s, e) => Thread.Sleep(20);
            w.Start();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0.01);
            Wait(() => seen.I == 4, "goes on without the voltage command");
            Check(double.IsNaN(seen.V) && !seen.RoughV && w.Errors.Count == 0, "dashes for the voltage");
            w.StopAcquireRequested = true;
            w.Stop();

            w = new TestWorker(A66319D);
            for (int i = 0; i < 100; i++) w.Fake.DLogBlocks.Enqueue(FakeInstrument.DLogBlock(5));
            seen = new InstrumentState();
            w.NewState += (s, e) => { if (w.LastState.State == InstrumentWorker.StateEnum.Measuring) seen = e; };
            w.LogerDatapointAcquired += (s, e) => Thread.Sleep(20);
            w.Start();
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.VOLTAGE, 0.01);
            Wait(() => seen.V == 5 && !seen.RoughV, "a voltage log shows its own, exact voltage");
            w.StopAcquireRequested = true;
            w.Stop();

            var a = new Histogram { Low = 0, High = 8, Counts = new uint[] { 10, 0, 0, 5, 0, 0, 0, 0 } };
            var b = new Histogram { Low = 0, High = 8, Counts = new uint[] { 10, 3, 0, 6, 0, 0, 0, 0 } };
            double mean, top;
            b.Since(a, out mean, out top);
            Check(mean == 2 && top == 3.5, "mean and top of the last readings only");
            a.Since(a, out mean, out top);
            Check(double.IsNaN(mean) && MainWindowVm.LiveText(mean, "F2", true) == "-.---", "dashes without new readings");

            foreach (string idn in new[] { K2304A, B2961A, A66309D })
            {
                w = new TestWorker(idn);
                int shown = 0;
                w.NewState += (s, e) => { if (e.PeakI.HasValue) shown++; };
                w.Start();
                w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0);
                Wait(() => shown >= 2, "readings during a log: " + idn);
                Check(w.Errors.Count == 0, "no errors");
                w.StopAcquireRequested = true;
                w.Stop();
            }
        }

        static void TestRefused()
        {
            Console.WriteLine("Settings the firmware refuses");
            TestWorker w = new TestWorker(A66319D).Start();
            w.Fake.RefuseOn = "VOLT 99";
            Apply(w, 99, true, false, false, 0, true);
            Wait(() => w.Errors.Count == 1 && w.Errors[0].Contains("-222"), "Apply out of range is reported");
            w.Fake.RefuseOn = null;
            int start = w.Fake.Commands().Length;
            w.SendTextToDisplay("it's more than nineteen characters");
            Wait(() => Find(w.Fake.Commands(), "DISP:TEXT 'its more than ninet'", start) >= 0, "text cut to what the instrument accepts");

            var details = Acquisition(TriggerSlopeEnum.Positive);
            details.SegmentCount = 150;
            w.RequestAcquire(details);
            WaitFor(w, "TRIG:ACQ:COUNT:CURR 100", "150 segments: trigger count up to 100");
            WaitFor(w, "TRIG:ACQ:COUNT:CURR 50", "then the other 50");
            details.SegmentCount = 1;
            details.SampleOffset = -4;
            int errors = w.Errors.Count;
            w.RequestAcquire(details);
            Wait(() => w.Errors.Count == errors + 1 && w.Errors[errors].Contains("offset"), "offset before the first point refused at once");
            details.SampleOffset = 0;
            w.Fake.RefuseOn = "TRIG:ACQ:LEVEL";
            start = w.Fake.Commands().Length;
            w.RequestAcquire(details);
            Wait(() => w.Errors.Count == errors + 2, "refused trigger level reported");
            Check(Find(w.Fake.Commands(), "INIT:NAME ACQ", start) < 0, "and the measurement not started");
            w.Fake.RefuseOn = null;

            w.SetMeasureWindowType(MeasWindowType.Rect);
            WaitFor(w, "SENS:WIND RECT", "window sent");
            start = w.Fake.Commands().Length;
            Wait(() => Find(w.Fake.Commands(), "SENS:SWE:OFFS:POIN 0;:SENS:WIND RECT", start) >= 0, "the readings keep the chosen window");
            w.Stop();

            Console.WriteLine("Compensation of the 66319D");
            foreach (string mode in new[] { "LLOCAL", "HREMOTE", "HLOCAL", "LREMOTE" })
            {
                var fake = new FakeInstrument(A66319D) { CompMode = mode };
                var d = new HP663xx(fake.Session);
                d.SetOutputCompensation(d.ReadProgramDetails().Compensation.Value);
                Check(Find(fake.Commands(), "OUTPUT:COMP:MODE " + mode) >= 0, mode + " read and sent back the same");
            }

            Console.WriteLine("Current range list");
            Check(MainWindowVm.RangeIndex(new double[] { 0.02, 1, 3 }, 3.07125) == 2, "3.07 A is the 3 A range");
            Check(MainWindowVm.RangeIndex(new double[] { 0.02, 1, 3 }, 1) == 1, "1 A");
            Check(MainWindowVm.RangeIndex(new double[] { 0.02, 1, 3 }, 0.02) == 0, "20 mA");
        }

        static void TestErrors()
        {
            Console.WriteLine("One timeout");
            TestWorker w = new TestWorker(A66319D).Start();
            w.Fake.FailOn = "MEAS:VOLT?";
            Wait(() => w.Errors.Count == 1, "reported");
            int count = w.Fake.Commands().Length;
            Wait(() => w.Fake.Commands().Length > count + 20, "keeps running");
            Console.WriteLine("Failed measurement");
            w.Fake.FailOn = "TINT?";
            int connected = w.Count(InstrumentWorker.StateEnum.Connected);
            w.RequestAcquire(Acquisition(TriggerSlopeEnum.Immediate));
            Wait(() => w.Count(InstrumentWorker.StateEnum.Connected) > connected, "window goes back to connected");
            Console.WriteLine("Instrument switched off");
            w.Fake.Dead = true;
            Wait(() => w.Count(InstrumentWorker.StateEnum.Disconnected) == 1, "disconnects by itself");
            w.Stop();

            Console.WriteLine("Unknown instrument");
            w = new TestWorker("ACME,1234,0,1");
            w.Thread = new Thread(w.ThreadMain);
            w.Thread.Start();
            Wait(() => w.Count(InstrumentWorker.StateEnum.ConnectionFailed) == 1, "connection refused");
            w.Stop();

            Console.WriteLine("Error queue");
            foreach (string idn in new[] { A66319D, K2304A, B2961A })
            {
                var fake = new FakeInstrument(idn);
                fake.ErrorQueue.Enqueue("-113,\"Undefined header\""); // left from before connecting
                IFastSMU driver = idn == K2304A ? new K2304(fake.Session)
                    : idn == B2961A ? (IFastSMU)new B296x(fake.Session) : new HP663xx(fake.Session);
                fake.ErrorQueue.Clear(); // the 2304A clears its queue with a command
                Check(driver.GetSystemErrorStr().StartsWith("+0,"), "no error: " + idn);
                fake.ErrorQueue.Enqueue("-113,\"Undefined header\"");
                fake.ErrorQueue.Enqueue("-222,\"Data out of range\"");
                string text = driver.GetSystemErrorStr();
                Check(text == "-113,\"Undefined header\"; -222,\"Data out of range\"", "all errors shown: " + text);
                for (int i = 0; i < 1000; i++) fake.ErrorQueue.Enqueue("-100,\"Again\"");
                driver.GetSystemErrorStr();
                Check(fake.ErrorQueue.Count > 800, "does not read errors forever");
            }
        }

        static void TestOtherModels()
        {
            Console.WriteLine("2304A");
            TestWorker w = new TestWorker(K2304A).Start();
            w.SendTextToDisplay("hello");
            w.SetMeasureWindowType(MeasWindowType.Rect);
            WaitFor(w, ":DISP:TEXT:DATA \"hello\"", "text sent");
            Check(!w.LastState.HasAcquisition, "acquisition not offered");
            Check(w.Errors.Count == 0, "no errors");
            w.Stop();

            Console.WriteLine("B2962A");
            w = new TestWorker(B2962A).Start();
            w.SetOutputComp(OutputCompensationEnum.High);
            w.SetOutputComp(OutputCompensationEnum.Low);
            w.SetMeasureWindowType(MeasWindowType.Rect);
            WaitFor(w, ":OUTP2:HCAP 0", "high capacitance mode can be switched off");
            string[] log = Apply(w, 4, true, true, false, 0, true);
            Check(Find(log, ":OUTP2:PROT:STAT 0") >= 0, "protection command");
            Check(Find(w.Fake.Commands(), ":OUT:") < 0, "no misspelled commands");
            Check(w.Errors.Count == 0, "no errors");
            w.Stop();

            Console.WriteLine("High Always compensation");
            w = new TestWorker(A66309D).Start();
            Check(w.LastState.HasHighAlwaysComp, "offered on 66309D");
            w.Stop();
            w = new TestWorker(A66319D).Start();
            Check(!w.LastState.HasHighAlwaysComp, "not offered on 66319D");
            Check(Find(w.Fake.Commands(), "SENSe:PROTection:STAT O") < 0, "connecting leaves the sense protection alone");
            w.SetDisplayState(DisplayState.OFF);
            WaitFor(w, "DISP:STATE OFF", "display off means off");
            w.Stop();
        }

        static void TestOlder66309()
        {
            foreach (string version in new[] { "A.02.02", "A.02.03", "A.02.03 with option 521", "A.02.04" })
            {
                Console.WriteLine("66309D " + version);
                bool together = version == "A.02.02" || version == "A.02.03";
                TestWorker w = new TestWorker("HEWLETT-PACKARD,66309D,0," + version.Substring(0, 7));
                w.Fake.OneOutputSwitch = together;
                var state = new InstrumentState();
                w.NewState += (s, e) => state = e;
                w.Start();
                Wait(() => w.NewStates() > 1, "readings go on");
                Check(state.OutputEnabled1 && state.OutputEnabled2 && !double.IsNaN(state.V2), "output 2 on and measured");
                Check(w.LastState.OutputsTogether == together, together ? "one switch for both" : "a switch for each output");
                Check(w.LastState.HasHighAlwaysComp == (version != "A.02.02"), "High always only from A.02.03");
                Check(!w.LastState.HasHistogram && !w.LastState.HasLocalRemoteComp, "no histogram, no four compensation modes");
                Check(Find(w.Fake.Commands(), "INST:COUP") >= 0 == !together, "outputs uncoupled only where possible");

                string[] on = Apply(w, 4, true, false, false, 0, true);
                Check(Find(on, together ? "OUTPUT ON" : "OUTPUT1 ON") >= 0, "output on");
                Check(Find(on, "OUTPUT2 OFF") >= 0 == !together, "output 2 has its own command only where possible");
                Check(Find(on, "OUTPUT OFF") < 0, "output 1 not switched off by output 2");
                Check(Find(on, "VOLT2") >= 0, "voltage of output 2 set");
                string[] off = Apply(w, 4, false, true, false, 0, true);
                Check(Find(off, together ? "OUTPUT OFF" : "OUTPUT1 OFF") >= 0 && Find(off, together ? " ON" : "OUTPUT1 ON") < 0, "output off");

                int start = w.Fake.Commands().Length;
                w.RequestOutputsOff();
                Wait(() => Find(w.Fake.Commands(), together ? "OUTPUT OFF" : "OUTPUT2 OFF", start) >= 0, "outputs off button");
                w.RequestLog(OutputEnum.Output_2, SenseModeEnum.CURRENT, 0);
                Wait(() => Find(w.Fake.Commands(), "MEAS:CURR2?", start) >= 0, "output 2 can be logged");
                w.StopAcquireRequested = true;
                Check(w.Errors.Count == 0, "no errors");
                w.Stop();
            }

            Console.WriteLine("66309D: no answer, but no error either");
            TestWorker lost = new TestWorker("HEWLETT-PACKARD,66309D,0,A.02.04");
            lost.Fake.FailOn = "OUTP2?";
            lost.Thread = new Thread(lost.ThreadMain);
            lost.Thread.IsBackground = true;
            lost.Thread.Start();
            Wait(() => lost.Count(InstrumentWorker.StateEnum.ConnectionFailed) == 1, "connection fails, nothing is guessed");
            lost.RequestShutdown();
            lost.Thread.Join(5000);

            Console.WriteLine("One switch in the window");
            var vm = new MainWindowVm();
            Check(vm.Output1Switch == "Output 1 on" && vm.HasOutput2Switch, "two switches normally");
            vm.OutputsTogether = true;
            Check(vm.Output1Switch == "Both outputs on" && !vm.HasOutput2Switch, "one for both");
            Check(vm.BuildProgram(true, false, false, false).Enabled2 && !vm.BuildProgram(false, true, false, false).Enabled2, "output 2 follows output 1");
        }

        static void Test66332()
        {
            Console.WriteLine("66332A A.01.03");
            TestWorker w = new TestWorker("HEWLETT-PACKARD,66332A,0,A.01.03");
            var state = new InstrumentState();
            var details = new ProgramDetails();
            double[] data = null;
            int points = 0;
            w.NewState += (s, e) => state = e;
            w.ProgramDetailsReadback += (s, e) => details = e;
            w.DataAcquired += (s, e) => data = e.Data[0];
            w.LogerDatapointAcquired += (s, e) => points++;
            w.Start();
            Wait(() => w.NewStates() > 1, "readings go on");
            var has = w.LastState;
            Check(has.HasAcquisition && !has.HasHistogram && !has.HasOutputCompensation && !has.HasSenseProtection, "only what it has is offered");
            Check(!details.HasOutput2 && !details.HasDVM && details.HasOVP, "one output, no DVM");
            Check(MainWindowVm.RangeIndex(details.I1Ranges, details.I1Range) == 1, "5.12 A is the 5 A range");
            Check(!double.IsNaN(state.V) && !double.IsNaN(state.HeatsinkTemperature), "voltage and temperatures");

            string[] on = Apply(w, 4, true, false, true, 5, false);
            Check(Find(on, "OUTPUT ON") >= 0 && Find(on, "VOLT 4") >= 0 && Find(on, "VOLTAGE:PROTECTION 5") >= 0, "settings sent");

            w.RequestAcquire(Acquisition(TriggerSlopeEnum.Positive));
            Wait(() => data != null, "waveform read");
            Check(data != null && data.Length == 4 && data[1] == 2 && double.IsInfinity(data[2]), "as a list of numbers, over the range marked");

            foreach (SenseModeEnum mode in new[] { SenseModeEnum.CURRENT, SenseModeEnum.VOLTAGE })
            {
                points = 0;
                w.StopAcquireRequested = false;
                w.RequestLog(OutputEnum.Output_1, mode, 0);
                Wait(() => points > 1, "log of the " + mode);
                w.StopAcquireRequested = true;
                string name = mode == SenseModeEnum.CURRENT ? "CURR" : "VOLT";
                WaitFor(w, "MEAS:" + name + "?;:FETC:" + name + ":MIN?", "all values from one measurement");
            }
            Check(Find(w.Fake.Commands(), ":MEAS:CURR:MIN") < 0, "minimum and maximum are not measured again");

            w.Fake.Questionable = 4;
            Wait(() => state.Flags.Fuse, "blown fuse seen");
            Check(MainWindowVm.StatusText1(state) == "TRIPPED: FUSE BLOWN", "and shown");
            Check(w.Fake.ErrorQueue.Count == 0, "the instrument refused nothing");
            Check(w.Errors.Count == 0, "no errors");
            foreach (string e in w.Errors) Console.WriteLine("      " + e);
            w.Stop();
        }

        static void TestOutputsOff()
        {
            Console.WriteLine("Outputs off while logging");
            TestWorker w = new TestWorker(A66319D_NoDLog).Start();
            int batches = 0;
            w.LogerDatapointAcquired += (s, e) => batches++;
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0);
            Wait(() => batches > 1, "log running");
            w.RequestOutputsOff();
            WaitFor(w, "OUTPUT2 OFF", "output 2 off");
            Check(Find(w.Fake.Commands(), "OUTPUT1 OFF") >= 0, "output 1 off");
            batches = 0;
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0);
            Wait(() => batches > 1, "logging works again");
            w.Stop();
        }

        static void TestSimulator()
        {
            Console.WriteLine("Simulated 66319D");
            var w = new InstrumentWorker(SimulatedSupply.Address);
            InstrumentState state = new InstrumentState();
            double[] data = null;
            int logged = 0;
            var errors = new List<string>();
            w.NewState += (s, e) => state = e;
            w.DataAcquired += (s, e) => data = e.Data[0];
            w.LogerDatapointAcquired += (s, e) => logged += e.Length;
            w.ErrorOccurred += (s, e) => errors.Add(e);
            var thread = new Thread(w.ThreadMain);
            thread.Start();
            var vm = new MainWindowVm();
            vm.HasChannel2 = true;
            vm.V1 = 4;
            vm.I1 = 1;
            vm.V2 = 3;
            vm.I2 = 0.1;
            w.RequestProgram(vm.BuildProgram(true, true, false, false));
            Wait(() => Math.Abs(state.V - 4) < 0.05 && Math.Abs(state.V2 - 3) < 0.05, "voltages follow the settings");
            Check(MainWindowVm.StatusText1(state) == "ON  CV", "output 1 in constant voltage");
            w.RequestAcquire(Acquisition(TriggerSlopeEnum.Positive));
            Wait(() => data != null && data.Length == 4, "waveform");
            w.RequestLog(OutputEnum.Output_1, SenseModeEnum.CURRENT, 0);
            Wait(() => logged > 10, "log");
            w.RequestOutputsOff();
            Wait(() => MainWindowVm.StatusText1(state) == "OFF" && MainWindowVm.StatusText2(state) == "OFF", "outputs off");
            Check(errors.Count == 0, "no errors");
            w.RequestShutdown();
            Check(thread.Join(5000), "worker ends");
        }

        static void TestFirmware()
        {
            Console.WriteLine("Firmware download");
            string file = Path.GetTempFileName();
            File.Delete(file);
            TestWorker w = new TestWorker(A66319D).Start();
            w.Fake.FailOn = "#H0100"; // one bad answer on the way
            w.RequestDLFirmware(file);
            Wait(() => File.Exists(file) && new FileInfo(file).Length == 0x40000, "256 KB saved");
            w.Stop();
            byte[] image = File.ReadAllBytes(file);
            bool good = true;
            for (uint i = 0; i < 0x10000; i++) if (BitConverter.ToUInt32(image, (int)i * 4) != 0x62000000 + i) good = false;
            Check(good, "every word in place");
            File.Delete(file);

            w = new TestWorker(K2304A).Start();
            w.RequestDLFirmware(file);
            Wait(() => w.Errors.Count == 1, "refused on other instruments");
            Check(!File.Exists(file), "no file left");
            w.Stop();
        }

        // Without arguments runs everything, or only the tests named, so that
        // several can run at the same time.
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "real")
                return RealInstrument.Run(args[1], args.Length > 2 ? args[2] : null);

            if (args.Length == 1 && args[0] == "trace")
            {
                CommandTrace.Run();
                return 0;
            }

            var tests = new Dictionary<string, Action>
            {
                { "status", TestStatusText },
                { "apply", TestApply },
                { "acquire", TestResetAndAcquire },
                { "logging", TestLogging },
                { "dvmlog", TestDvmLogging },
                { "temperatures", TestTemperatures },
                { "histogram", TestHistogram },
                { "live", TestLive },
                { "refused", TestRefused },
                { "errors", TestErrors },
                { "models", TestOtherModels },
                { "older66309", TestOlder66309 },
                { "model66332", Test66332 },
                { "off", TestOutputsOff },
                { "simulator", TestSimulator },
                { "firmware", TestFirmware },
                { "cli-settings", CliTests.RunSettings },
                { "cli-measuring", CliTests.RunMeasuring },
                { "cli-bus", CliTests.RunBus },
            };
            foreach (var test in tests)
            {
                if (args.Length == 0 || Array.IndexOf(args, test.Key) >= 0) test.Value();
            }
            Console.WriteLine(failed == 0 ? "ALL OK" : failed + " FAILED");
            return failed;
        }
    }
}
