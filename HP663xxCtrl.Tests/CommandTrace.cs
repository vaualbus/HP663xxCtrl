using System;
using System.Collections.Generic;

namespace HP663xxCtrl.Tests
{
    // Prints every command each driver sends for each function, to compare before
    // and after a change of the drivers: HP663xxCtrl.Tests.exe trace > file
    static class CommandTrace
    {
        static readonly string[] Ids =
        {
            "HEWLETT-PACKARD,66319D,0,A.03.01", "HEWLETT-PACKARD,66319D,0,A.02.01",
            "HEWLETT-PACKARD,66309D,0,A.02.02", "HEWLETT-PACKARD,66309D,0,A.02.03", "HEWLETT-PACKARD,66309D,0,A.02.04", "HEWLETT-PACKARD,66321D,0,A.03.01",
            "HEWLETT-PACKARD,66332A,0,A.01.03", "KEITHLEY INSTRUMENTS INC.,MODEL 2304A,0,A01",
            "Keysight Technologies,B2961A,0,1.0", "Keysight Technologies,B2962A,0,1.0",
        };

        static FakeInstrument fake;
        static int printed;

        static void Step(string name, Func<object> action)
        {
            string result;
            try { result = Convert.ToString(action(), System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception ex) { result = ex.GetType().Name; }
            Console.WriteLine("  " + name + (string.IsNullOrEmpty(result) ? "" : " = " + result.Trim()));
            string[] log = fake.Commands();
            for (; printed < log.Length; printed++) Console.WriteLine("      " + log[printed]);
        }

        static void Step(string name, Action action)
        {
            Step(name, () => { action(); return null; });
        }

        public static void Run()
        {
            foreach (string id in Ids)
            {
                Console.WriteLine(id);
                fake = new FakeInstrument(id);
                printed = 0;
                IFastSMU d = null;
                Step("Connect", () =>
                {
                    d = K2304.SupportsIDN(id) ? new K2304(fake.Session)
                      : HP663xx.SupportsIDN(id) ? (IFastSMU)new HP663xx(fake.Session)
                      : new B296x(fake.Session);
                });
                Step("Capabilities", () => string.Join(" ", d.HasOutput2, d.OutputsTogether, d.HasDVM, d.HasOVP, d.HasOutputComp, d.HasHighAlwaysComp,
                    d.HasAcquisition, d.HasSenseProtection, d.HasTwoMeasureChannels, d.NumOfPresets));
                Step("ReadProgramDetails", () =>
                {
                    ProgramDetails p = d.ReadProgramDetails();
                    return string.Join(" ", p.ID.Trim(), p.swVersion, p.Enabled1, p.Enabled2, p.V1, p.I1, p.V2, p.I2, p.OVP, p.OVPVal, p.OCP,
                        p.MaxV1, p.MaxI1, p.MaxV2, p.MaxI2, p.I1Range, p.I1Ranges.Length, p.Detector, p.Compensation, p.SenseProtection);
                });
                Step("ReadState", () =>
                {
                    InstrumentState s = d.ReadState();
                    return string.Join(" ", s.V, s.I, s.V2, s.I2, s.DVM, s.OutputEnabled1, s.OutputEnabled2, s.OVP, s.OCP, s.IRange,
                        s.Flags.OVP, s.Flags.OCP, s.Flags.OVP2, s.Flags.OCP2, s.Flags.CV, s.Flags.CC);
                });
                Step("Reset", () => d.Reset());
                Step("Recover", () => d.Recover());
                foreach (bool on in new[] { true, false })
                {
                    Step("SetOCP " + on, () => d.SetOCP(on));
                    Step("SetSenseProtection " + on, () => d.SetSenseProtection(on));
                    Step("EnableOutput 1 " + on, () => d.EnableOutput(OutputEnum.Output_1, on));
                    Step("EnableOutput 2 " + on, () => d.EnableOutput(OutputEnum.Output_2, on));
                }
                foreach (OutputCompensationEnum c in Enum.GetValues(typeof(OutputCompensationEnum))) Step("Compensation " + c, () => d.SetOutputCompensation(c));
                foreach (CurrentDetectorEnum c in Enum.GetValues(typeof(CurrentDetectorEnum))) Step("Detector " + c, () => d.SetCurrentDetector(c));
                foreach (MeasWindowType c in Enum.GetValues(typeof(MeasWindowType))) Step("Window " + c, () => d.SetMeasureWindowType(c));
                foreach (DisplayState c in Enum.GetValues(typeof(DisplayState))) Step("Display " + c, () => d.SetDisplayState(c));
                foreach (ProgramOpType c in Enum.GetValues(typeof(ProgramOpType))) Step("ProgramOp " + c, () => d.ProgramOp(c, 2));
                Step("Text", () => d.SetDisplayText("abc"));
                Step("Clear text", () => d.SetDisplayText("", true));
                Step("ClearProtection", () => d.ClearProtection());
                Step("SetCurrentRange", () => d.SetCurrentRange(0.02));
                Step("SetIV 1", () => d.SetIV(1, 1.5, 0.25));
                if (d.HasOutput2) Step("SetIV 2", () => d.SetIV(2, 2.5, 0.125));
                Step("SetOVP", () => d.SetOVP(5.5));
                Step("SetOVP off", () => d.SetOVP(double.NaN));
                Step("GetOutputState", () => d.GetOutputState());
                Step("Errors", () => d.GetSystemErrorStr());
                foreach (SenseModeEnum m in Enum.GetValues(typeof(SenseModeEnum)))
                {
                    Step("StartMeasure " + m, () => d.StartMeasure(OutputEnum.Output_1, m, 4, 1e-4, 0.5, 0.1, 1, TriggerSlopeEnum.Positive, 3, MeasWindowType.Rect));
                    Step("IsMeasurementFinished", () => d.IsMeasurementFinished());
                    Step("EndMeasure " + m, () => { MeasArray a = d.EndMeasure(OutputEnum.Output_1, m); return a.TimeInterval + " " + a.Data[0].Length; });
                    Step("StartLogging " + m, () => d.StartLogging(OutputEnum.Output_1, m, 0.01));
                    Step("EndLogging " + m, () =>
                    {
                        LoggerDatapoint[] a = d.EndLogging(OutputEnum.Output_1, m);
                        return a.Length == 0 ? "none" : string.Join(" ", a[0].Mean, a[0].Min, a[0].Max, a[0].RMS, a[0].Low, a[0].High);
                    });
                    Step("AbortMeasurement", () => d.AbortMeasurement());
                    Step("RestoreOutState", () => d.RestoreOutState(OutputEnum.Output_1));
                }
                Step("Close", () => d.Close());
                Console.WriteLine("  closed " + fake.Disposed);
            }
        }
    }
}
