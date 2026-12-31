using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Ivi.Visa;

namespace HP663xxCtrl
{
    public class HP663xx : ScpiSupply
    {
        private enum Models
        {
            Model_None = 0,
            Model_66312A,
            Model_66332A,
            Model_66309B,
            Model_66309D,
            Model_66311B,
            Model_66311D,
            Model_66319B,
            Model_66319D,
            Model_66321B,
            Model_66321D,
           
            Model_Count
        };

        [Flags]
        public enum OperationStatusEnum
        {
            Calibration = 1,
            WaitingForTrigger = 32,
            CV = 256,
            CV2 = 512,
            CCPositive = 1024,
            CCNegative = 2048,
            CC2 = 4096
        }

        [Flags]
        public enum QuestionableStatusEnum
        {
            OV = 1,
            OCP = 2,
            FS  = 4, // Blown Fuse 
            FP_Local = 8, // frontpanel local was pressed
            OverTemperature = 16,
            OpenSenseLead = 32,
            Unregulated2 = 256,
            RemoteInhibit = 512,
            Unregulated = 1024,
            OverCurrent2 = 4096,
            MeasurementOverload = 16384
        }

        [Flags]
        public enum StatusByteEnum
        {
            QuestionableStatusSummary = 8,
            MessageAvailable = 16,
            EventSTB = 32,
            MasterStatusSummary = 64,
            OperationStatusSummary = 128
        }

        private Models CurrentModel;

        // PRIVATE 

        private bool HasDataLog { get; set; }
        private double DLogFudgeOffset;
        private System.Diagnostics.Stopwatch LoggingStopwatch;

        private long LoggingN;
        private double DLogLastSW;
        private double DLogLostTime; // due to buffer overruns
        private bool DLogInOverrun;
        private double DLogPeriod;

        // Off by default in the instrument, and only for remote sensing: with
        // nothing on the sense terminals it switches output 1 off.
        public override void SetSenseProtection(bool enabled)
        {
            WriteString("SENSe:PROTection:STAT " + (enabled ? "ON" : "OFF"));
        }

        // Shortest data log period that does not overrun the instrument buffer,
        // the minimum of the Agilent 14565 software.
        private const double MinDLogPeriod = 0.0050076;
        private int DLogErrors;

        // The data log does at most 1 s for each point. Longer intervals are made here
        // from several points.
        private const double MaxDLogPeriod = 1;
        private const double ShortestDLogPeriod = 31.2e-6;
        private int MergeCount;  // points of the instrument for one of the log
        private int Merged;      // how many are in MergePoint
        private double MergeSum;
        private LoggerDatapoint MergePoint;

        // Interval of the logs made with a query for each point
        private double PointInterval;
        private double NextPoint;

        private void StartPoints(double interval)
        {
            PointInterval = interval > 0 ? interval : 0;
            NextPoint = 0;
            LoggingStopwatch = System.Diagnostics.Stopwatch.StartNew();
        }

        // False when it is still too early. Waits in short steps, to stop soon when asked.
        private bool WaitForPoint()
        {
            double wait = NextPoint - LoggingStopwatch.Elapsed.TotalSeconds;
            if (wait > 0)
            {
                System.Threading.Thread.Sleep((int)Math.Ceiling(Math.Min(wait, 0.1) * 1000));
                if (wait > 0.1)
                {
                    return false;
                }
            }
            NextPoint = Math.Max(NextPoint + PointInterval, LoggingStopwatch.Elapsed.TotalSeconds);
            return true;
        }

        // Output 2 has no data log and no sweep settings: every point is a MEASure
        // query, which always averages 2048 readings (32 ms).
        private LoggerDatapoint[] LogOutput2(SenseModeEnum mode)
        {
            if (!WaitForPoint())
            {
                return new LoggerDatapoint[0];
            }

            var point = new LoggerDatapoint();
            point.t = LoggingStopwatch.Elapsed.TotalSeconds;
            point.Mean = QuerySingleDouble(mode == SenseModeEnum.CURRENT ? "MEAS:CURR2?" : "MEAS:VOLT2?");
            point.RecordTime = DateTime.Now;
            point.Min = point.Max = point.RMS = point.Low = point.High = double.NaN; // not measured
            return new LoggerDatapoint[] { point };
        }

        // The DVM is not part of an output
        private bool IsOutput2Log(OutputEnum channel, SenseModeEnum mode)
        {
            return channel == OutputEnum.Output_2 && HasOutput2 && mode != SenseModeEnum.DVM;
        }

        // Every refresh of the readings sends it again
        private string Window = "HANN";

        public override void SetMeasureWindowType(MeasWindowType type)
        {
            Window = type == MeasWindowType.Rect ? "RECT" : "HANN";
            WriteString("SENS:WIND " + Window);
        }

        // Reimplemented here versus the IVI library version because I 
        // Couldn't figure out how to read the final \n at the end of the block,
        // which was causing communications issues.
        // Note that you need to read the '#' before calling this function
        private float[] ReadFloatBlock()
        {
            byte[] data = ReadBlock();
            var ret = new float[data.Length / 4];
            for (int j = 0; j < ret.Length; j++)
            {
                ret[j] = BitConverter.ToSingle(data, j * 4);
            }
            return ret;
        }

