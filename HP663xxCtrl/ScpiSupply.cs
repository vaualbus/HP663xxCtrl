using System;
using System.Globalization;
using System.Linq;
using Ivi.Visa;

namespace HP663xxCtrl
{
    // What the drivers have in common: sending and reading SCPI commands, and the
    // functions that are the same on every instrument. A driver overrides what its
    // instrument does in another way.
    public abstract class ScpiSupply : IFastSMU
    {
        protected static readonly CultureInfo CI = CultureInfo.InvariantCulture;

        protected IMessageBasedSession dev;
        protected string ID;        // whole answer to *IDN?
        protected string Model;     // upper case
        protected string swVersion;

        // Set by the constructor of the driver, false when not mentioned there
        public bool HasOutput2 { get; protected set; }
        public bool OutputsTogether { get; protected set; }
        protected bool SwitchesOutput2 { get { return HasOutput2 && !OutputsTogether; } }
        public bool HasDVM { get; protected set; }
        public bool HasOVP { get; protected set; }
        public bool HasOutputComp { get; protected set; }
        public bool HasHighAlwaysComp { get; protected set; }
        public bool HasLocalRemoteComp { get; protected set; }
        public bool HasSenseProtection { get; protected set; }
        public bool HasStatusWhileMeasuring { get; protected set; }
        public bool HasTemperatures { get; protected set; }
        public bool HasAcquisition { get; protected set; }
        public bool HasHistogram { get; protected set; }
        public bool HasTwoMeasureChannels { get; protected set; }

        public int NumOfPresets { get { return 4; } } // TODO: Check on the 2304A and B296x manuals

        // The worker closes the session when this fails
        protected ScpiSupply(IMessageBasedSession visaDev)
        {
            dev = visaDev;
            dev.Clear(); // clear I/O buffer
            dev.TimeoutMilliseconds = 5000;

            ID = Query("*IDN?").Trim();
            string[] parts = ID.Split(',');
            if (parts.Length != 4)
            {
                throw new InvalidOperationException("Unexpected instrument identification: " + ID);
            }
            Model = parts[1].Trim().ToUpper();
            swVersion = parts[3].Trim().ToUpper();
        }

        //
        // Sending and reading
        //
        protected void WriteString(string msg)
        {
            dev.FormattedIO.WriteLine(msg);
        }

        protected virtual string ReadString()
        {
            return dev.FormattedIO.ReadLine();
        }

        protected string Query(string cmd)
        {
            WriteString(cmd);
            return ReadString();
        }

        protected string[] QueryString(string cmd)
        {
            return Query(cmd).Trim().Split(new char[] { ',', ';' });
        }

        protected double[] QueryDouble(string cmd)
        {
            return QueryString(cmd).Select(x => Reading(double.Parse(x, CI))).ToArray();
        }

        // A measurement over the range comes as 9.91E+37: infinity here, which the
        // graph leaves out. As a number it flattens all the rest onto zero.
        protected static double Reading(double value)
        {
            return Math.Abs(value) > 9e37 ? double.PositiveInfinity : value;
        }

        protected double QuerySingleDouble(string cmd)
        {
            return QueryDouble(cmd)[0];
        }

        protected int QueryInt(string cmd)
        {
            return int.Parse(QueryString(cmd)[0], CI);
        }

        //
        // Session
        //
        public virtual void Recover()
        {
            dev.Clear();
        }

        public virtual void Reset()
        {
            WriteString("*RST");
            WriteString("*CLS");
            WriteString("STAT:PRES");
            WriteString("*SRE 0");
            WriteString("*ESE 0");
        }

        public void Close(bool goToLocal = true)
        {
            if (dev == null)
            {
                return;
            }
            if (goToLocal && dev is IGpibSession)
            {
                ((IGpibSession)dev).SendRemoteLocalCommand(GpibInstrumentRemoteLocalMode.GoToLocal);
            }
            dev.Dispose();
            dev = null;
        }

        public virtual void ProgramOp(ProgramOpType type, int programID)
        {
            switch (type)
            {
                case ProgramOpType.Program_Op_Set: WriteString($"*SAV {programID}"); break;
                case ProgramOpType.Program_Op_Recall: WriteString($"*RCL {programID}"); break;
            }
        }

        //
        // Errors
        //
        private const int MaxErrors = 100; // more than any error queue holds

        private string ReadError()
        {
            return Query("SYSTem:ERRor?").Trim();
        }

