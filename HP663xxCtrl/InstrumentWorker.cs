using Ivi.Visa;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace HP663xxCtrl 
{
    public class InstrumentWorker 
    {

        //
        // Private Types
        //
        private enum CommandEnum
        {
            IRange,
            Acquire,
            Program,
            ClearProtection,
            Log,
            SetACDCDetector,
            DLFirmware,
            SendTextToDisplay,
            ClearDisplay,
            SetDisplayState,
            SetMeasureWindow,
            SetOutputComp,
            ProgramOp,
            ResetInstrument,
            ReadProgramDetails,
            GetErrors,
            OutputsOff,
            SetSenseProtection,
            Histogram
        }
        private struct Command
        {
            public CommandEnum cmd;
            public object arg1;
            public object arg2;
        }

        //
        // Public Types
        //
        public struct AcquireDetails
        {
            public int NumPoints;
            public double Interval;
            public SenseModeEnum SenseMode;
            public double Level;
            public double TriggerHysteresis;
            public TriggerSlopeEnum triggerEdge;
            public int SegmentCount;
            public int SampleOffset;
            public MeasWindowType windowType;
            public OutputEnum SelectedChannel;
        }
        public enum StateEnum
        {
            Disconnected,
            Connected,
            ConnectionFailed,
            InitStage,
            Measuring,
            StopMeasuring
        }

        public struct StateEventData
        {
            public StateEnum State;
            public bool HasDVM;
            public bool HasOutputCompensation;
            public bool HasTwoMeasureChannels;
            public bool HasSeprateEnableChannels;
            public bool OutputsTogether;
            public int  NumOfPresetPrograms;
            public bool HasHighAlwaysComp;
            public bool HasLocalRemoteComp;
            public bool HasAcquisition;
            public bool HasSenseProtection;
            public bool HasTemperatures;
            public bool HasHistogram;
        }

        //
        // Private Fields
        //
        private IFastSMU dev = null;
        private BlockingCollection<Command> EventQueue;
        private volatile bool StopRequested = false;
        private bool HasDVM = false;
        private bool HasOutputCompensation = false;
        private bool HasTwoMeasureChannels = false;
        private bool HasSeprateEnableChannels = false;
        private DateTime LastRefresh;
        private ProgramDetails LastProgramDetails;

        // The connection is given up after this many failures in a row.
        private const int MaxFailures = 3;

        //
        // Public Fields
        //
        public volatile bool InstrumentIsConnected = false;

        public volatile uint refreshDelay_ms = 1000;
        public volatile bool StopAcquireRequested = false;
        
        public event EventHandler WorkerDone;
        public event EventHandler<MeasArray> DataAcquired;
        public event EventHandler<InstrumentState> NewState;
        public event EventHandler<string> WarningChanged; // about the running measurement, "": none
        public event EventHandler<StateEventData> StateChanged;
        public event EventHandler<ProgramDetails> ProgramDetailsReadback;
        public event EventHandler<LoggerDatapoint[]> LogerDatapointAcquired;
        public event EventHandler<Histogram> HistogramRead; // the whole count until now
        public event EventHandler<string> ErrorOccurred;  // something failed, text for the user
        public event EventHandler<string> ErrorsRead;     // answer to RequestErrors
        public event EventHandler<int> FirmwareProgress;  // percent
        public string VisaAddress { get; private set; }

        public int NumOfPresetPrograms;

        // public event EventHandler<TimeSpan> AcquisitionTimerCallback;

        //
        // Private Functions
        //
        private StateEventData GetStateData( StateEnum state )
        {
            return new StateEventData
            {
                State = state,
                HasDVM = HasDVM,
                HasOutputCompensation = HasOutputCompensation,
                HasTwoMeasureChannels = HasTwoMeasureChannels,
                HasSeprateEnableChannels = HasSeprateEnableChannels,
                NumOfPresetPrograms = NumOfPresetPrograms,
                OutputsTogether = dev != null && dev.OutputsTogether,
                HasHighAlwaysComp = dev != null && dev.HasHighAlwaysComp,
                HasLocalRemoteComp = dev != null && dev.HasLocalRemoteComp,
                HasAcquisition = dev != null && dev.HasAcquisition,
                HasSenseProtection = dev != null && dev.HasSenseProtection,
                HasTemperatures = dev != null && dev.HasTemperatures,
                HasHistogram = dev != null && dev.HasHistogram
            };
        }

        // Only the worker thread may talk to the instrument.
        private void RefreshDisplay()
        {
            LastState = dev.ReadState();
            if (NewState != null)
                NewState(this, LastState);
        }

        //
        // Readings while a measurement runs. Asking for a new reading would stop it, so
        // the value comes from its own data, and the rest from ReadStatus.
        //
        private const double LiveRefresh = 0.5; // seconds
        private readonly Stopwatch SinceLive = new Stopwatch();
        private InstrumentState LastState;
        private double PeakCurrent;  // of output 1, since the measurement started
        private bool WasLimiting;
        private double AtTop;        // percent of a histogram in the last bin
        private string Warning = "";

        private void StartLive()
        {
            PeakCurrent = 0;
            WasLimiting = false;
            AtTop = 0;
            SetWarning("");
            if (dev.HasStatusWhileMeasuring)
            {
                dev.ReadStatus(); // forget what happened before
            }
            SinceLive.Restart();
        }

        private void SetWarning(string text)
        {
            if (text != Warning && WarningChanged != null)
            {
                WarningChanged(this, text);
            }
            Warning = text;
        }

        // full: a complete reading, when there is one
        private void ShowLive(OutputEnum channel, SenseModeEnum mode, double value, double peak, bool approximate = false, InstrumentState? full = null)
        {
            SinceLive.Restart();
            InstrumentState state;
            if (dev.HasStatusWhileMeasuring)
            {
                state = dev.ReadStatus();
            }
            else
            {
                state = LastState; // the flags
                state.V = state.I = state.V2 = state.I2 = state.DVM = double.NaN;
                state.AirTemperature = state.HeatsinkTemperature = double.NaN;
            }
            WasLimiting |= state.WasLimiting;
            if (full.HasValue)
            {
                WasLimiting |= full.Value.WasLimiting;
                state = full.Value;
            }
            else if (!double.IsNaN(value))
            {
                if (mode == SenseModeEnum.DVM) state.DVM = value;
                else if (channel == OutputEnum.Output_2 && mode == SenseModeEnum.CURRENT) state.I2 = value;
                else if (channel == OutputEnum.Output_2) state.V2 = value;
                else if (mode == SenseModeEnum.CURRENT) state.I = value;
                else
                {
                    state.V = value;
                    state.RoughV = false;
                }
                state.Approximate = approximate;
            }

            // Over the range is not a current
            if (mode == SenseModeEnum.CURRENT && channel != OutputEnum.Output_2 && !double.IsNaN(peak) && !double.IsInfinity(peak))
            {
                PeakCurrent = Math.Max(PeakCurrent, peak);
                state.PeakI = PeakCurrent;
            }
            if (NewState != null)
            {
                NewState(this, state);
            }
            SetWarning(WarningText(PeakCurrent, LastProgramDetails.I1, WasLimiting, AtTop));
        }

        public static string WarningText(double peak, double limit, bool wasLimiting, double atTop)
        {
            string text = "";
            if (wasLimiting)
            {
                text = $"Output 1 reached its current limit of {limit:F2} A: its voltage may have dropped.";
            }
            else if (limit > 0 && peak >= 0.97 * limit)
            {
                text = $"Current peaks up to {peak:F2} A, and the limit is {limit:F2} A: the supply may cut the longer ones.";
            }
            if (atTop > 0)
            {
                text += (text == "" ? "" : " ") + $"{atTop:G2} % of the readings are at the top of the histogram or above it.";
            }
            return text;
        }

        private void DoSetCurrentRange(double range)
        {
            dev.SetCurrentRange(range);
            LastProgramDetails.I1Range = range;
        }

        // Saves the program memory of the instrument: 64K words of 32 bits, low byte
        // first. The processor is a TMS320C3x DSP, so PEEK addresses count words.
        private void DoDLFirmware(string filename)
        {
            const uint words = 0x10000;
            HP663xx hp = dev as HP663xx;
            if (hp == null)
            {
                throw new NotSupportedException("Firmware download only works on HP/Agilent 663xx supplies.");
            }

            byte[] image = new byte[words * 4];
            int lastPercent = -1;
            for (uint address = 0; address < words; address += 4)
            {
                if (StopRequested || StopAcquireRequested)
                {
                    return; // nothing is saved: half a dump looks like a good one
                }

                uint[] block = ReadFirmwareBlock(hp, address);
                for (int i = 0; i < 4; i++)
                {
                    BitConverter.GetBytes(block[i]).CopyTo(image, (address + i) * 4);
                }

                int percent = (int)((address + 4) * 100 / words);
                if (percent != lastPercent && FirmwareProgress != null)
                {
                    FirmwareProgress(this, percent);
                }
                lastPercent = percent;
            }
            File.WriteAllBytes(filename, image);
        }

        private uint[] ReadFirmwareBlock(HP663xx hp, uint address)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return hp.GetFirmwareWord(address);
                }
                catch (Exception ex)
                {
                    if (attempt == 3)
                    {
                        throw new IOException("Firmware download failed at address " + address.ToString("X4") + ": " + ex.Message, ex);
                    }
                    dev.Recover();
                }
            }
        }

        private void DoOutputsOff()
        {
            StopAcquireRequested = false;
            try
            {
                dev.EnableOutput(OutputEnum.Output_1, false);
            }
            finally
            {
                if (dev.HasOutput2)
                {
                    dev.EnableOutput(OutputEnum.Output_2, false);
                }
            }
            ReadProgramDetails();
        }

        private void DoClearProtection()
        {
            dev.ClearProtection();
        }
        private void DoACDCDetector(CurrentDetectorEnum detector)
        {
            dev.SetCurrentDetector(detector);
            LastProgramDetails.Detector = detector;
        }

        private void DoProgram(ProgramDetails details)
        {
            //
            // Disable the output.
            //
            if (!details.Enabled1)
            {
                dev.EnableOutput(OutputEnum.Output_1, false);
            }

            if (dev.HasOutput2 && !details.Enabled2)
            {
                dev.EnableOutput(OutputEnum.Output_2, false);
            }

            //
            // The OVP level must never be below the output voltage, not even for
            // a moment, or the protection trips: lower the voltage before the
            // OVP level, but raise the OVP level before the voltage.
            //
            bool voltageFirst = details.V1 < LastProgramDetails.V1;
            if (voltageFirst)
            {
                dev.SetIV(1, details.V1, details.I1);
            }

            if (dev.HasOVP)
            {
                dev.SetOVP(details.OVP ? details.OVPVal : double.NaN);
            }

            if (!voltageFirst)
            {
                dev.SetIV(1, details.V1, details.I1);
            }

            if (details.HasOutput2)
            {
                dev.SetIV(2, details.V2, details.I2);
            }

            // After the current limit, so an old lower limit cannot trip OCP.
            dev.SetOCP(details.OCP);

            //
            // Re-enable the output.
            //
            if (details.Enabled1)
            {
                dev.EnableOutput(OutputEnum.Output_1, details.Enabled1);
            }

            if (HasSeprateEnableChannels)
            {
                if (details.Enabled2)
                {
                    dev.EnableOutput(OutputEnum.Output_2, details.Enabled2);
                }
            }

            LastRefresh = DateTime.MinValue;

            // Copy element by element to keep old value of detector, etc....
            LastProgramDetails.V1 = details.V1;
            LastProgramDetails.I1 = details.I1;
            LastProgramDetails.V2 = details.V2;
            LastProgramDetails.I2 = details.I2;
            LastProgramDetails.OVP = details.OVP;
            LastProgramDetails.OVPVal = details.OVPVal;
            LastProgramDetails.Enabled1 = details.Enabled1;
            LastProgramDetails.Enabled2 = details.Enabled2;
            LastProgramDetails.OCP = details.OCP;
        }

        // Must set StopAcquireRequested to false before starting acquisition
        private void DoMeasure(AcquireDetails arg)
        {
            if (StateChanged != null)
            {
                StateChanged(this, GetStateData(StateEnum.Measuring));
            }

            StartLive();
            int remaining = arg.SegmentCount;
            while (remaining > 0 && !StopRequested && !StopAcquireRequested)
            { 
                int count = 0;
                if (arg.triggerEdge == TriggerSlopeEnum.Immediate)
                {
                    count = 1;
                }
                else
                {
                    // The 663xx keep 4096 points, and accept a trigger count up to 100
                    count = Math.Min(100, Math.Min(remaining, 4096 / arg.NumPoints));
                }

                dev.StartMeasure(
                    channel: arg.SelectedChannel,
                    mode: arg.SenseMode,
                    numPoints: arg.NumPoints,
                    interval: arg.Interval,
                    triggerEdge: arg.triggerEdge,
                    level: arg.Level,
                    hysteresis: arg.TriggerHysteresis,
                    triggerCount: count,
                    triggerOffset: arg.SampleOffset,
                    windowType: arg.windowType);

                while (!dev.IsMeasurementFinished() && !StopAcquireRequested && !StopRequested)
                {
                    Thread.Sleep(70);
                    if (SinceLive.Elapsed.TotalSeconds >= LiveRefresh)
                    {
                        ShowLive(arg.SelectedChannel, arg.SenseMode, double.NaN, double.NaN); // no data until the end
                    }
                }

                if (StopAcquireRequested || StopRequested)
                {
                    dev.AbortMeasurement();
                    break;
                }

                var data = dev.EndMeasure(channel: arg.SelectedChannel, mode: arg.SenseMode, triggerCount: count);
                if (DataAcquired != null)
                {
                    DataAcquired(this, data);
                }
                double top = double.NegativeInfinity;
                foreach (double[] segment in data.Data)
                {
                    foreach (double x in segment)
                    {
                        if (!double.IsInfinity(x)) top = Math.Max(top, x);
                    }
                }
                ShowLive(arg.SelectedChannel, arg.SenseMode, double.NaN, top, false, data.InstrState);

                remaining -= count;
            }

            // Some instruments switch the output on to measure: put it back.
            dev.RestoreOutState(arg.SelectedChannel);
            MeasurementEnded();
        }

        private void MeasurementEnded()
        {
            // Clear the request here, or the next command that checks it would do nothing.
            StopAcquireRequested = false;
            if (StateChanged != null)
            {
                StateChanged(this, GetStateData(StateEnum.Connected));
            }
        }

        private void DoLog(OutputEnum channel, SenseModeEnum mode, double interval = 0)
        {
            if (StateChanged != null)
            {
                StateChanged(this, GetStateData(StateEnum.Measuring));
            }

            StartLive();
            dev.StartLogging(channel, mode, interval);

            double peak = double.NaN; // since the last time shown
            LoggerDatapoint last = new LoggerDatapoint();
            last.Mean = double.NaN;
            while (!StopRequested && !StopAcquireRequested)
            {
                var data = dev.EndLogging(channel, mode);
                foreach (LoggerDatapoint point in data)
                {
                    last = point;
                    double high = double.IsNaN(point.Max) ? point.Mean : point.Max;
                    if (!double.IsInfinity(high) && !(high <= peak)) peak = high;
                }
                if (SinceLive.Elapsed.TotalSeconds >= LiveRefresh || last.InstrState.HasValue)
                {
                    ShowLive(channel, mode, last.Mean, peak, false, last.InstrState);
                    peak = double.NaN;
                    last.InstrState = null; // shown
                }
                if (LogerDatapointAcquired != null && data.Length > 0)
                {
                    // Fire once per batch (instead of once per point) so the UI only
                    // has to redraw the graph once per batch, not once per point.
                    LogerDatapointAcquired(this, data);
                }
            }

            if (StateChanged != null)
            {
                StateChanged(this, GetStateData(StateEnum.StopMeasuring));
            }

            // The instrument keeps logging by itself until it is told to stop.
            dev.AbortMeasurement();

            // Some instruments switch the output on to measure: put it back.
            dev.RestoreOutState(channel);
            MeasurementEnded();
        }

        public struct HistogramDetails
        {
            public SenseModeEnum SenseMode;
            public double Interval; // 0: the shortest
            public int Bins;
            public double Low, High; // both 0: the whole range
        }

        private const double HistogramRefresh = 0.5; // seconds

        private void DoHistogram(HistogramDetails details)
        {
            if (StateChanged != null)
            {
                StateChanged(this, GetStateData(StateEnum.Measuring));
            }

            StartLive();
            dev.StartHistogram(details.SenseMode, details.Interval, details.Bins, details.Low, details.High);
            Histogram before = null;

            // Nothing else may be measured now: the instrument would stop counting.
            var sinceRead = Stopwatch.StartNew();
            while (!StopRequested && !StopAcquireRequested)
            {
                Thread.Sleep(50);
                if (sinceRead.Elapsed.TotalSeconds < HistogramRefresh)
                {
                    continue;
                }
                sinceRead.Restart();
                Histogram histogram = dev.ReadHistogram();
                if (HistogramRead != null)
                {
                    HistogramRead(this, histogram);
                }

                double mean, top;
                histogram.Since(before, out mean, out top);
                before = histogram;
                AtTop = histogram.Percent()[histogram.Counts.Length - 1];
                ShowLive(OutputEnum.Output_1, details.SenseMode, mean, top, true);
            }

            // It counts by itself until it is told to stop.
            dev.AbortMeasurement();
            MeasurementEnded();
        }

        //
        // Public functions
        //
        public InstrumentWorker(string address)
        {
            this.VisaAddress = address;
            EventQueue = new BlockingCollection<Command>(new ConcurrentQueue<Command>());
        }
        public void RequestIRange(double range)
        {
            EventQueue.Add(new Command() { cmd = CommandEnum.IRange, arg1 = range });
        }

        // Must set StopAcquireRequested to false before starting acquisition
        //
        // Also, the returned AcquisitionData structure will have a blank 
        // SamplingPeriod and DataSeries
        //
        public AcquisitionData RequestAcquire(AcquireDetails details)
        {
            AcquisitionData data = new AcquisitionData();
            data.AcqDetails = details;
            data.ProgramDetails = LastProgramDetails;
            data.StartAcquisitionTime = DateTime.Now;

            if (StopAcquireRequested == true)
                return data;
            EventQueue.Add(new Command() {
                cmd = CommandEnum.Acquire,
                arg1 = details
            });
            return data;
        }
        public void RequestDLFirmware(string filename) 
        {
            EventQueue.Add(new Command() 
            {
                cmd = CommandEnum.DLFirmware,
                arg1 = filename
            });
        }

        public void RequestLog(OutputEnum channel, SenseModeEnum mode, double interval=0) 
        {
            if (StopAcquireRequested == true)
            {
                return;
            }

            EventQueue.Add(new Command() {
                cmd = CommandEnum.Log,
                arg1 = new object[] {channel,mode,interval}
            });
        }
        public void RequestHistogram(HistogramDetails details)
        {
            if (StopAcquireRequested == true)
            {
                return;
            }

            EventQueue.Add(new Command() { cmd = CommandEnum.Histogram, arg1 = details });
        }

        public void RequestProgram(ProgramDetails details) 
        {
            EventQueue.Add(new Command() {
                cmd = CommandEnum.Program,
                arg1 = details
            });
        }

        public void RequestClearProtection() 
        {
            EventQueue.Add(new Command() {
                cmd = CommandEnum.ClearProtection,
                arg1 = null
            });
        }

        public void RequestShutdown() 
        {
            StopRequested = true;
        }

        public void RequestACDCDetector(CurrentDetectorEnum detector) 
        {
            EventQueue.Add(new Command() {
                cmd = CommandEnum.SetACDCDetector,
                arg1 = detector
            });
        }

        public void SendTextToDisplay(string text)
        {
            EventQueue.Add(new Command()
            {
                cmd = CommandEnum.SendTextToDisplay,
                arg1 = text
            });
        }

        public void SetDisplayState(DisplayState state)
        {
            EventQueue.Add(new Command()
            {
                cmd = CommandEnum.SetDisplayState,
                arg1 = state
            }) ;
        }

        public void SetOutputComp(OutputCompensationEnum outComp )
        {
            EventQueue.Add(new Command()
            {
                cmd = CommandEnum.SetOutputComp,
                arg1 = outComp
            });
        }

        public void ClearDisplay()
        {
            EventQueue.Add(new Command()
            {
                cmd = CommandEnum.ClearDisplay
            });
        }

        public void SetMeasureWindowType(MeasWindowType type)
        {
            EventQueue.Add(new Command()
            {
                cmd = CommandEnum.SetMeasureWindow,
                arg1 = type
            });
        }
        public void ExecuteProgramOp(ProgramOpType type, int programID)
        {
            EventQueue.Add(new Command()
            {
                cmd = CommandEnum.ProgramOp,
                arg1 = type,
                arg2 = programID
            });
        }

        public void ExecuteResetInstrument()
        {
            EventQueue.Add(new Command()
            {
                cmd = CommandEnum.ResetInstrument,
            });
        }

        // Switches everything off now: a running measurement, log or firmware
        // download is stopped first.
        public void RequestOutputsOff()
        {
            StopAcquireRequested = true;
            EventQueue.Add(new Command() { cmd = CommandEnum.OutputsOff });
        }

        public void RequestSenseProtection(bool enabled)
        {
            EventQueue.Add(new Command() { cmd = CommandEnum.SetSenseProtection, arg1 = enabled });
        }

        public void RequestErrors()
        {
            EventQueue.Add(new Command() { cmd = CommandEnum.GetErrors });
        }

        public void RequestProgramDetails()
        {
            EventQueue.Add(new Command() { cmd = CommandEnum.ReadProgramDetails });
        }

        internal virtual IMessageBasedSession OpenSession()
        {
            return (IMessageBasedSession)GlobalResourceManager.Open(VisaAddress, AccessModes.None, 1000);
        }

        // Picks the driver for whatever answers at the address
        internal static IFastSMU CreateDriver(IMessageBasedSession visaDev)
        {
            IFastSMU driver;
            visaDev.Clear();


            visaDev.FormattedIO.WriteLine("*IDN?");
            string idn = visaDev.FormattedIO.ReadLine();
            if (K2304.SupportsIDN(idn))
            {
                driver = new K2304(visaDev);
            }
            else if (HP663xx.SupportsIDN(idn))
            {
                driver = new HP663xx(visaDev);
            }
            else if (B296x.SupportsIDN(idn))
            {
                driver = new B296x(visaDev);

                // Copied from example code.
                visaDev.TerminationCharacter = 10;
                visaDev.TerminationCharacterEnabled = true;
            }
            else
                throw new Exception("unsupported device");
            return driver;
        }

        public void ThreadMain()
        {
            // have to open the device to find the ID 
            IMessageBasedSession visaDev = null;
            InstrumentLock inUse = null;
            string connectError = "";
            try
            {
                if (VisaAddress == SimulatedSupply.Address)
                {
                    dev = new SimulatedSupply();
                }
                else
                {
                    inUse = new InstrumentLock(VisaAddress, 2000);
                    visaDev = OpenSession();
                    dev = CreateDriver(visaDev);
                }

                if (dev != null)
                {
                    InstrumentIsConnected = true;

                    HasDVM = dev.HasDVM;
                    HasOutputCompensation = dev.HasOutputComp;
                    HasTwoMeasureChannels = dev.HasTwoMeasureChannels;
                    HasSeprateEnableChannels = dev.HasOutput2;
                    NumOfPresetPrograms = dev.NumOfPresets;
                }
                else
                {
                    throw new Exception("Cannot create isntrument!");
                }
            }
            catch (Exception ex)
            {
                // Release the port, or the next attempt finds it busy.
                try { if (visaDev != null) visaDev.Dispose(); } catch { }
                connectError = ex.Message;

                // Cannot connect to instruments.
                Debug.WriteLine($"ERROR: Cannot connect to instruments: {VisaAddress}!");

                if (StateChanged != null)
                {
                    HasDVM = false;
                    HasOutputCompensation = false;
                    HasTwoMeasureChannels = false;
                    HasSeprateEnableChannels = false;
                    StateChanged(this, GetStateData(StateEnum.ConnectionFailed));
                }
                ReportError(connectError);
            }

            // Send init state 
            if (InstrumentIsConnected)
            {
                // First thing to do, before anything the user can ask for.
                RequestProgramDetails();

                if (StateChanged != null)
                {
                    StateChanged(this, GetStateData(StateEnum.Connected));
                }

                RunCommands();

                try { dev.Close(); } catch (Exception ex) { ReportError(ex.Message); }
                InstrumentIsConnected = false;
            }
            if (inUse != null) inUse.Dispose();

            if (StateChanged != null)
            {
                StateChanged(this, GetStateData(StateEnum.Disconnected));
            }

            if (WorkerDone != null)
            {
                WorkerDone.Invoke(this, null);
            }
        }   

        // Runs commands and refreshes the readings until shutdown is requested or
        // the instrument stops answering.
        private void RunCommands()
        {
            int failures = 0;
            while (!StopRequested && failures < MaxFailures)
            {
                CommandEnum? running = null;
                try
                {
                    Command cmd;
                    int timeout = (int)LastRefresh.AddMilliseconds(refreshDelay_ms).Subtract(DateTime.Now).TotalMilliseconds;
                    while (!StopRequested && EventQueue.TryTake(out cmd, timeout < 10 ? 30 : timeout))
                    {
                        running = cmd.cmd;
                        Execute(cmd);
                        CheckRefused(cmd.cmd);
                        running = null;
                    }
                    if (!StopRequested)
                    {
                        RefreshDisplay();
                    }
                    failures = 0;
                }
                catch (Exception ex)
                {
                    ReportError((running.HasValue ? running.Value.ToString() : "Refresh") + ": " + ex.Message);

                    // "Not supported" and file errors say nothing about the connection.
                    if (!(ex is NotSupportedException || ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException))
                    {
                        failures++;
                    }
                    bool measuring = running == CommandEnum.Acquire || running == CommandEnum.Log || running == CommandEnum.Histogram;
                    try
                    {
                        dev.Recover();
                        if (measuring)
                        {
                            dev.RestoreOutState(OutputEnum.Output_None);
                        }
                    }
                    catch (Exception ex2) { Debug.WriteLine(ex2.Message); }

                    if (measuring)
                    {
                        MeasurementEnded();
                    }
                }
                LastRefresh = DateTime.Now;
            }

            if (failures >= MaxFailures)
            {
                ReportError("The instrument stopped answering, disconnected.");
            }
        }

        // An instrument does not answer a setting it refuses, it only keeps an error
        // to be read, and the old value.
        private void CheckRefused(CommandEnum cmd)
        {
            switch (cmd)
            {
                case CommandEnum.IRange:
                case CommandEnum.Program:
                case CommandEnum.ClearProtection:
                case CommandEnum.SetACDCDetector:
                case CommandEnum.SendTextToDisplay:
                case CommandEnum.ClearDisplay:
                case CommandEnum.SetDisplayState:
                case CommandEnum.SetMeasureWindow:
                case CommandEnum.SetOutputComp:
                case CommandEnum.ProgramOp:
                case CommandEnum.SetSenseProtection:
                    string errors = dev.GetNewErrors();
                    if (errors != "")
                    {
                        ReportError(cmd + ": refused by the instrument: " + errors);
                        // The order of the next Apply depends on the real settings
                        LastProgramDetails = dev.ReadProgramDetails();
                    }
                    break;
            }
        }

        private void ReportError(string text)
        {
            Debug.WriteLine("ERROR: " + text);
            if (ErrorOccurred != null)
            {
                ErrorOccurred(this, text);
            }
        }

        private void Execute(Command cmd)
        {
            switch (cmd.cmd)
            {
                case CommandEnum.IRange:
                    DoSetCurrentRange((double)cmd.arg1);
                    break;
                case CommandEnum.Acquire:
                    DoMeasure((AcquireDetails)cmd.arg1);
                    break;
                case CommandEnum.Log:
                    var args = (object[])cmd.arg1;
                    DoLog((OutputEnum)args[0], (SenseModeEnum)args[1], (double)args[2]);
                    break;
                case CommandEnum.Histogram:
                    DoHistogram((HistogramDetails)cmd.arg1);
                    break;
                case CommandEnum.Program:
                    DoProgram((ProgramDetails)cmd.arg1);
                    break;
                case CommandEnum.ClearProtection:
                    DoClearProtection();
                    break;
                case CommandEnum.SetACDCDetector:
                    DoACDCDetector((CurrentDetectorEnum)cmd.arg1);
                    break;
                case CommandEnum.DLFirmware:
                    DoDLFirmware((string)cmd.arg1);
                    break;
                case CommandEnum.SendTextToDisplay:
                    dev.SetDisplayText((string)cmd.arg1);
                    break;
                case CommandEnum.ClearDisplay:
                    dev.SetDisplayText("", true);
                    break;
                case CommandEnum.SetDisplayState:
                    dev.SetDisplayState((DisplayState)cmd.arg1);
                    break;
                case CommandEnum.SetMeasureWindow:
                    dev.SetMeasureWindowType((MeasWindowType)cmd.arg1);
                    break;
                case CommandEnum.SetOutputComp:
                    dev.SetOutputCompensation((OutputCompensationEnum)cmd.arg1);
                    break;
                case CommandEnum.ResetInstrument:
                    dev.Reset();
                    Thread.Sleep(500); // time to set up
                    ReadProgramDetails();
                    break;
                case CommandEnum.ProgramOp:
                    dev.ProgramOp((ProgramOpType)cmd.arg1, (int)cmd.arg2);
                    if ((ProgramOpType)cmd.arg1 == ProgramOpType.Program_Op_Recall)
                    {
                        Thread.Sleep(500); // time to set up
                        ReadProgramDetails();
                    }
                    break;
                case CommandEnum.SetSenseProtection:
                    dev.SetSenseProtection((bool)cmd.arg1);
                    LastProgramDetails.SenseProtection = (bool)cmd.arg1;
                    break;
                case CommandEnum.OutputsOff:
                    DoOutputsOff();
                    break;
                case CommandEnum.ReadProgramDetails:
                    ReadProgramDetails();
                    break;
                case CommandEnum.GetErrors:
                    string errors = dev.GetSystemErrorStr();
                    if (ErrorsRead != null)
                    {
                        ErrorsRead(this, errors);
                    }
                    break;
                default:
                    throw new NotSupportedException("Unhandled command in InstrumentWorker");
            }
        }

        private void ReadProgramDetails()
        {
            LastProgramDetails = dev.ReadProgramDetails();
            if (ProgramDetailsReadback != null)
            {
                ProgramDetailsReadback(this, LastProgramDetails);
            }
        }
    }
}