        // The data of a block of 4 byte numbers, in the byte order of the PC
        private byte[] ReadBlock()
        {
            byte[] x;
            int i = 0;
            x = dev.RawIO.Read();
            
            int lenLen = int.Parse(System.Text.Encoding.ASCII.GetString(x, i, 1));
            i++;
            
            int len = int.Parse(System.Text.Encoding.ASCII.GetString(x, i, lenLen));
            i += lenLen;
           
            // If more data is needed?
            int expectedTotalLen = i + len + 1; // and the newline, or the next answer starts with it
            while (x.Length < expectedTotalLen)
            {
                x = x.Concat(dev.RawIO.Read()).ToArray();
            }

            if (len % 4 != 0)
            {
                throw new FormatException();
            }

            var data = new byte[len];
            for (int j = 0; j < len; j += 4)
            {
                Array.Copy(x, i + j, data, j, 4);
                Array.Reverse(data, j, 4);
            }
            return data;
        }

        private StatusFlags DecodeFlags(OperationStatusEnum opFlags, QuestionableStatusEnum questFlags)
        {
            StatusFlags flags = new StatusFlags();
            flags.Calibration = opFlags.HasFlag(OperationStatusEnum.Calibration);
            flags.CC2 = opFlags.HasFlag(OperationStatusEnum.CC2);
            flags.CCNegative = opFlags.HasFlag(OperationStatusEnum.CCNegative);
            flags.CCPositive = opFlags.HasFlag(OperationStatusEnum.CCPositive);
            flags.CV = opFlags.HasFlag(OperationStatusEnum.CV);
            flags.CV2 = opFlags.HasFlag(OperationStatusEnum.CV2);
            flags.WaitingForTrigger = opFlags.HasFlag(OperationStatusEnum.WaitingForTrigger);
            flags.FP_Local = questFlags.HasFlag(QuestionableStatusEnum.FP_Local);
            flags.MeasurementOverload = questFlags.HasFlag(QuestionableStatusEnum.MeasurementOverload);
            flags.OCP = questFlags.HasFlag(QuestionableStatusEnum.OCP);
            flags.OpenSenseLead = questFlags.HasFlag(QuestionableStatusEnum.OpenSenseLead);
            flags.OVP = questFlags.HasFlag(QuestionableStatusEnum.OV);
            flags.OCP2 = questFlags.HasFlag(QuestionableStatusEnum.OverCurrent2);
            flags.Fuse = questFlags.HasFlag(QuestionableStatusEnum.FS);
            flags.OverTemperature = questFlags.HasFlag(QuestionableStatusEnum.OverTemperature);
            flags.RemoteInhibit = questFlags.HasFlag(QuestionableStatusEnum.RemoteInhibit);
            flags.Unregulated = questFlags.HasFlag(QuestionableStatusEnum.Unregulated);
            flags.Unregulated2 = questFlags.HasFlag(QuestionableStatusEnum.Unregulated2);
            return flags;
        }

        public HP663xx(IMessageBasedSession visaDev) : base(visaDev)
        {
            HasOVP = true;
            HasAcquisition = true;
            HasStatusWhileMeasuring = true;

            switch (Model)
            {
                case "66312A":
                case "66332A":
                    {
                        HasDVM = false;
                        HasOutput2 = false;
                        CurrentModel = Model == "66312A" ? Models.Model_66312A : Models.Model_66332A;
                    }
                    break;

                case "66309B":
                case "66319B":
                    HasDVM = false;
                    HasOutput2 = true;
                    CurrentModel = Model == "66309B" ? Models.Model_66309B : Models.Model_66319B;
                    break;

                case "66309D":
                case "66319D":
                    HasDVM = true;
                    HasOutput2 = true;
                    CurrentModel = Model == "66309D" ? Models.Model_66309D : Models.Model_66319D;
                    break;

                case "66311B":
                case "66321B":
                    HasDVM = false;
                    HasOutput2 = false;
                    CurrentModel = Model == "66311B" ? Models.Model_66311B : Models.Model_66321B;
                    break;

                case "66311D":
                case "66321D":
                    HasDVM = true;
                    HasOutput2 = true;
                    CurrentModel = Model == "66311D" ? Models.Model_66311D : Models.Model_66321D;
                    break;

                default:
                    throw new InvalidOperationException("Not a known 663xx supply!");
            }

            var versionParts = swVersion.Split('.');
            HasDataLog = int.Parse(versionParts[1]) >= 3; 
            HasHistogram = HasDataLog; // came with the same version

            WriteString("STATUS:PRESET"); // Clear PTR/NTR/ENABLE register
            EnsurePSCOne();
            WriteString("*CLS"); // clear status registers
            WriteString("ABORT");

            switch (CurrentModel)
            {
                case Models.Model_66312A:
                case Models.Model_66332A:
                {
                    //
                    // FORMAT is not supported in this instruments. 
                    //
                    HasOutputComp = false;
                    HasTwoMeasureChannels = false;
                }
                break;

                default:
                {
                    HasOutputComp = true;
                    HasHighAlwaysComp = CurrentModel == Models.Model_66309B || CurrentModel == Models.Model_66309D ||
                                        CurrentModel == Models.Model_66311B || CurrentModel == Models.Model_66311D;
                    HasLocalRemoteComp = CurrentModel == Models.Model_66319B || CurrentModel == Models.Model_66319D ||
                                         CurrentModel == Models.Model_66321B || CurrentModel == Models.Model_66321D;
                    HasOutput2 = (CurrentModel == Models.Model_66309B || CurrentModel == Models.Model_66309D) ||
                                 (CurrentModel == Models.Model_66319B || CurrentModel == Models.Model_66319D);
                    HasTwoMeasureChannels = false;

                    HasSenseProtection = true;
                }
                break;
            }

            // "High always" came with A.02.03
            if (int.Parse(versionParts[1], CI) == 2 && int.Parse(versionParts[2], CI) < 3 || int.Parse(versionParts[1], CI) < 2)
            {
                HasHighAlwaysComp = false;
            }

            // The older 66309 switch both outputs with one command. The version does not
            // tell: A.02.03 has OUTP2, but only accepts it with option 521.
            if (CurrentModel == Models.Model_66309B || CurrentModel == Models.Model_66309D)
            {
                OutputsTogether = Refuses("OUTP2?");
            }
            SetupSession();
            HasTemperatures = Answers(TemperatureQuery, 2);
            HasRoughVoltage = CurrentModel != Models.Model_66312A && CurrentModel != Models.Model_66332A &&
                Answers(RoughVoltageQuery, 1);
        }

