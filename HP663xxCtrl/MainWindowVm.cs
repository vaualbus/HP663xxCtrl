using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Input;
using GalaSoft.MvvmLight.CommandWpf;
using GalaSoft.MvvmLight;
using System.Windows;
using Microsoft.Win32;

namespace HP663xxCtrl  {

    public class MainWindowVm : ViewModelBase {

        public InstrumentWorker InstWorker;
        public Thread InstThread;

        // What the instrument is doing: this decides which controls are enabled.
        bool _IsConnected;
        public bool IsConnected {
            get { return _IsConnected; }
            set { Set(ref _IsConnected, value); UpdateEnabled(); }
        }
        bool _IsAcquiring;
        public bool IsAcquiring {
            get { return _IsAcquiring; }
            set { Set(ref _IsAcquiring, value); UpdateEnabled(); }
        }
        bool _IsLogging;
        public bool IsLogging {
            get { return _IsLogging; }
            set { Set(ref _IsLogging, value); UpdateEnabled(); }
        }
        bool _IsCounting; // histogram
        public bool IsCounting {
            get { return _IsCounting; }
            set { Set(ref _IsCounting, value); UpdateEnabled(); }
        }
        // Reset, recall and firmware download
        bool _IsWorking;
        public bool IsWorking {
            get { return _IsWorking; }
            set { Set(ref _IsWorking, value); UpdateEnabled(); }
        }
        public bool CanEdit {
            get { return IsConnected && !IsAcquiring && !IsLogging && !IsCounting && !IsWorking; }
        }
        public bool CanAcquire {
            get { return CanEdit && HasAcquisition; }
        }
        public bool CanCount {
            get { return CanEdit && HasHistogram; }
        }
        void UpdateEnabled() {
            RaisePropertyChanged("CanCount");
            RaisePropertyChanged("CanEdit");
            RaisePropertyChanged("CanAcquire");
        }

        // What the instrument has
        bool _HasAcquisition;
        public bool HasAcquisition {
            get { return _HasAcquisition; }
            set { Set(ref _HasAcquisition, value); UpdateEnabled(); }
        }
        bool _HasOutputComp;
        public bool HasOutputComp {
            get { return _HasOutputComp; }
            set { Set(ref _HasOutputComp, value); }
        }
        bool _HasHighAlwaysComp;
        public bool HasHighAlwaysComp {
            get { return _HasHighAlwaysComp; }
            set { Set(ref _HasHighAlwaysComp, value); }
        }
        bool _HasLocalRemoteComp;
        public bool HasLocalRemoteComp {
            get { return _HasLocalRemoteComp; }
            set { Set(ref _HasLocalRemoteComp, value); }
        }
        bool _HasSenseProtection;
        public bool HasSenseProtection {
            get { return _HasSenseProtection; }
            set { Set(ref _HasSenseProtection, value); }
        }
        bool _HasHistogram;
        public bool HasHistogram {
            get { return _HasHistogram; }
            set { Set(ref _HasHistogram, value); UpdateEnabled(); }
        }
        bool _HasTemperatures;
        public bool HasTemperatures {
            get { return _HasTemperatures; }
            set { Set(ref _HasTemperatures, value); }
        }
        bool _HasTwoMeasureChannels;
        public bool HasTwoMeasureChannels {
            get { return _HasTwoMeasureChannels; }
            set { Set(ref _HasTwoMeasureChannels, value); }
        }
        bool _HasDVM = true;
        public bool HasDVM {
            get { return _HasDVM; }
            set { Set(ref _HasDVM, value); }
        }
        bool _HasOVP = true;
        public bool HasOVP {
            get { return _HasOVP; }
            set { Set(ref _HasOVP, value); }
        }
        Current[] _I1Ranges = new Current[0];
        public Current[] I1Ranges {
            get { return _I1Ranges; }
            set { this.Set(ref _I1Ranges, value); }
        }

        bool _HasChannel2 = true;
        public bool HasChannel2 {
            get { return _HasChannel2; }
            set { Set(ref _HasChannel2, value); }
        }

