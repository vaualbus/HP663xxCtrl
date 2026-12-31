using System;


using Ivi.Visa;

namespace HP663xxCtrl {
    class K2304 : ScpiSupply
    {
        [Flags]
        public enum MeasurementEventEnum
        {
            ReadingOverflow = 8,
            PulseTriggertimeout = 16,
            ReadingAvailable = 32,
            BufferFull = 512
        }
        [Flags]
        public enum QuestionableEventEnum
        {
            CalibrationSummary = 256, // invalid calibration
        }
        [Flags]
        public enum OperationStatusEnum
        {
            CC = 8,
            CurrentLimitTripped = 16,
            HeatSinkShutdown = 32,
            PowerSupplyShutdown = 64
        }
        [Flags]
        public enum StatusByteEnum
        {
            MeasurementSummary = 1,
            ErrorAvailable = 4,
            QuestionableStatusSummary = 8,
            MessageAvailable = 16,
            EventSTB = 32,
            MasterStatusSummary = 64,
            OperationStatusSummary = 128
        }

        private double LFrequency;
        public override ProgramDetails ReadProgramDetails()
        {
            ProgramDetails details = new ProgramDetails()
            {
                OVP = false, // no OVP on this unit
                OVPVal = Double.NaN,
                HasDVM = HasDVM,
                HasOutput2 = HasOutput2,
                HasOVP = this.HasOVP,
                I1Ranges = new double[] { 0.005, 5 },
                ID = ID,
                swVersion = swVersion
            };

            details.Enabled1 = (Query("OUTP?").Trim().StartsWith("1"));
            details.Enabled2 = false;

            details.V1 = double.Parse(Query("VOLT?").Trim(), CI);
            details.I1 = double.Parse(Query(":CURR:LIMIT?").Trim(), CI);
            details.OCP = (Query(":CURR:LIMIT:TYPE?").Trim() == "TRIP");
            
            // Maximums
            details.MaxV1 = double.Parse(Query("VOLT? MAX").Trim(), CI);
            details.MaxI1 = double.Parse(Query(":SENSE:CURRENT:RANGE? MAX"), CI);

            details.I1Range = Double.Parse(Query(":sense:curr:range?").Trim(), CI);

            details.Detector = CurrentDetectorEnum.ACDC;

            return details;
        }

        public override InstrumentState ReadState(bool measureCh2 = true, bool measureDVM = true)
        {
            InstrumentState ret = new InstrumentState();
            DateTime start = DateTime.Now;
            
            ret.Flags = DecodeFlags(
                (OperationStatusEnum)int.Parse(Query("stat:oper:cond?"), CI),
                (QuestionableEventEnum)int.Parse(Query(":stat:ques:cond?"), CI));
            
            ret.IRange = double.Parse(Query(":sense:curr:range?"), CI);
            ret.OutputEnabled1 = Query("OUTP?").Trim() == "1";
            ret.OutputEnabled2 = false; // only one output
            ret.OVP = false;
            ret.OCP = (Query(":CURR:LIMIT:TYPE?").Trim() == "TRIP");
            WriteString("SENSE:NPLC 1;AVERAGE 1");
            
            // Channel is about 30 ms
            // RMS is also available using MEAS:DVM:ACDC
            if (measureDVM && HasDVM)
            {
                ret.DVM = QueryDouble("MEAS:DVM?")[0]; // 2048*(15.6us) => 50 ms
            }
            else
            {
                ret.DVM = Double.NaN;
            }

            ret.V = QueryDouble("MEAS:VOLT?")[0];
            ret.I = QueryDouble("MEAS:CURR?")[0];
            ret.V2 = double.NaN;
            ret.I2 = double.NaN;

            ret.duration = DateTime.Now.Subtract(start).TotalMilliseconds;
            return ret;
        }

        protected StatusFlags DecodeFlags(OperationStatusEnum opFlags, QuestionableEventEnum questFlags)
        {
            StatusFlags flags = new StatusFlags();
            flags.Calibration = questFlags.HasFlag(QuestionableEventEnum.CalibrationSummary);
            flags.CC = opFlags.HasFlag(OperationStatusEnum.CC);
            flags.OCP = opFlags.HasFlag(OperationStatusEnum.CurrentLimitTripped);
            flags.OverTemperature = opFlags.HasFlag(OperationStatusEnum.HeatSinkShutdown);
            flags.MeasurementOverload = opFlags.HasFlag(OperationStatusEnum.PowerSupplyShutdown);
            return flags;
        }

        protected override void ClearErrors()
        {
            WriteString("SYSTEM:CLEAR");

        }

        System.Diagnostics.Stopwatch DLogStopwatch;
        public override void StartLogging(OutputEnum channel, SenseModeEnum mode, double interval)
        {
            string modeString;
            double nplc = (interval - 400e-6) * 0.9;

            nplc = nplc / (1 / LFrequency);
            if (nplc < 0.01)
            {
                nplc = 0.01;
            }
            else if (nplc > 10)
            {
                nplc = 10.0;
            }
            else if (nplc > 1)
            {
                nplc = Math.Floor(nplc);
            }

            if (mode == SenseModeEnum.DVM && !HasDVM)
            {
                throw new Exception();
            }

            switch (mode)
            {
                case SenseModeEnum.CURRENT: { modeString = "CURR"; } break;
                case SenseModeEnum.VOLTAGE: { modeString = "VOLT"; } break;
                case SenseModeEnum.DVM: { modeString = "DVM"; } break;
                default: { throw new InvalidOperationException("Unknown transient measurement mode"); }
            }

            // Immediate always has a trigger count of 1
            WriteString("SENSe:FUNCtion \"" + modeString + "\"");
            WriteString("SENS:NPLC " + nplc.ToString(CI));
            DLogStopwatch = new System.Diagnostics.Stopwatch();
            DLogStopwatch.Start();
            Query("*OPC?");
        }