        private static bool IsNoError(string error)
        {
            return error.StartsWith("+0,") || error.StartsWith("0,");
        }

        protected virtual void ClearErrors()
        {
            for (int i = 0; i < MaxErrors && !IsNoError(ReadError()); i++)
            {
            }
        }

        // All the errors in the queue, or the "no error" answer
        public string GetSystemErrorStr()
        {
            string all = ReadError();
            if (IsNoError(all))
            {
                return all;
            }
            for (int i = 0; i < MaxErrors; i++)
            {
                string error = ReadError();
                if (IsNoError(error))
                {
                    break;
                }
                all += "; " + error;
            }
            return all;
        }

        public string GetNewErrors()
        {
            string errors = GetSystemErrorStr();
            return IsNoError(errors) ? "" : errors;
        }

        //
        // Outputs
        //
        public void EnableOutput(OutputEnum channel, bool enabled)
        {
            // A plain OUTPUT command acts on output 1, so channel 2 must be
            // ignored on instruments that only have one output, or switch both with it.
            if (channel == OutputEnum.Output_2 && !SwitchesOutput2)
            {
                return;
            }
            string number = "";
            if (SwitchesOutput2)
            {
                number = channel == OutputEnum.Output_1 ? "1" : "2";
            }
            WriteString("OUTPUT" + number + (enabled ? " ON" : " OFF"));
        }

        public OutputEnum GetOutputState()
        {
            string[] on = QueryString(SwitchesOutput2 ? ":OUTP:STAT?;:OUTP2:STAT?" : ":OUTP:STAT?");
            OutputEnum result = OutputEnum.Output_None;
            if (on[0] == "1")
            {
                result |= OutputEnum.Output_1;
            }
            if (HasOutput2 && on[SwitchesOutput2 ? 1 : 0] == "1")
            {
                result |= OutputEnum.Output_2;
            }
            return result;
        }

        // For instruments that switch the output on to measure
        public virtual void RestoreOutState(OutputEnum selectedChannel)
        {
        }

        public virtual void ClearProtection()
        {
            WriteString("OUTPut:PROTection:CLEar");
        }

        public virtual void SetSenseProtection(bool enabled)
        {
            throw new NotSupportedException("No open sense lead protection on this instrument.");
        }

        public abstract void SetIV(int channel, double voltage, double current);
        public abstract void SetOVP(double ovp); // NaN disables it
        public abstract void SetOCP(bool enabled);
        public abstract void SetOutputCompensation(OutputCompensationEnum comp);

        public abstract InstrumentState ReadState(bool measureCh2 = true, bool measureDVM = true);
        public abstract ProgramDetails ReadProgramDetails();

        public virtual InstrumentState ReadStatus()
        {
            throw new NotSupportedException("The status can only be read with the measurements.");
        }

        //
        // Display
        //
        public abstract void SetDisplayState(DisplayState state);
        public abstract void SetDisplayText(string val, bool clearIt = false);

        //
        // Measuring
        //
        public virtual void SetCurrentRange(double range)
        {
            WriteString("SENS:CURR:RANG " + range.ToString(CI));
        }

        public virtual void SetCurrentDetector(CurrentDetectorEnum detector)
        {
            WriteString("SENSe:CURRent:DETector " + (detector == CurrentDetectorEnum.DC ? "DC" : "ACDC"));
        }

        public virtual void SetMeasureWindowType(MeasWindowType type)
        {
            // Most instruments have no window setting
        }

        public virtual void StartMeasure(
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
            throw new NotSupportedException("Waveforms are not available on this instrument, use Logging instead.");
        }

        public virtual MeasArray EndMeasure(OutputEnum channel, SenseModeEnum mode, int triggerCount = 1)
        {
            throw new NotSupportedException("Waveforms are not available on this instrument, use Logging instead.");
        }

        public bool IsMeasurementFinished()
        {
            return (QueryInt("*ESR?") & 1) == 1;
        }

        public virtual void AbortMeasurement()
        {
            Query("ABORT;*OPC?");
        }

        public virtual void StartHistogram(SenseModeEnum mode, double interval, int bins, double low, double high)
        {
            throw new NotSupportedException("No histogram on this instrument.");
        }

        public virtual Histogram ReadHistogram()
        {
            throw new NotSupportedException("No histogram on this instrument.");
        }

        public abstract void StartLogging(OutputEnum channel, SenseModeEnum mode, double interval = 0);
        public abstract LoggerDatapoint[] EndLogging(OutputEnum channel, SenseModeEnum mode);
    }
}