        // One switch for both outputs, the one of output 1
        bool _OutputsTogether;
        public bool OutputsTogether {
            get { return _OutputsTogether; }
            set { Set(ref _OutputsTogether, value); Output1Switch = value ? "Both outputs on" : "Output 1 on"; HasOutput2Switch = !value; }
        }
        string _Output1Switch = "Output 1 on";
        public string Output1Switch {
            get { return _Output1Switch; }
            private set { Set(ref _Output1Switch, value); }
        }
        bool _HasOutput2Switch = true;
        public bool HasOutput2Switch {
            get { return _HasOutput2Switch; }
            private set { Set(ref _HasOutput2Switch, value); }
        }

        private double _OVPLevel = 20;
        public double OVPLevel {
            get { return _OVPLevel; }
            set { Set(ref _OVPLevel, value); }
        }

        private double _V1 = 0.0;
        public double V1 {
            get { return _V1; }
            set { Set(ref _V1, value); }
        }

        private double _I1 = 0.02;
        public double I1 {
            get { return _I1; }
            set { Set(ref _I1, value); }
        }


        private double _V2 = 0.0;
        public double V2 {
            get { return _V2; }
            set { Set(ref _V2, value); }
        }

        private double _I2 = 0.02;
        public double I2 {
            get { return _I2; }
            set { Set(ref _I2, value); }
        }
        private double _AcqDuration = 0.1;
        public double AcqDuration {
            get { return _AcqDuration; }
            set { Set(ref _AcqDuration, value); }
        }
        private int _AcqNumPoints = 1024;
        public int AcqNumPoints {
            get { return _AcqNumPoints; }
            set { Set(ref _AcqNumPoints, value); }
        }

        private int _AcqSegments = 1;
        public int AcqSegments {
            get { return _AcqSegments; }
            set { Set(ref _AcqSegments, value); }
        }

        private double _TriggerHysteresis = 0.0;
        public double TriggerHysteresis {
            get { return _TriggerHysteresis; }
            set { Set(ref _TriggerHysteresis, value); }
        }
        private double _TriggerLevel = 0.0;
        public double TriggerLevel {
            get { return _TriggerLevel; }
            set { Set(ref _TriggerLevel, value); }
        }
        private int _TriggerOffset = 0;
        public int TriggerOffset {
            get { return _TriggerOffset; }
            set { Set(ref _TriggerOffset, value); }
        } 
        
        private double _LogInterval = 0;
        public double LogInterval {
            get { return _LogInterval; }
            set { Set(ref _LogInterval, value); }
        }

        private double _HistogramInterval = 0;
        public double HistogramInterval {
            get { return _HistogramInterval; }
            set { Set(ref _HistogramInterval, value); }
        }
        private int _HistogramBins = 1024;
        public int HistogramBins {
            get { return _HistogramBins; }
            set { Set(ref _HistogramBins, value); }
        }
        private double _HistogramLow = 0;
        public double HistogramLow {
            get { return _HistogramLow; }
            set { Set(ref _HistogramLow, value); }
        }
        private double _HistogramHigh = 0;
        public double HistogramHigh {
            get { return _HistogramHigh; }
            set { Set(ref _HistogramHigh, value); }
        }

        // Settings to send to the instrument when Apply is pressed.
        public ProgramDetails BuildProgram(bool enabled1, bool enabled2, bool ocp, bool ovp) {
            ProgramDetails details = new ProgramDetails();
            details.Enabled1 = enabled1;
            details.Enabled2 = HasChannel2 && (OutputsTogether ? enabled1 : enabled2);
            details.OCP = ocp;
            details.OVP = ovp;
            details.OVPVal = ovp ? OVPLevel : double.NaN;
            details.V1 = V1;
            details.I1 = I1;
            details.HasOutput2 = HasChannel2;
            if (HasChannel2) {
                details.V2 = V2;
                details.I2 = I2;
            }
            return details;
        }

        // The range in the list nearest to what the instrument answers: its full
        // scale, 3.07 for the 3 A range. -1 for an empty list.
        public static int RangeIndex(double[] ranges, double value) {
            int best = -1;
            for (int i = 0; i < ranges.Length; i++) {
                if (best < 0 || Math.Abs(ranges[i] - value) < Math.Abs(ranges[best] - value))
                    best = i;
            }
            return best;
        }