        public override LoggerDatapoint[] EndLogging(OutputEnum channel, SenseModeEnum mode)
        {
            LoggerDatapoint ret = new LoggerDatapoint();
            double[] rsp;
            switch (mode)
            {
                case SenseModeEnum.CURRENT:
                {
                    rsp = QueryDouble("MEAS:CURR?");
                    //parts = rsp.Split(new char[] { ';' });
                    ret.Mean = rsp[0];
                    // K2304A doesn't support these other things
                    ret.Min = ret.Max = ret.RMS = ret.Mean;
                    /* ret.Min = double.Parse(parts[1], CI);
                     ret.Max = double.Parse(parts[2], CI);
                     ret.RMS = double.Parse(parts[3], CI);*/
                } break;

                case SenseModeEnum.VOLTAGE:
                {
                    rsp = QueryDouble("MEAS:VOLT?");
                    ret.Mean = rsp[0];
                    /* ret.Min = double.Parse(parts[1], CI);
                     ret.Max = double.Parse(parts[2], CI);
                     ret.RMS = double.Parse(parts[3], CI);*/
                } break;

                case SenseModeEnum.DVM:
                {
                    rsp = QueryDouble("MEAS:DVM?");
                    ret.Mean = rsp[0];
                    /* ret.Min = double.Parse(parts[1], CI);
                        ret.Max = double.Parse(parts[2], CI);
                        ret.RMS = double.Parse(parts[3], CI);*/
                } break;
            }

            ret.t = DLogStopwatch.Elapsed.TotalSeconds;
            ret.RecordTime = DateTime.Now;
            return new LoggerDatapoint[] { ret };
        }

        public override void AbortMeasurement()
        {
            // Every reading is a complete MEASure query: nothing keeps running, and
            // the 2304A has no ABORt command.
        }

        public override void SetIV(int channel, double voltage, double current)
        {
            WriteString("VOLT " + voltage.ToString(CI));
            WriteString("CURR:LIMIT " + current.ToString(CI));
        }
        public override void SetOVP(double ovp)
        {
            throw new NotSupportedException("The 2304A has no OVP.");
        }
        public override void SetOCP(bool enabled)
        {
            WriteString("CURR:LIMIT:TYPE " + (enabled ? "TRIP" : "LIMIT"));
        }
        public static bool SupportsIDN(string idn)
        {
            return idn.Contains("2304A,");
        }
        // Waveforms: the 2304A has no trigger system like the HP supplies, its pulse
        // measurements work in another way and are not written yet.
        public K2304(IMessageBasedSession visaDev) : base(visaDev)
        {
            HasDVM = true;

            dev.TerminationCharacter = (byte)0x0a;
            dev.TerminationCharacterEnabled = false;

            if (dev is IGpibSession)
            {
                ((IGpibSession)dev).SendRemoteLocalCommand(GpibInstrumentRemoteLocalMode.AssertRen);
            }
            WriteString("STATUS:PRESET"); // Clear PTR/NTR/ENABLE register

            WriteString("*CLS"); // clear status registers
            ClearErrors();
            WriteString("FORMAT ASCII"); // Single seems broken, so does double?!
            //WriteString("FORMat:BORDer NORMAL");
            LFrequency = Double.Parse(Query("SYSTEM:LFRequency?"), CI);
        }

        // Usually use low capacitance mode, so it's always stable. Manual says high requires C_in >5uF
        public override void SetOutputCompensation(OutputCompensationEnum comp)
        {
            switch (comp)
            {
                case OutputCompensationEnum.Low:
                {
                    WriteString("OUTPUT:TYPE LOW");
                } break;

                case OutputCompensationEnum.High:
                {
                    WriteString("OUTPUT:TYPE HIGH");
                } break;
            }
        }

        // Waits until the answer is ready before reading it
        protected override string ReadString()
        {
            StatusByteEnum status = (StatusByteEnum)dev.ReadStatusByte();
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            while (!status.HasFlag(StatusByteEnum.MessageAvailable))
            {
                if (waiting.ElapsedMilliseconds > 5000)
                {
                    throw new TimeoutException("The 2304A did not answer.");
                }
                System.Threading.Thread.Sleep(1);
                status = (StatusByteEnum)dev.ReadStatusByte();
            };
            string ret = dev.FormattedIO.ReadLine();
            return ret;
        }

        public override void SetDisplayState(DisplayState state)
        {
            WriteString(":DISP:ENAB " + (state == DisplayState.ON ? "ON" : "OFF"));
        }

        public override void SetDisplayText(string val, bool clearIt = false)
        {
            if (clearIt)
            {
                WriteString(":DISP:TEXT:STAT OFF");
            }
            else
            {
                WriteString($":DISP:TEXT:DATA \"{val}\"");
                WriteString(":DISP:TEXT:STAT ON");
            }
        }
    }
}