        // Not in the manual. All the firmware seen so far has it, from A.01.03 of the
        // 66332A to A.03.01 of the 66319D, but an older one may not.
        private const string TemperatureQuery = "DIAG:TEMP:AMB?;TUNN?";

        // Voltage of output 1 from the 8 bit converter that also reads the temperatures.
        // The firmware uses it all the time for the fan, so it does not stop a measurement.
        // Not in the manual, and not in the 66332A.
        private const string RoughVoltageQuery = "DIAG:VOLT:OSD?";
        private bool HasRoughVoltage;

        // True only when the instrument reports an error. No answer without one is a
        // problem of the connection: guessing could leave output 2 on.
        private bool Refuses(string query)
        {
            try
            {
                dev.TimeoutMilliseconds = 1000;
                QueryString(query);
                return false;
            }
            catch (Exception)
            {
                dev.Clear();
                if (GetNewErrors() == "")
                {
                    throw;
                }
                return true;
            }
            finally
            {
                dev.TimeoutMilliseconds = 5000;
            }
        }

        private bool Answers(string query, int count)
        {
            try
            {
                dev.TimeoutMilliseconds = 1000;
                return QueryDouble(query).Length == count;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("No " + query + ": " + ex.Message);
                dev.Clear();
                ClearErrors();
                return false;
            }
            finally
            {
                dev.TimeoutMilliseconds = 5000;
            }
        }

        public override void Recover()
        {
            base.Recover();
            WriteString("ABORT");
            if (HasHistogram)
            {
                WriteString("FORMAT REAL"); // in case the reading of a histogram failed
            }
        }

        public override void Reset()
        {
            base.Reset();
            SetupSession();
        }

        public override void ProgramOp(ProgramOpType type, int programID)
        {
            base.ProgramOp(type, programID);
            if (type == ProgramOpType.Program_Op_Recall)
            {
                SetupSession();
            }
        }

        // Settings this program depends on. *RST and *RCL change them, so they are
        // sent again after both.
        private void SetupSession()
        {
            // FORMAT is not supported in these instruments.
            if (CurrentModel != Models.Model_66312A && CurrentModel != Models.Model_66332A)
            {
                WriteString("FORMAT REAL");
                WriteString("FORMat:BORDer NORMAL");
            }

            // Uncouple the outputs, to control output 1 and 2 separately
            if (SwitchesOutput2)
            {
                WriteString("INST:COUP:OUTP:STAT NONE");
            }

            // Errors from now on are ours to report.
            ClearErrors();
        }

        public override ProgramDetails ReadProgramDetails()
        {
            var parts = QueryString("OUTP1?;VOLT?;CURR?;"
                + ":VOLT:PROT:STAT?;:VOLT:PROT?;:CURR:PROT:STAT?" +
                (HasOutput2 ? ";:VOLT2?;CURR2?" : "") + (SwitchesOutput2 ? ";:OUTP2?" : ""));

            ProgramDetails details = new ProgramDetails() 
            {
                Enabled1 = (parts[0] == "1"),
                Enabled2 = HasOutput2 && parts[SwitchesOutput2 ? 8 : 0] == "1",
                V1 = double.Parse(parts[1],CI),
                I1 = double.Parse(parts[2],CI),
                OVP = (parts[3] == "1"),
                OVPVal = double.Parse(parts[4],CI),
                OCP = (parts[5] == "1"),
                V2 = HasOutput2 ? double.Parse(parts[6],CI)  : double.NaN,
                I2 = HasOutput2 ? double.Parse(parts[7], CI) : double.NaN,
                HasDVM = HasDVM,
                HasOutput2 = HasOutput2,
                HasOVP = this.HasOVP,
                ID = ID,
                swVersion = swVersion
            };

            // Maximums
            details.I1Range = Double.Parse(Query(":sense:curr:range?").Trim(), CI);
            details.I1Ranges = GetCurrentRanges();

            parts = Query("VOLT? MAX; CURR? MAX").Trim().Split(new char[] {';'});
            details.MaxV1 = double.Parse(parts[0],CI);
            details.MaxI1 = double.Parse(parts[1],CI);

            if (HasOutput2) 
            {
                parts = QueryString("VOLT2? MAX; CURR2? MAX");
                details.MaxV2 = double.Parse(parts[0],CI);
                details.MaxI2 = double.Parse(parts[1],CI);
            }

            string detector = Query("SENSE:CURR:DET?").Trim();
            switch (detector)
            {
                case "DC": { details.Detector = CurrentDetectorEnum.DC; } break;
                case "ACDC": { details.Detector = CurrentDetectorEnum.ACDC; } break;
                default: { throw new Exception(); }
            }

            if (HasSenseProtection)
            {
                details.SenseProtection = Query("SENS:PROT:STAT?").Trim() == "1";
            }

            if (HasLocalRemoteComp)
            {
                string type = Query("OUTP:COMP:MODE?").Trim().ToUpper();
                if (type.StartsWith("LL")) details.Compensation = OutputCompensationEnum.Low;
                else if (type.StartsWith("LR")) details.Compensation = OutputCompensationEnum.Low_Remote;
                else if (type.StartsWith("HL")) details.Compensation = OutputCompensationEnum.High_Local;
                else details.Compensation = OutputCompensationEnum.High;
            }
            else if (HasOutputComp)
            {
                string type = Query("OUTP:TYPE?").Trim().ToUpper();
                if (type == "H2") details.Compensation = OutputCompensationEnum.High_Always;
                else if (type.StartsWith("L")) details.Compensation = OutputCompensationEnum.Low;
                else details.Compensation = OutputCompensationEnum.High;
            }

            return details;
        }