        // In the format of the PC, like the other files
        public static void WriteHistogram(TextWriter file, Histogram histogram) {
            string sep = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
            file.WriteLine("SenseMode" + sep + histogram.Mode);
            file.WriteLine("SamplingPeriod" + sep + histogram.Interval);
            file.WriteLine("Seconds" + sep + histogram.Seconds);
            file.WriteLine("From" + sep + "To" + sep + "Count" + sep + "Percent");
            double[] percent = histogram.Percent();
            for (int i = 0; i < percent.Length; i++)
                file.WriteLine(histogram.Level(i) + sep + histogram.Level(i + 1) + sep + histogram.Counts[i] + sep + percent[i]);
        }

        // True when a protection has switched output 1 off.
        public static bool IsTripped1(InstrumentState state) {
            return state.Flags.OVP || state.Flags.OCP || state.Flags.OverTemperature || state.Flags.RemoteInhibit ||
                   state.Flags.OpenSenseLead || state.Flags.Fuse;
        }

        public static bool IsTripped2(InstrumentState state) {
            return state.Flags.OVP2 || state.Flags.OCP2;
        }

        // Text of the badge of output 1
        // "OVER" for a reading over the measuring range
        public static string ReadingText(double value, string format) {
            return double.IsInfinity(value) ? "OVER" : value.ToString(format);
        }

        // For the big readings: dashes for what is not measured now
        public static string LiveText(double value, string format, bool approximate) {
            if (double.IsNaN(value)) return "-.---";
            return (approximate ? "~" : "") + ReadingText(value, format);
        }

        public static string StatusText1(InstrumentState state) {
            if (IsTripped1(state)) {
                string text = "TRIPPED:";
                if (state.Flags.OVP) text += " OVP";
                if (state.Flags.OCP) text += " OCP";
                if (state.Flags.OverTemperature) text += " OVERTEMP";
                if (state.Flags.RemoteInhibit) text += " INHIBIT";
                if (state.Flags.OpenSenseLead) text += " OPEN SENSE";
                if (state.Flags.Fuse) text += " FUSE BLOWN";
                return text;
            }
            if (!state.OutputEnabled1) return "OFF";
            if (state.Flags.Unregulated) return "UNREGULATED";
            if (state.Flags.CCPositive) return "ON  CC+";
            if (state.Flags.CCNegative) return "ON  CC-";
            if (state.Flags.CC) return "ON  CC";
            if (state.Flags.CV) return "ON  CV";
            return "ON";
        }

        public static string StatusText2(InstrumentState state) {
            if (IsTripped2(state)) {
                return "TRIPPED:" + (state.Flags.OVP2 ? " OVP" : "") + (state.Flags.OCP2 ? " OCP" : "");
            }
            if (!state.OutputEnabled2) return "OFF";
            if (state.Flags.Unregulated2) return "UNREGULATED";
            if (state.Flags.CC2) return "ON  CC";
            if (state.Flags.CV2) return "ON  CV";
            // A trip of output 1 cuts output 2 too, and its setting stays on
            if (IsTripped1(state)) return "OFF: OUTPUT 1 TRIPPED";
            return "ON";
        }

        public ICommand DLFirmwareCommand { get; private set; }
        void DLFirmware() {
            SaveFileDialog sfd = new SaveFileDialog();
            sfd.Filter = "Binary file (*.bin)|*.bin|All Files (*.*)|*.*";
            var result = sfd.ShowDialog();
            if (!result.HasValue || result == false)
                return;
            if (InstWorker == null) {
                MessageBox.Show("The instrument has been disconnected.");
                return;
            }
            IsWorking = true;
            InstWorker.StopAcquireRequested = false;
            InstWorker.RequestDLFirmware(sfd.FileName);
            InstWorker.RequestProgramDetails(); // its answer clears IsWorking
        }

        bool CanDownloadFirmware() {
            return CanEdit;
        }
        public MainWindowVm() {
            DLFirmwareCommand = new RelayCommand(DLFirmware, CanDownloadFirmware);
        }
    }
}
