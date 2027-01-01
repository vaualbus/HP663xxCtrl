using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace HP663xxCtrl
{
    // A 66319D without the hardware, to try the program with nothing connected.
    // Output 1 feeds a phone-like load: 50 mA idle and 0.6 A pulses of 0.577 ms
    // every 4.615 ms. Output 2 feeds 100 ohm.
    class SimulatedSupply : IFastSMU
    {
        public const string Address = "SIMULATOR";

        private const double PulsePeriod = 4.615e-3;
        private const double PulseWidth = 0.577e-3;
        private const double DLogPeriod = 0.01;

        private readonly Random random = new Random(1);
        private readonly Stopwatch clock = new Stopwatch();
        private readonly ProgramDetails[] presets = new ProgramDetails[4];

        private ProgramDetails set;
        private bool ovpTrip, ocpTrip;

        private int points;
        private double interval;
        private double logTime;

        public bool HasOutput2 { get { return true; } }
        public bool OutputsTogether { get { return false; } }
        public bool HasDVM { get { return true; } }
        public bool HasOVP { get { return true; } }
        public bool HasOutputComp { get { return true; } }
        public bool HasHighAlwaysComp { get { return false; } }
        public bool HasLocalRemoteComp { get { return true; } }
        public bool HasSenseProtection { get { return true; } }
        public bool HasStatusWhileMeasuring { get { return true; } }
        public bool HasTemperatures { get { return true; } }
        public bool HasAcquisition { get { return true; } }
        public bool HasHistogram { get { return true; } }
        public bool HasTwoMeasureChannels { get { return false; } }
        public int NumOfPresets { get { return presets.Length; } }

        public SimulatedSupply()
        {
            Reset();
            for (int i = 0; i < presets.Length; i++) presets[i] = set;
        }

        // Goes on with the settings of an earlier one
        public SimulatedSupply(ProgramDetails settings) : this()
        {
            set = settings;
        }

        public void Reset()
        {
            set = new ProgramDetails();
            set.ID = "SIMULATOR,66319D SIMULATED,0,A.03.01";
            set.swVersion = "A.03.01";
            set.HasOutput2 = true;
            set.HasDVM = true;
            set.HasOVP = true;
            set.OVP = true;
            set.OVPVal = 22;
            set.I1 = 0.3;
            set.I2 = 0.15;
            set.MaxV1 = 15.356;
            set.MaxI1 = 3.0712;
            set.MaxV2 = 12.25;
            set.MaxI2 = 1.52;
            set.I1Ranges = new double[] { 0.02, 1, 3 };
            set.I1Range = 3;
            set.Detector = CurrentDetectorEnum.ACDC;
            set.Compensation = OutputCompensationEnum.High;
            ClearProtection();
        }

        public void Recover() { }
        public void Close(bool goToLocal = true) { }
        public void SetOutputCompensation(OutputCompensationEnum comp) { set.Compensation = comp; }
        public void SetDisplayState(DisplayState state) { }
        public void SetDisplayText(string val, bool clearIt = false) { }
        public void SetMeasureWindowType(MeasWindowType type) { }
        public void RestoreOutState(OutputEnum selectedChannel) { }
        public void AbortMeasurement() { }
        public string GetSystemErrorStr() { return "+0,\"No error\""; }
        public string GetNewErrors() { return ""; }

        public void SetOCP(bool enabled) { set.OCP = enabled; }
        public void SetSenseProtection(bool enabled) { set.SenseProtection = enabled; }
        public void SetCurrentDetector(CurrentDetectorEnum detector) { set.Detector = detector; }
        public void SetCurrentRange(double range) { set.I1Range = range; }

        public void SetOVP(double ovp)
        {
            set.OVP = !double.IsNaN(ovp);
            if (set.OVP) set.OVPVal = ovp;
        }

        public void SetIV(int channel, double voltage, double current)
        {
            if (channel == 1)
            {
                set.V1 = voltage;
                set.I1 = current;
            }
            else
            {
                set.V2 = voltage;
                set.I2 = current;
            }
        }

        public void ClearProtection()
        {
            ovpTrip = false;
            ocpTrip = false;
        }

        public void EnableOutput(OutputEnum channel, bool enabled)
        {
            if (channel == OutputEnum.Output_1) set.Enabled1 = enabled;
            if (channel == OutputEnum.Output_2) set.Enabled2 = enabled;
        }

        public OutputEnum GetOutputState()
        {
            return (set.Enabled1 ? OutputEnum.Output_1 : OutputEnum.Output_None) |
                   (set.Enabled2 ? OutputEnum.Output_2 : OutputEnum.Output_None);
        }

        public ProgramDetails ReadProgramDetails() { return set; }

        public void ProgramOp(ProgramOpType type, int programID)
        {
            if (type == ProgramOpType.Program_Op_Set) presets[programID] = set;
            if (type == ProgramOpType.Program_Op_Recall) set = presets[programID];
        }

        private double Noise(double size)
        {
            return (random.NextDouble() - 0.5) * size;
        }

        // Current of output 1, t seconds after the start of a pulse
        private double LoadCurrent(double t)
        {
            if (!set.Enabled1 || ovpTrip || ocpTrip || set.V1 < 0.5) return Noise(20e-6);
            double phase = t % PulsePeriod;
            if (phase < 0) phase += PulsePeriod;
            double current = phase < PulseWidth ? 0.6 : 0.05;
            return Math.Min(current, set.I1) + Noise(2e-3);
        }

        private double LoadVoltage(double t)
        {
            if (!set.Enabled1 || ovpTrip || ocpTrip) return Noise(1e-3);
            return set.V1 - 0.02 * LoadCurrent(t) + Noise(1e-3);
        }

        private double Sample(SenseModeEnum mode, double t)
        {
            if (mode == SenseModeEnum.CURRENT)
            {
                double current = LoadCurrent(t);
                return current > (set.I1Range > 2 ? 7 : set.I1Range * 1.02) ? double.PositiveInfinity : current;
            }
            if (mode == SenseModeEnum.VOLTAGE) return LoadVoltage(t);
            return 1.234 + Noise(1e-3); // DVM
        }

        private double Output2Current()
        {
            return (set.Enabled2 ? Math.Min(set.V2 / 100, set.I2) : 0) + Noise(1e-4);
        }

        private double Output2Voltage()
        {
            return (set.Enabled2 ? Math.Min(set.V2 / 100, set.I2) * 100 : 0) + Noise(1e-3);
        }

        public InstrumentState ReadStatus()
        {
            InstrumentState state = ReadFlags();
            state.V = state.OutputEnabled1 && !ovpTrip && !ocpTrip ? Math.Round(set.V1 / 0.08) * 0.08 : 0;
            state.RoughV = true;
            state.AirTemperature = 27 + Noise(1);
            state.HeatsinkTemperature = 35 + Noise(1);
            return state;
        }

        private InstrumentState ReadFlags()
        {
            if (set.Enabled1 && set.OVP && set.V1 > set.OVPVal) ovpTrip = true;
            if (set.Enabled1 && set.OCP && set.I1 < 0.05 && set.V1 >= 0.5) ocpTrip = true;

            var state = new InstrumentState();
            state.OutputEnabled1 = set.Enabled1;
            state.OutputEnabled2 = set.Enabled2;
            state.OVP = set.OVP;
            state.OCP = set.OCP;
            state.IRange = set.I1Range;
            state.Flags.OVP = ovpTrip;
            state.Flags.OCP = ocpTrip;
            state.V = state.I = state.V2 = state.I2 = state.DVM = double.NaN;
            state.AirTemperature = state.HeatsinkTemperature = double.NaN;

            bool on = set.Enabled1 && !ovpTrip && !ocpTrip;
            state.Flags.CCPositive = on && set.I1 < 0.05;
            state.Flags.CV = on && !state.Flags.CCPositive;
            state.WasLimiting = on && set.I1 < 0.6 && set.V1 >= 0.5; // in the pulses

            state.Flags.CC2 = set.Enabled2 && set.V2 / 100 > set.I2;
            state.Flags.CV2 = set.Enabled2 && !state.Flags.CC2;
            return state;
        }

        public InstrumentState ReadState(bool measureCh2 = true, bool measureDVM = true)
        {
            Thread.Sleep(50); // a real one is not faster
            InstrumentState state = ReadFlags();
            state.V = 0;
            state.I = 0;

            for (int i = 0; i < 200; i++)
            {
                state.V += LoadVoltage(i * PulsePeriod / 200) / 200;
                state.I += LoadCurrent(i * PulsePeriod / 200) / 200;
            }
            state.V2 = Output2Voltage();
            state.I2 = Output2Current();
            state.DVM = Sample(SenseModeEnum.DVM, 0);
            state.AirTemperature = 27 + Noise(1);
            state.HeatsinkTemperature = 35 + Noise(1);
            return state;
        }

        public void StartMeasure(
            OutputEnum channel,
            SenseModeEnum mode,
            int numPoints = 4096,
            double interval = 15.6e-6,
            double level = double.NaN,
            double hysteresis = 0.0,
            int triggerCount = 1,
            TriggerSlopeEnum triggerEdge = TriggerSlopeEnum.Positive,
            int triggerOffset = 0,
            MeasWindowType windowType = MeasWindowType.Null)
        {
            points = numPoints;
            this.interval = Math.Max(15.6e-6, interval);
            clock.Restart();
        }

        public bool IsMeasurementFinished()
        {
            return clock.Elapsed.TotalSeconds >= points * interval;
        }

        public MeasArray EndMeasure(OutputEnum channel, SenseModeEnum mode, int triggerCount = 1)
        {
            var result = new MeasArray();
            result.Mode = mode;
            result.TimeInterval = interval;
            result.Data = new double[triggerCount][];
            for (int n = 0; n < triggerCount; n++)
            {
                result.Data[n] = new double[points];
                for (int i = 0; i < points; i++) result.Data[n][i] = Sample(mode, i * interval);
            }
            return result;
        }

        private Histogram histogram;

        public void StartHistogram(SenseModeEnum mode, double interval, int bins, double low, double high)
        {
            if (low == 0 && high == 0)
            {
                high = mode == SenseModeEnum.CURRENT ? (set.I1Range > 2 ? 7 : set.I1Range) : mode == SenseModeEnum.VOLTAGE ? set.MaxV1 : 25;
                low = mode == SenseModeEnum.DVM ? -25 : 0;
            }
            if (!(low < high) || bins < 8 || bins > 2048)
            {
                throw new InvalidOperationException("The instrument did not accept the histogram settings: -222,\"Data out of range\"");
            }
            histogram = new Histogram();
            histogram.Mode = mode;
            histogram.Interval = Math.Min(1, Math.Max(15.6e-6, interval));
            histogram.Low = low;
            histogram.High = high;
            histogram.Counts = new uint[bins];
            logTime = 0;
            clock.Restart();
        }

        public Histogram ReadHistogram()
        {
            for (double now = clock.Elapsed.TotalSeconds; logTime < now; logTime += histogram.Interval)
            {
                double position = (Sample(histogram.Mode, logTime) - histogram.Low) / histogram.BinWidth;
                histogram.Counts[(int)Math.Max(0, Math.Min(histogram.Counts.Length - 1, position))]++;
            }
            var copy = new Histogram();
            copy.Mode = histogram.Mode;
            copy.Interval = histogram.Interval;
            copy.Low = histogram.Low;
            copy.High = histogram.High;
            copy.Counts = (uint[])histogram.Counts.Clone();
            return copy;
        }

        public void StartLogging(OutputEnum channel, SenseModeEnum mode, double interval = 0)
        {
            this.interval = interval > 0 ? interval : DLogPeriod;
            logTime = 0;
            clock.Restart();
        }

        public LoggerDatapoint[] EndLogging(OutputEnum channel, SenseModeEnum mode)
        {
            Thread.Sleep(100);
            var result = new List<LoggerDatapoint>();
            if (channel == OutputEnum.Output_2 && mode != SenseModeEnum.DVM)
            {
                // Single readings, like the real one
                if (clock.Elapsed.TotalSeconds < logTime) return result.ToArray();
                var single = new LoggerDatapoint();
                single.Mean = mode == SenseModeEnum.CURRENT ? Output2Current() : Output2Voltage();
                single.Min = single.Max = single.RMS = single.Low = single.High = double.NaN;
                single.t = clock.Elapsed.TotalSeconds;
                single.RecordTime = DateTime.Now;
                logTime += interval;
                result.Add(single);
                return result.ToArray();
            }
            while (logTime + interval <= clock.Elapsed.TotalSeconds)
            {
                var point = new LoggerDatapoint();
                double sum = 0, squares = 0;
                point.Min = double.MaxValue;
                point.Max = double.MinValue;
                for (int i = 0; i < 100; i++)
                {
                    double value = Sample(mode, logTime + i * interval / 100);
                    point.Min = Math.Min(point.Min, value);
                    point.Max = Math.Max(point.Max, value);
                    sum += value;
                    squares += value * value;
                }
                point.Mean = sum / 100;
                point.RMS = Math.Sqrt(squares / 100);
                point.Low = double.NaN;
                point.High = double.NaN;
                point.t = logTime;
                point.RecordTime = DateTime.Now;
                result.Add(point);
                logTime += interval;
            }
            return result.ToArray();
        }
    }
}