        // Nothing here uses the measurement converter, so a running measurement goes on.
        public override InstrumentState ReadStatus()
        {
            InstrumentState ret = ReadFlags();
            if (HasRoughVoltage)
            {
                ret.V = QuerySingleDouble(RoughVoltageQuery);
                ret.RoughV = true;
            }
            ReadTemperatures(ref ret);
            return ret;
        }

        private void ReadTemperatures(ref InstrumentState state)
        {
            if (HasTemperatures)
            {
                double[] degrees = QueryDouble(TemperatureQuery);
                state.AirTemperature = degrees[0];
                state.HeatsinkTemperature = degrees[1];
            }
        }

        private InstrumentState ReadFlags()
        {
            InstrumentState ret = new InstrumentState();
            ret.V = ret.I = ret.V2 = ret.I2 = ret.DVM = double.NaN;
            ret.AirTemperature = ret.HeatsinkTemperature = double.NaN;

            // The last one is the event register: the instrument looks at the outputs every
            // 20 ms, and keeps there what happened until it is read.
            // ~23 ms
            var statusParts = QueryString("stat:oper:cond?;:stat:ques:cond?;:sense:curr:range?;" +
                ":OUTP1?;VOLTage:PROTection:STAT?;:CURR:PROT:STAT?" +  ( SwitchesOutput2 ? 
                ";:OUTP2?" : "" ) + ";:STAT:OPER?");

            ret.Flags = DecodeFlags( 
                (OperationStatusEnum)int.Parse(statusParts[0], CI),
                (QuestionableStatusEnum)int.Parse(statusParts[1], CI)
            );

            ret.IRange = double.Parse(statusParts[2],CI);
            ret.OVP = statusParts[4] == "1";
            ret.OCP = statusParts[5] == "1";

            //
            // Out enable state
            //
            ret.OutputEnabled1 = statusParts[3] == "1";
            ret.OutputEnabled2 = HasOutput2 && statusParts[SwitchesOutput2 ? 6 : 3] == "1";

            var events = (OperationStatusEnum)int.Parse(statusParts[SwitchesOutput2 ? 7 : 6], CI);
            ret.WasLimiting = ret.Flags.CCPositive || events.HasFlag(OperationStatusEnum.CCPositive);
            return ret;
        }

        public override InstrumentState ReadState(bool measureCh2=true, bool measureDVM=true) {
            DateTime start = DateTime.Now;
            InstrumentState ret = ReadFlags();

            //
            // Must measure each thing individually
            // Default is 2048 points, with 46.8us rate
            // This is 95.8 ms; about 6 PLC in America, or 5 in other places.
            // But, might be better to do one PLC?
            // For CH1:
            // Setting  time
            //      1    30
            //  2048/46.8    230
            //   4096    168
            // 
            WriteString("TRIG:ACQ:SOUR INT;COUNT:VOLT 1;:TRIG:ACQ:COUNT:CURR 1");
            WriteString("SENS:SWE:POIN 2048; TINT 46.8e-6");
            WriteString("SENS:SWE:OFFS:POIN 0;:SENS:WIND " + Window);
            
            // Channel currents and voltages
            ret.V = QuerySingleDouble("MEAS:VOLT?");
            ret.I = QuerySingleDouble("MEAS:CURR?");
            if (measureCh2 && HasOutput2) 
            {
                ret.V2 = QuerySingleDouble("MEAS:VOLT2?");
                ret.I2 = QuerySingleDouble("MEAS:CURR2?");
            }
            else
            {
                ret.V2 = double.NaN;
                ret.I2 = double.NaN;
            }

            // Measure DVM data
            if (measureDVM && HasDVM)
            {
                ret.DVM = QuerySingleDouble("MEAS:DVM?"); // 2048*(15.6us) => 50 ms
                // ret.DVM_RMS = QuerySingleDouble("MEAS:DVM:ACDC?");
            }
            else
            { 
                ret.DVM = Double.NaN;
            }

            ReadTemperatures(ref ret);

            ret.duration = DateTime.Now.Subtract(start).TotalMilliseconds;

            return ret;
        }

