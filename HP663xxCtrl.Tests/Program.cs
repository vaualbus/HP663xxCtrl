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

            public TestWorker(string idn) : base("fake")
            {
                Fake = new FakeInstrument(idn);
                refreshDelay_ms = 50;
                ErrorOccurred += (s, e) => { lock (Errors) Errors.Add(e); };
                StateChanged += (s, e) => { LastState = e; lock (States) States.Add(e.State); };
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

        static void Check(bool ok, string what)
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
            vm.V1 = v;
            vm.I1 = 0.5;
            vm.OVPLevel = level;
            int start = w.Fake.Commands().Length;
            w.RequestProgram(vm.BuildProgram(en1, en2, false, ovp));
            w.RequestErrors(); // marks the end
            Wait(() => Find(w.Fake.Commands(), "SYST:ERR?", start) >= 0, "Apply finished");
            string[] all = w.Fake.Commands();
            int end = Find(all, "SYST:ERR?", start);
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
            Check(!MainWindowVm.StatusText1(state).Contains("TRIPPED"), "OVP enabled is not a trip");
            state.Flags.OVP = true;
            Check(MainWindowVm.StatusText1(state).Contains("TRIPPED: OVP"), "OVP trip shown");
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
            w.SetDisplayState(DisplayState.OFF);
            WaitFor(w, "DISP:STATE OFF", "display off means off");
            w.Stop();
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

        [STAThread]
        static int Main()
        {
            TestStatusText();
            TestApply();
            TestResetAndAcquire();
            TestLogging();
            TestErrors();
            TestOtherModels();
            TestFirmware();
            Console.WriteLine(failed == 0 ? "ALL OK" : failed + " FAILED");
            return failed;
        }
    }
}
