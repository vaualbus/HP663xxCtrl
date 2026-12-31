using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace HP663xxCtrl {
    public struct MeasArray {
        public SenseModeEnum Mode;
        public double TimeInterval;
        public double[][] Data;
        public InstrumentState? InstrState; // read after the measurement, null: not read
    }

    public enum ProgramOpType
    {
        Program_Op_None = 0,

        Program_Op_Set,
        Program_Op_Recall
    }

    public struct LoggerDatapoint {
        public double Min, Mean, Max, RMS;
        public double Low, High;
        public double t;
        public DateTime RecordTime;
        public InstrumentState? InstrState; // read with this point, null: not read
    }
    public enum OutputCompensationEnum {
        Low,
        High,
        High_Always, /* H2 mode, high when instrument is on the first time. */
        High_Local, /* 66319 and 66321: High is for remote sensing, Low for local */
        Low_Remote
    }
    public enum CurrentDetectorEnum {
        DC,
        ACDC
    }
    public enum SenseModeEnum {
        CURRENT,
        VOLTAGE,
        DVM
    }
    public enum TriggerSlopeEnum {
        Immediate,
        Positive,
        Negative,
        Either
    }

    public enum OutputEnum
    {
        Output_None,
        Output_1 = 0x1,
        Output_2 = 0x2,
    };

    public enum DisplayState
    {
        OFF,
        ON
    };

    public enum MeasWindowType
    {
        Null,
        Rect,
        Hanning
    };

    public struct StatusFlags {
        public bool Calibration,
            WaitingForTrigger,
            CV, CV2, CC, CCPositive, CCNegative, CC2;
        // 663xx Questionable
        public bool OVP, OCP,
            FP_Local, // frontpanel local was pressed
            Fuse, // output fuse blown
            OverTemperature,
            OpenSenseLead,
            Unregulated2,
            RemoteInhibit, Unregulated,
            OCP2,
            OVP2,
            MeasurementOverload;
    }

    public struct InstrumentState {
        public StatusFlags Flags;
        public double IRange;
        public double V, I, V2, I2, DVM, DVM_RMS;
        public double AirTemperature, HeatsinkTemperature; // degrees C, only with HasTemperatures
        public double duration;
        public bool OutputEnabled1;
        public bool OutputEnabled2;
        public bool OVP; // Is OVP enabled?
        public bool OCP; // IS OCP enabled?
        public bool WasLimiting; // output 1 was in current limit at any time since the last reading

        // During a measurement: only what is measured has a value, the rest is NaN
        public double? PeakI;
        public bool Approximate; // from the bins of a histogram
        public bool RoughV; // V comes from the small converter, in steps of about 0.1 V
    }

    public struct ProgramDetails {
        public bool Enabled1;
        public bool Enabled2;
        public bool OCP;// IS OCP enabled?
        public bool OVP; // Is OVP enabled?
        public double OVPVal;
        public double V1, I1, V2, I2;

        // And other things that are not actually used during programming, and is implicit to the unit
        public bool HasDVM, HasOutput2, HasOVP;
        public bool SenseProtection; // switches output 1 off when a sense lead is open
        public string ID;
        public double MaxV1, MaxI1, MaxV2, MaxI2;
        public double I1Range;
        public double[] I1Ranges;
        public CurrentDetectorEnum Detector;
        public OutputCompensationEnum? Compensation; // null: unknown

        public string swVersion;
    }

    // How often every level occurred, counted by the instrument.
    public class Histogram {
        public SenseModeEnum Mode;
        public double Interval;  // seconds between two readings
        public double Low, High; // readings outside are in the first and in the last bin
        public uint[] Counts;

        public double BinWidth { get { return (High - Low) / Counts.Length; } }
        public double Total { get { return Counts.Sum(x => (double)x); } }
        public double Seconds { get { return Total * Interval; } }

        // Lower limit of a bin
        public double Level(int bin) {
            return Low + bin * BinWidth;
        }

        // Mean and highest level of the readings after an earlier histogram of the same
        // run (null: all of them), as exact as the bins are narrow. NaN without readings.
        public void Since(Histogram before, out double mean, out double top) {
            double sum = 0, n = 0;
            top = double.NaN;
            for (int i = 0; i < Counts.Length; i++) {
                double count = (double)Counts[i] - (before == null ? 0 : before.Counts[i]);
                if (count <= 0)
                    continue;
                double level = Level(i) + BinWidth / 2;
                sum += count * level;
                n += count;
                top = level;
            }
            mean = n > 0 ? sum / n : double.NaN;
        }

        // Share of the time in each bin
        public double[] Percent() {
            double total = Total;
            return Counts.Select(x => total > 0 ? 100.0 * x / total : 0).ToArray();
        }
    }

    interface IFastSMU 
    {
        bool HasOutput2{get;}
        bool OutputsTogether { get; } // one command switches both outputs
        bool HasDVM { get; }
        bool HasOVP { get; }
        bool HasOutputComp { get; }

        bool HasHighAlwaysComp { get; } // has the "H2" compensation mode

        bool HasLocalRemoteComp { get; } // has the four modes of the 66319 and 66321

        bool HasSenseProtection { get; } // can detect open sense leads

        bool HasTemperatures { get; } // ReadState measures air and heatsink

        bool HasAcquisition { get; } // StartMeasure and EndMeasure work

        bool HasTwoMeasureChannels { get;  }

        int NumOfPresets { get; }

        void Reset();

        // Makes the instrument ready for commands again after a failure
        void Recover();
        void SetOCP(bool enabled);
        void SetSenseProtection(bool enabled);
        void Close(bool goToLocal = true);
        void SetOutputCompensation(OutputCompensationEnum comp);
        void SetCurrentDetector(CurrentDetectorEnum detector);
        void ClearProtection();
        void SetCurrentRange(double range);
        
        void SetIV(int channel, double voltage, double current);
        
        void SetOVP(double ovp);

        void SetDisplayState(DisplayState state);

        void SetDisplayText(string val, bool clearIt = false);

        void SetMeasureWindowType(MeasWindowType type);

        InstrumentState ReadState(bool measureCh2 = true, bool measureDVM = true);

        // The flags and what is switched on, without measuring: also works during a log
        // or a histogram. The readings are NaN, but for the temperatures and a rough V of
        // output 1 where the instrument has them.
        bool HasStatusWhileMeasuring { get; }

        InstrumentState ReadStatus();

        ProgramDetails ReadProgramDetails();

        void RestoreOutState(OutputEnum selectedChannel);

        string GetSystemErrorStr();

        // The errors since the last time, "" when there are none
        string GetNewErrors();

        void ProgramOp(ProgramOpType type, int programID);

        //
        // Output
        //
        OutputEnum GetOutputState();

        void EnableOutput(OutputEnum channel, bool enabled);

        //
        // Measure 
        //
        void StartMeasure(
            OutputEnum channel, 
            SenseModeEnum mode,
            int numPoints = 4096,
            double interval = 15.6e-6,
            double level = double.NaN,
            double hysteresis = 0.0,
            int triggerCount = 1,
            TriggerSlopeEnum triggerEdge = TriggerSlopeEnum.Positive,
            int triggerOffset = 0,
            MeasWindowType windowType = MeasWindowType.Null);

        MeasArray EndMeasure(
            OutputEnum channel,
            SenseModeEnum mode,
            int triggerCount = 1);

        void AbortMeasurement();

        //
        // Logging
        //
        void StartLogging(
            OutputEnum channel,
            SenseModeEnum mode,
            double interval = 0
            );

        LoggerDatapoint[] EndLogging(OutputEnum channel, SenseModeEnum mode);

        bool IsMeasurementFinished();

        //
        // Histogram of output 1 or of the DVM. Counts until AbortMeasurement.
        // Limits 0 and 0: the whole range
        //
        bool HasHistogram { get; }

        void StartHistogram(SenseModeEnum mode, double interval, int bins, double low, double high);

        Histogram ReadHistogram();

    }
}