        // Return 4 32-bit words
        public UInt32[] GetFirmwareWord(uint w)
        {
            
            WriteString(String.Format(
                "DIAG:PEEK? #H{0:X4}; PEEK? #H{1:X4}; PEEK? #H{2:X4}; PEEK? #H{3:X4}",
                w,w+1,w+2,w+3));

            string s = ReadString();
            var parts = s.Trim().Split(new char[] { ';' });
            if (parts.Length != 4)
            {
                throw new FormatException("4 words expected, received \"" + s.Trim() + "\"");
            }

            UInt32[] words = new UInt32[4];
            for (int i = 0; i < 4; i++)
            {
                words[i] = UInt32.Parse(parts[i].Trim().Substring(2), NumberStyles.HexNumber, CI);
            }
            return words;
        }

        public override void StartLogging(OutputEnum channel, SenseModeEnum mode, double interval) 
        {
            string modeString;
            int triggerOffset = 0;

            if (mode == SenseModeEnum.DVM && !HasDVM)
            {
                throw new NotSupportedException("This model has no DVM.");
            }

            if (IsOutput2Log(channel, mode))
            {
                StartPoints(interval);
                return;
            }

            switch (mode) 
            {
                case SenseModeEnum.DVM:     { modeString = "DVM";   } break;
                case SenseModeEnum.CURRENT: { modeString = "CURR";  } break;
                case SenseModeEnum.VOLTAGE: { modeString = "VOLT";  } break;
                default: { throw new InvalidOperationException("Unknown transient measurement mode"); }
            }

            if (HasDataLog) 
            {
                var currRange = Query("SENS:CURR:RANG?").Trim();
                string detector = Query("SENSe:CURRent:DETector?").Trim();
                MergeCount = 1;
                Merged = 0;
                if (interval > MaxDLogPeriod)
                {
                    MergeCount = (int)Math.Ceiling(interval / MaxDLogPeriod);
                    interval /= MergeCount;
                }
                // Official GUI used 0.00500760 as minimum.
                // Less than about 3 ms causes nearly immediate buffer overruns
                // Less than about 5 ms causes eventual buffer overruns.

                if (!(interval > 0))
                {
                    interval = MinDLogPeriod; // nothing typed
                }
                interval = Math.Max(interval, ShortestDLogPeriod);

                WriteString(String.Format(CI,
                    "CONF:DLOG {0},{1},{2},{3},1024,IMM",
                    modeString, currRange, detector, interval));

                var dlogConfReadback = QueryString("CONF:DLOG?");
                string logged = dlogConfReadback[0].Trim().ToUpper();
                if (!logged.StartsWith(modeString) && (logged.StartsWith("VOLT") || logged.StartsWith("CURR") || logged.StartsWith("DVM")))
                {
                    // Refused as a whole, and the log would measure something else
                    throw new InvalidOperationException("The instrument did not accept the log settings: " + GetSystemErrorStr());
                }
                DLogPeriod = double.Parse(dlogConfReadback[3], CI);
                WriteString("INIT:NAME DLOG");
                WriteString("TRIG:ACQ");
                Query("*ESR?");
            } 
            else
            {
                int numPoints = 2048;
                double AcqInterval = 46.8e-6;

                // Immediate always has a trigger count of 1
                WriteString("SENSe:FUNCtion \"" + modeString + "\"");
                WriteString("SENSe:SWEEP:POINTS " + numPoints.ToString(CI) + ";" +
                    "TINTerval " + AcqInterval.ToString(CI) + ";" +
                    "OFFSET:POINTS " + triggerOffset.ToString(CI));
                WriteString("TRIG:ACQ:SOURCE BUS");
                WriteString("ABORT;*WAI");

                Query("*OPC?");
            }
            StartPoints(interval);
            LoggingN = 0;
            DLogLostTime = 0;
            DLogInOverrun = false;
            DLogErrors = 0;
        }

        public override LoggerDatapoint[] EndLogging(OutputEnum channel, SenseModeEnum mode) 
        {
            if (IsOutput2Log(channel, mode))
            {
                return LogOutput2(mode);
            }

            LoggerDatapoint ret = new LoggerDatapoint();

            double[] parts = null;
            if (HasDataLog) 
            {
                var retList = new List<LoggerDatapoint>();
                WriteString("FETC:ARR:DLOG?");
                try
                {
                    byte[] x = dev.RawIO.Read(1);
                    if (x.Length != 1 || x[0] != '#')
                    {
                        throw new FormatException();
                    }

                    double swTime = LoggingStopwatch.Elapsed.TotalSeconds;
                    var data = ReadFloatBlock();
                    if (data[0] != data[1] || data[0] != data[2])
                    {
                        throw new Exception("Unexpected block format");
                    }

                    DateTime recordTime = DateTime.Now;
                    // data[0,1,2] is -1 if there is a buffer overrun.
                    if (LoggingN == 0)
                    {
                        DLogFudgeOffset = swTime - (data[0] - 1) * DLogPeriod;
                    }
                    if (data[0] < 0)
                    {
                        System.Diagnostics.Trace.WriteLine("Buffer overrun");
                        DLogInOverrun = true;
                        Merged = 0; // never one point from before and after the gap
                        WriteString("ABORT;*WAI");
                        Query("*OPC?");
                        WriteString("INIT:NAME DLOG");
                        WriteString("TRIG:ACQ");
                    }
                    if (DLogInOverrun && data[0] >= 1)
                    {
                        DLogLostTime += swTime - DLogLastSW - data[0] * DLogPeriod;
                        DLogInOverrun = false;
                    }
                    for (int i = 3, n = 0; i < data.Length; i += 3, n++)
                    {
                        ret = new LoggerDatapoint();
                        ret.Mean = Reading(data[i]);
                        ret.Min = Reading(data[i + 1]);
                        ret.Max = Reading(data[i + 2]);
                        ret.RMS = double.NaN;
                        // DLOG doesn't report Low/High envelope; leave as NaN (not 0.0) so
                        // the graph/CSV export correctly treat them as "not measured".
                        ret.Low = double.NaN;
                        ret.High = double.NaN;
                        ret.t = DLogLostTime + LoggingN * DLogPeriod;
                        ret.RecordTime = recordTime;
                        LoggingN++;

                        if (Merged == 0)
                        {
                            MergePoint = ret;
                            MergeSum = 0;
                        }
                        Merged++;
                        MergeSum += ret.Mean;
                        MergePoint.Min = Math.Min(MergePoint.Min, ret.Min);
                        MergePoint.Max = Math.Max(MergePoint.Max, ret.Max);
                        if (Merged == MergeCount)
                        {
                            MergePoint.Mean = MergeSum / MergeCount;
                            retList.Add(MergePoint);
                            Merged = 0;
                        }
                    }
                    double deltaDuration = 0;
                    if (data[0] > 0)
                    {
                        var realDuration = swTime - DLogFudgeOffset;
                        deltaDuration = DLogLostTime + (LoggingN - 1) * DLogPeriod - realDuration;
                        System.Diagnostics.Trace.WriteLine(String.Format("N={0}, dt={1} s, rate={2} ppm", data[0],
                            deltaDuration,
                            deltaDuration / realDuration * 1.0e6
                            ));
                        DLogLastSW = swTime;
                    }

                    DLogErrors = 0;
                    return retList.ToArray();
                } 
                catch (Exception ex)
                {
                    // One bad block is not the end of the log, but several in a row are.
                    Debug.WriteLine(ex.ToString());
                    DLogErrors++;
                    if (DLogErrors >= 5)
                    {
                        throw;
                    }
                    return new LoggerDatapoint[] { }; 
                }
            }

            if (!WaitForPoint())
            {
                return new LoggerDatapoint[0];
            }

            switch(mode)
            {
                case SenseModeEnum.CURRENT:
                {
                    // MEAS starts a measurement, FETC only reads it: all values from the same one
                    parts = QueryDouble("MEAS:CURR?;:FETC:CURR:MIN?;MAX?;ACDC?;LOW?;HIGH?");
                    ret.Mean = parts[0];
                    ret.Min  = parts[1];
                    ret.Max  = parts[2];
                    ret.RMS  = parts[3];
                    ret.Low  = parts[4];
                    ret.High = parts[5];
                    } break;

                case SenseModeEnum.VOLTAGE:
                {
                    parts = QueryDouble("MEAS:VOLT?;:FETC:VOLT:MIN?;MAX?;ACDC?");
                    ret.Mean = parts[0];
                    ret.Min = parts[1];
                    ret.Max = parts[2];
                    ret.RMS = parts[3];
                    // Low/High envelope isn't queried for voltage; NaN (not 0.0) means "not measured".
                    ret.Low = double.NaN;
                    ret.High = double.NaN;
                } break;

                case SenseModeEnum.DVM:
                {
                    parts = QueryDouble("MEAS:DVM?;:FETCH:DVM:ACDC?");
                    ret.Mean = parts[0];
                    ret.RMS = parts[1];
                    // Min/Max/Low/High aren't provided by the DVM query; NaN means "not measured".
                    ret.Min = double.NaN;
                    ret.Max = double.NaN;
                    ret.Low = double.NaN;
                    ret.High = double.NaN;
                } break;
            }

            ret.t = LoggingStopwatch.Elapsed.TotalSeconds;
            ret.RecordTime = DateTime.Now;

            // Read the current INSTR state, so we can update UI.
            ret.InstrState = ReadState(HasOutput2, HasDVM);

            return new LoggerDatapoint[] {ret};
        }

        //
        // Histogram, not in the manual. The instrument takes a reading every interval,
        // down to 15.6 us, and counts it in one of up to 2048 bins.
        //
        private Histogram RunningHistogram; // its settings

        public override void StartHistogram(SenseModeEnum mode, double interval, int bins, double low, double high)
        {
            if (!HasHistogram)
            {
                throw new NotSupportedException("The histogram needs firmware A.03 or later.");
            }
            if (mode == SenseModeEnum.DVM && !HasDVM)
            {
                throw new NotSupportedException("This model has no DVM.");
            }
            string limits = "MIN,MAX";
            string range = Query("SENS:CURR:RANG?").Trim();
            if (mode == SenseModeEnum.CURRENT && double.Parse(range, CI) > 2)
            {
                // MAX is only 3.07 A, but this range measures up to 7 A, and the supply
                // gives pulses up to 5 A.
                limits = "0,7";
            }
            if (low != 0 || high != 0)
            {
                if (!(low < high))
                {
                    throw new InvalidOperationException("The lower limit of the histogram must be below the upper one.");
                }
                limits = low.ToString(CI) + "," + high.ToString(CI);
            }
            string function = mode == SenseModeEnum.CURRENT ? "CURR" : mode == SenseModeEnum.VOLTAGE ? "VOLT" : "DVM";
            interval = Math.Min(1, Math.Max(15.6e-6, interval));

            // The range and the detector only count for the current, but must be there
            string detector = Query("SENSe:CURRent:DETector?").Trim();
            WriteString(String.Format(CI, "CONF:HIST {0},{1},{2},{3},{4},IMM,{5}", function, range, detector, interval, bins, limits));
            string refused = GetNewErrors();
            if (refused != "")
            {
                throw new InvalidOperationException("The instrument did not accept the histogram settings: " + refused);
            }

            // function, range, detector, interval, bins, trigger, low, high
            string[] parts = QueryString("CONF:HIST?");
            RunningHistogram = new Histogram();
            RunningHistogram.Mode = mode;
            RunningHistogram.Interval = double.Parse(parts[3], CI);
            RunningHistogram.Low = double.Parse(parts[6], CI);
            RunningHistogram.High = double.Parse(parts[7], CI);

            WriteString("INIT:NAME HIST");
            WriteString("TRIG:ACQ");
            Query("*ESR?");
        }

        public override Histogram ReadHistogram()
        {
            // The counts only come right as integers: with FORMAT REAL the firmware
            // sends them as if they were readings.
            WriteString("FORMAT INT;:FETC:ARR:HIST?");
            byte[] start = dev.RawIO.Read(1);
            if (start.Length != 1 || start[0] != '#')
            {
                throw new FormatException("Unexpected histogram data");
            }
            byte[] data = ReadBlock();
            WriteString("FORMAT REAL");

            var result = new Histogram();
            result.Mode = RunningHistogram.Mode;
            result.Interval = RunningHistogram.Interval;
            result.Low = RunningHistogram.Low;
            result.High = RunningHistogram.High;
            result.Counts = new uint[data.Length / 4];
            for (int i = 0; i < result.Counts.Length; i++)
            {
                result.Counts[i] = BitConverter.ToUInt32(data, i * 4);
            }
            return result;
        }

        public override void StartMeasure(
            OutputEnum channel,
            SenseModeEnum mode,
            int numPoints = 4096,
            double interval = 15.6e-6,
            double level = double.NaN,
            double hysteresis = 0.0,
            int triggerCount = 1,
            TriggerSlopeEnum triggerEdge = TriggerSlopeEnum.Positive,
            int triggerOffset = 0,
            MeasWindowType windowType = MeasWindowType.Null
            )
        {
            if (triggerCount * numPoints > 4096)
            {
                throw new InvalidOperationException("More than 4096 points in one measurement.");
            }
            if (numPoints + triggerOffset < 1)
            {
                throw new InvalidOperationException("The trigger offset must not go back more than the number of points.");
            }

            string modeString;
            if (mode == SenseModeEnum.DVM)
            {
                // The DVM only returns averages, there is no array to read.
                throw new NotSupportedException("The DVM cannot capture a waveform, use Logging instead.");
            }

            switch (mode)
            {
                case SenseModeEnum.CURRENT: { modeString = "CURR"; } break;
                case SenseModeEnum.VOLTAGE: { modeString = "VOLT"; } break;
                default: { throw new InvalidOperationException("Unknown transient measurement mode"); }
            }

            // Set the window type
            SetMeasureWindowType(windowType);

            WriteString($"SENSe:FUNCtion \"{modeString}\"");
            if (numPoints < 1 || numPoints > 4096)
            {
                throw new InvalidOperationException("Number of points must be betweer 1 and 4096");
            }

            // Immediate always has a trigger count of 1
            if (triggerEdge == TriggerSlopeEnum.Immediate)
            {
                triggerCount = 1;
            }

            if (interval < 15.6e-6)
            {
                interval = 15.6e-6;
            }
            if (interval > 31200)
            {
                interval = 31200;
            }

            WriteString(
                "SENSe:SWEEP:POINTS " + numPoints.ToString(CI) + "; " +
                "TINTerval " + interval.ToString(CI) + ";" +
                "OFFSET:POINTS " + triggerOffset.ToString(CI));

            if(triggerEdge == TriggerSlopeEnum.Immediate || double.IsNaN(level))
            {
                WriteString("TRIG:ACQ:SOURCE BUS");
                WriteString("ABORT;*WAI");
                WriteString("INIT:NAME ACQ;:TRIG:ACQ");
            } 
            else 
            {
                string slopeStr = "EITH";
                switch (triggerEdge)
                {
                    case TriggerSlopeEnum.Either:   { slopeStr = "EITH"; } break;
                    case TriggerSlopeEnum.Positive: { slopeStr = "POS";  }  break;
                    case TriggerSlopeEnum.Negative: { slopeStr = "NEG";  }  break;
                }

                WriteString(
                    $"TRIG:ACQ:COUNT:{modeString} {triggerCount.ToString(CI)};" +
                    $":TRIG:ACQ:LEVEL:{modeString} {level.ToString(CI)};" +
                    $":TRIG:ACQ:SLOPE:{modeString} {slopeStr};" +
                    $":TRIG:ACQ:HYST:{modeString} {hysteresis.ToString(CI)}"
                );

                WriteString("TRIG:ACQ:SOURCE INT");
                WriteString("ABORT;*WAI");

                // Without this a refused level leaves the old one, and the wait may never end
                string refused = GetNewErrors();
                if (refused != "")
                {
                    throw new InvalidOperationException("The instrument did not accept the trigger settings: " + refused);
                }
                WriteString("INIT:NAME ACQ");
            }

            // Clear status byte
            Query("*ESR?");
            WriteString("*OPC");
        }

        public override MeasArray EndMeasure(OutputEnum channel, SenseModeEnum mode, int triggerCount = 1 ) 
        {
            MeasArray res = new MeasArray();
            res.Mode = mode;
            res.Data = new double[triggerCount][];

            WriteString(mode == SenseModeEnum.VOLTAGE ? "FETCH:ARRay:VOLTage?" : "FETCH:ARRay:CURRent?");

            float[] data;
            if ( CurrentModel == Models.Model_66312A || CurrentModel == Models.Model_66332A )
            {
                data = dev.FormattedIO.ReadLineListOfSingle();
            }
            else
            {
                // The whole line: a newline left behind breaks the next query
                data = dev.FormattedIO.ReadLineBinaryBlockOfSingle();
            }

            int numPoints = data.Length / triggerCount;
            for (int i = 0; i < triggerCount; i++)
            {
                res.Data[i] = data.Skip(numPoints * i)
                    .Take(numPoints)
                    .Select(x => Reading(x))
                    .ToArray();
            }

            // Might be rounded, so return the actual value, not the requested value
            res.TimeInterval = double.Parse(Query("SENSE:SWEEP:TINT?"), CI);

            // Read the current INSTR state, so we can update UI.
            res.InstrState = ReadState( HasOutput2, HasDVM);
            
            return res;
        }

        public override void SetIV(int channel, double voltage, double current) 
        {
            WriteString(
                "VOLT"   + (channel == 2 ? "2 " : " ") + voltage.ToString(CI) +
                ";:CURR" + (channel == 2 ? "2 " : " ") + current.ToString(CI) 
            );
        }
        /// <summary>
        /// Set to Double.NaN to disable OVP
        /// </summary>
        /// <param name="ovp"></param>
        public override void SetOVP(double ovp) 
        {
            if (double.IsNaN(ovp))
            {
                WriteString("VOLTage:PROTection:STATe OFF");
            }
            else
            {
                WriteString("VOLTAGE:PROTECTION " + ovp.ToString(CI));
                WriteString("VOLTage:PROTection:STATe ON");
            }
        }

        public override void SetOCP(bool enabled) 
        {
            WriteString("CURR:PROT:STAT " + (enabled ? "1":"0"));
        }

        // PSC causes too much writing to non-volatile RAM. Automatically disable it, if active.
        // People _probably_ won't depend on it....
        void EnsurePSCOne()
        {
            int psc = int.Parse(Query("*PSC?"), CI);
            if (psc == 0)
            {
                WriteString("*PSC 1");
            }
        }

        public static bool SupportsIDN(string idn) 
        {
            return (
                idn.Contains(",66309B,") || idn.Contains(",66319B,") ||
                idn.Contains(",66309D,") || idn.Contains(",66319D,") ||
                idn.Contains(",66311B,") || idn.Contains(",66321B,") ||
                idn.Contains(",66311D,") || idn.Contains(",66321D,") ||
                idn.Contains(",66312A,") || idn.Contains(",66332A,")
            );
        }

        public override void SetDisplayText(string text, bool clearIt = false)
        {
            if (clearIt)
            {
                WriteString("DISPLAY:MODE NORM");
            }
            else
            {
                WriteString("DISPLAY:MODE TEXT");
            }

            // The instrument refuses more than 19 characters (and shows 14)
            text = text.Replace("'", "");
            WriteString("DISP:TEXT '" + (text.Length > 19 ? text.Substring(0, 19) : text) + "'");
        }
        
        public override void SetDisplayState(DisplayState state)
        {
            switch (state)
            {
                case DisplayState.ON:
                    WriteString("DISP:STATE ON");
                    break;

                case DisplayState.OFF:
                    WriteString("DISP:STATE OFF");
                    break;
            }
        }

        // Usually use low capacitance mode, so it's always stable. Manual says high requires C_in >5uF
        public override void SetOutputCompensation(OutputCompensationEnum comp) {
            if (HasLocalRemoteComp)
            {
                switch (comp)
                {
                    case OutputCompensationEnum.Low: WriteString("OUTPUT:COMP:MODE LLOCAL"); break;
                    case OutputCompensationEnum.High: WriteString("OUTPUT:COMP:MODE HREMOTE"); break;
                    case OutputCompensationEnum.High_Local: WriteString("OUTPUT:COMP:MODE HLOCAL"); break;
                    case OutputCompensationEnum.Low_Remote: WriteString("OUTPUT:COMP:MODE LREMOTE"); break;
                }
                return;
            }

            switch (comp)
            {
                case OutputCompensationEnum.High:
                { WriteString("OUTPUT:TYPE HIGH"); } break;

                case OutputCompensationEnum.Low:
                { WriteString("OUTPUT:TYPE LOW");  } break;

                case OutputCompensationEnum.High_Always:
                {  WriteString("OUTPUT:TYPE H2");  } break;
            }
        }

        private double[] GetCurrentRanges()
        {
            double[] ret = null;
            switch ( CurrentModel )
            {
                case Models.Model_66312A:
                {
                    ret = new double[] { 0.02, 2 };
                } 
                break;

                case Models.Model_66332A:
                {
                    ret = new double[] { 0.02, 5 };
                } break;

                case Models.Model_66319B:
                case Models.Model_66319D:
                case Models.Model_66321B:
                case Models.Model_66321D:
                {
                    ret = new double[] { 0.02, 1, 3 };
                } break;

                default:
                {
                    ret = new double[] { 0.02, 3 };
                } break;
            }

            return ret;
        }
    }
}
