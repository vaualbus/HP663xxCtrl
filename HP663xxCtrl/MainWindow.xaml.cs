using System;
using System.Collections.Generic;
using System.Diagnostics;
using Color = System.Drawing.Color;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Border = System.Windows.Controls.Border;
using ZedGraph;

namespace HP663xxCtrl {
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window {

        MainWindowVm VM;

        bool ZedgraphLoggingMode = false;
        bool ChooseLogOutput = false; // on the first settings read after connecting

        AcquisitionData AcqDataRecord = null;

        Histogram HistogramRecord = null;  // the last one read
        bool ShowingHistogram = false;     // in the graph

        DisplayState DisplayState = DisplayState.ON; // what the front panel display is now

        // True while the controls are being set from the instrument, so that they do
        // not send the same settings back.
        private bool UpdatingControls;
        private DateTime ConnectTime;

        public MainWindow() {
            InitializeComponent();
            float zgcSizeScale = 1.2f;
            zgc.GraphPane.IsFontsScaled = false;
            zgc.GraphPane.IsPenWidthScaled = false;

            zgc.GraphPane.Margin.All = zgc.GraphPane.Margin.Top * zgcSizeScale;

            zgc.GraphPane.XAxis.Scale.FontSpec.Size *= zgcSizeScale;
            zgc.GraphPane.XAxis.Title.FontSpec.Size *= zgcSizeScale;

            zgc.GraphPane.YAxis.Title.FontSpec.Size *= zgcSizeScale;
            zgc.GraphPane.YAxis.Scale.FontSpec.Size *= zgcSizeScale;

            zgc.GraphPane.Legend.FontSpec.Size *= zgcSizeScale;
            zgc.GraphPane.Title.IsVisible = false;
            zgc.GraphPane.XAxis.Title.Text = "Time (s)";

            VM = (MainWindowVm)DataContext;

            //
            // Add default intr address ( my home setup (: )
            //
            AddressComboBox.Items.Add("ASRL19::INSTR");
            AddressComboBox.Items.Add("GPIB0::5::INSTR");
            AddressComboBox.Items.Add("GPIB0::10::INSTR");
            AddressComboBox.Items.Add(SimulatedSupply.Address);
            AddressComboBox.SelectedIndex = 0;

            ApplyTheme(Properties.Settings.Default.Theme);
        }

        private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
        {
            string themeName = (string)((MenuItem)sender).Tag;
            ApplyTheme(themeName);

            Properties.Settings.Default.Theme = themeName;
            Properties.Settings.Default.Save();
        }

        private static readonly Dictionary<string, string> ThemeFiles = new Dictionary<string, string>
        {
            { "Light", "Themes/LightTheme.xaml" },
            { "Dark", "Themes/DarkTheme.xaml" },
            { "Blue", "Themes/BlueTheme.xaml" },
            { "SolarizedDark", "Themes/SolarizedDarkTheme.xaml" },
            { "SolarizedLight", "Themes/SolarizedLightTheme.xaml" },
            { "Nord", "Themes/NordTheme.xaml" },
        };

        private void ApplyTheme(string themeName)
        {
            if (!ThemeFiles.TryGetValue(themeName, out string themeFile))
            {
                themeName = "Light";
                themeFile = ThemeFiles[themeName];
            }

            var newDict = new ResourceDictionary { Source = new Uri(themeFile, UriKind.Relative) };

            var appResources = Application.Current.Resources;
            var oldDict = appResources.MergedDictionaries.FirstOrDefault(d =>
                d.Contains("WindowBackgroundBrush"));

            if (oldDict != null)
            {
                appResources.MergedDictionaries.Remove(oldDict);
            }
            appResources.MergedDictionaries.Add(newDict);

            foreach (MenuItem item in ThemeMenu.Items)
            {
                item.IsChecked = (string)item.Tag == themeName;
            }

            ApplyGraphTheme();
            ApplyTitleBarTheme();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        // Dark title bar for the dark themes (Windows 10 2004 and later, others ignore it)
        private void ApplyTitleBarTheme()
        {
            const int UseDarkTitleBar = 20;
            var back = ((System.Windows.Media.SolidColorBrush)FindResource("WindowBackgroundBrush")).Color;
            int dark = back.R + back.G + back.B < 3 * 128 ? 1 : 0;
            try
            {
                DwmSetWindowAttribute(new WindowInteropHelper(this).EnsureHandle(), UseDarkTitleBar, ref dark, sizeof(int));
            }
            catch (DllNotFoundException) { }
        }

        private void ApplyGraphTheme()
        {
            var backColor = ToDrawingColor((System.Windows.Media.Color)FindResource("GraphBackColor"));
            var foreColor = ToDrawingColor((System.Windows.Media.Color)FindResource("GraphForeColor"));

            var pane = zgc.GraphPane;
            zgc.BackColor = backColor;
            pane.Fill = new Fill(backColor);
            pane.Chart.Fill = new Fill(backColor);

            pane.Title.FontSpec.FontColor = foreColor;

            foreach (var axis in new[] { (Axis)pane.XAxis, pane.YAxis })
            {
                axis.Color = foreColor;
                axis.Scale.FontSpec.FontColor = foreColor;
                axis.Title.FontSpec.FontColor = foreColor;
                axis.MajorTic.Color = foreColor;
                axis.MinorTic.Color = foreColor;
                axis.MajorGrid.IsVisible = true;
                axis.MajorGrid.IsZeroLine = false;
                axis.MajorGrid.DashOff = 0;
                axis.MajorGrid.Color = Color.FromArgb(40, foreColor);
            }
            pane.Border.IsVisible = false;
            pane.Chart.Border.Color = Color.FromArgb(90, foreColor);
            pane.Legend.Fill = new Fill(backColor);
            pane.Legend.Border.IsVisible = false;
            pane.Legend.FontSpec.FontColor = foreColor;
            pane.Legend.FontSpec.Fill = new Fill(backColor);

            zgc.Invalidate();
        }

        private static System.Drawing.Color ToDrawingColor(System.Windows.Media.Color c)
        {
            return System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);
        }

        private const float CurveWidth = 2;

        // Readable on the dark and on the light themes
        static readonly Color[] CurveColors = new[] {
            Color.FromArgb(47, 128, 237),   // Blue
            Color.FromArgb(224, 123, 0),    // Orange
            Color.FromArgb(46, 160, 98),    // Green
            Color.FromArgb(221, 68, 68),    // Red
            Color.FromArgb(155, 109, 214),  // Purple
            Color.FromArgb(20, 158, 176),   // Cyan
            Color.FromArgb(214, 88, 160),   // Pink
            Color.FromArgb(150, 130, 40),   // Olive
        };

        private void ConnectButton_Click(object sender, RoutedEventArgs e) {
            if (VM.InstWorker != null) {
                // The second click of a double click on Connect
                if ((DateTime.Now - ConnectTime).TotalSeconds < 1)
                    return;

                ShowConnection("Disconnecting...", "WarnBrush");
                ConnectButton.IsEnabled = false;
                VM.InstWorker.RequestShutdown();
                return;
            }

            ConnectTime = DateTime.Now;
            InstrumentWorker worker = new InstrumentWorker(AddressComboBox.Text.Trim());
            VM.InstWorker = worker;

            // The worker raises these on its own thread
            worker.WorkerDone += (s, args) => OnWindowThread(HandleWorkerDone);
            worker.NewState += (s, state) => OnWindowThread(() => UpdateStateLabels(state));
            worker.DataAcquired += (s, data) => OnWindowThread(() => HandleDataAcquired(data));
            worker.ProgramDetailsReadback += (s, details) => OnWindowThread(() => HandleProgramDetailsReadback(details));
            ChooseLogOutput = true;
            worker.LogerDatapointAcquired += (s, points) => OnWindowThread(() => HandleLogDatapoint(points));
            worker.HistogramRead += (s, histogram) => OnWindowThread(() => HandleHistogram(histogram));
            worker.WarningChanged += (s, text) => OnWindowThread(() => ShowWarning(text));
            worker.ErrorOccurred += (s, text) => OnWindowThread(() => HandleError(text));
            worker.ErrorsRead += (s, text) => OnWindowThread(() => ErrorLog.Text = "Instrument errors: " + text);
            worker.FirmwareProgress += (s, percent) => OnWindowThread(() => ActivityText.Text = $"Reading firmware {percent} %");
            worker.StateChanged += (s, data) => OnWindowThread(() => HandleStateChanged(data));

            ErrorLog.Text = "";
            ShowConnection("Connecting...", "WarnBrush");
            ConnectButton.IsEnabled = false;
            AddressComboBox.IsEnabled = false;

            VM.InstThread = new Thread(worker.ThreadMain);
            VM.InstThread.IsBackground = true;
            VM.InstThread.Name = "Instrument Worker";
            VM.InstThread.Start();
        }

        private void OnWindowThread(Action action) {
            Dispatcher.BeginInvoke(action);
        }

        private void ShowConnection(string text, string brush) {
            ConnectionStatusText.Text = text;
            ConnectionDot.Fill = (Brush)FindResource(brush);
        }

        private void HandleWorkerDone() {
            VM.InstThread = null;
            VM.InstWorker = null;
            ConnectButton.Content = "Connect";
            ConnectButton.IsEnabled = true;
            AddressComboBox.IsEnabled = true;
        }

        private void HandleError(string text) {
            ErrorLog.Text = DateTime.Now.ToString("HH:mm:ss") + "  " + text;
            VM.IsWorking = false;
            ActivityText.Text = "Error";
        }

        private void HandleStateChanged(InstrumentWorker.StateEventData data) {
            switch (data.State) {
                case InstrumentWorker.StateEnum.Connected:
                    // Also raised at the end of every measurement
                    ShowConnection("Connected", "GoodBrush");
                    // Do not leave the keyboard on a button that now says Disconnect
                    if (ConnectButton.IsKeyboardFocused || !VM.IsConnected)
                        Focus();
                    ConnectButton.Content = "Disconnect";
                    ConnectButton.IsEnabled = true;
                    ActivityText.Text = "Idle";

                    VM.HasChannel2 = data.HasSeprateEnableChannels;
                    VM.OutputsTogether = data.OutputsTogether;
                    VM.HasDVM = data.HasDVM;
                    VM.HasAcquisition = data.HasAcquisition;
                    VM.HasOutputComp = data.HasOutputCompensation;
                    VM.HasHighAlwaysComp = data.HasHighAlwaysComp;
                    VM.HasLocalRemoteComp = data.HasLocalRemoteComp;
                    VM.HasTwoMeasureChannels = data.HasTwoMeasureChannels;
                    VM.HasSenseProtection = data.HasSenseProtection;
                    VM.HasTemperatures = data.HasTemperatures;
                    VM.HasHistogram = data.HasHistogram;
                    if (!data.HasTwoMeasureChannels) {
                        AcqOutChannel1.IsChecked = true;
                    }
                    if (!data.HasSeprateEnableChannels)
                        LogOutChannel1.IsChecked = true;
                    if (!data.HasDVM && LogDVMRadioButton.IsChecked.Value)
                        LogCurrentRadioButton.IsChecked = true;
                    if (!data.HasDVM && HistogramDVMRadioButton.IsChecked.Value)
                        HistogramCurrentRadioButton.IsChecked = true;

                    if (InstrumentProgramsList.Items.Count != data.NumOfPresetPrograms) {
                        InstrumentProgramsList.Items.Clear();
                        for (int i = 0; i < data.NumOfPresetPrograms; i++)
                            InstrumentProgramsList.Items.Add((i + 1).ToString());
                        InstrumentProgramsList.SelectedIndex = 0;
                    }

                    VM.IsAcquiring = false;
                    VM.IsLogging = false;
                    VM.IsCounting = false;
                    VM.IsConnected = true;
                    UpdateSaveButtons();
                    break;

                case InstrumentWorker.StateEnum.Measuring:
                    ActivityText.Text = VM.IsLogging ? "Logging..." : VM.IsCounting ? "Counting..." : "Measuring...";
                    break;

                case InstrumentWorker.StateEnum.ConnectionFailed:
                    ShowNotConnected("Connection failed", "BadBrush");
                    break;

                case InstrumentWorker.StateEnum.Disconnected:
                    // Comes after ConnectionFailed too: leave that on screen
                    if (VM.IsConnected)
                        ShowNotConnected("Disconnected", "OffBrush");
                    break;
            }
        }

        private void ShowWarning(string text) {
            WarningText.Text = text;
            WarningBar.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowNotConnected(string text, string brush) {
            ShowConnection(text, brush);
            VM.IsConnected = false;
            VM.IsAcquiring = false;
            VM.IsLogging = false;
            VM.IsCounting = false;
            VM.IsWorking = false;
            VM.HasTemperatures = false;
            TemperatureText.Text = "";
            ModelText.Text = "";
            ActivityText.Text = "Idle";
            UpdateSaveButtons();

            // An old reading must not look like a present one
            Ch1VLabel.Text = Ch2VLabel.Text = DVMVLabel.Text = "-.---";
            Ch1ILabel.Text = Ch2ILabel.Text = "-.----";
            Ch1PeakText.Visibility = Visibility.Collapsed;
            ShowWarning("");
            ShowBadge(Ch1Badge, Ch1StatusLabel, "--", false, false);
            ShowBadge(Ch2Badge, Ch2StatusLabel, "--", false, false);
        }

        // Data can be saved when there is some, connected or not
        private void UpdateSaveButtons() {
            SaveAcquireButton.IsEnabled = !VM.IsAcquiring && AcqDataRecord != null && AcqDataRecord.DataSeries.Count != 0;
            SaveHistogramButton.IsEnabled = !VM.IsCounting && HistogramRecord != null;
            SaveLogDataButton.IsEnabled = !VM.IsLogging && ZedgraphLoggingMode && zgc.GraphPane.CurveList.Any(x => x.Points.Count > 0);
        }

        private OutputEnum GetSelectedChannel() {
            bool second = ControlTabs.SelectedItem == LoggingTabItem ? LogOutChannel2.IsChecked.Value : AcqOutChannel2.IsChecked.Value;
            return second ? OutputEnum.Output_2 : OutputEnum.Output_1;
        }

        private void UpdateStateLabels(InstrumentState state)
        {
            bool about = state.Approximate;
            Ch1VLabel.Text = MainWindowVm.LiveText(state.V, state.RoughV ? "F1" : about ? "F2" : "F3", about || state.RoughV);
            if (state.IRange > 1.1)
            {
                Ch1ILabel.Text = MainWindowVm.LiveText(state.I, about ? "F2" : "F4", about);
                Ch1IUnit.Text = "A";
            }
            else
            {
                Ch1ILabel.Text = MainWindowVm.LiveText(state.I * 1000, about ? "F1" : "F3", about);
                Ch1IUnit.Text = "mA";
            }
            Ch1PeakText.Text = state.PeakI.HasValue ? $"Highest since the start: {state.PeakI.Value:F3} A" : "";
            Ch1PeakText.Visibility = state.PeakI.HasValue ? Visibility.Visible : Visibility.Collapsed;
            ShowBadge(Ch1Badge, Ch1StatusLabel, MainWindowVm.StatusText1(state), state.OutputEnabled1, MainWindowVm.IsTripped1(state));

            Ch2VLabel.Text = MainWindowVm.LiveText(state.V2, "F3", false);
            Ch2ILabel.Text = MainWindowVm.LiveText(state.I2, "F4", false); // Always in amps
            ShowBadge(Ch2Badge, Ch2StatusLabel, MainWindowVm.StatusText2(state), state.OutputEnabled2, MainWindowVm.IsTripped2(state));

            DVMVLabel.Text = MainWindowVm.LiveText(state.DVM, about ? "F2" : "F3", about);
            if (!double.IsNaN(state.AirTemperature)) // not measured during a log
                TemperatureText.Text = $"Air {state.AirTemperature:F0} \u00B0C    Heatsink {state.HeatsinkTemperature:F0} \u00B0C";
        }

        // Grey: off. Green: regulating the voltage. Orange: current limit or not regulated. Red: tripped.
        private void ShowBadge(Border badge, TextBlock label, string text, bool on, bool tripped)
        {
            string brush = "OffBrush";
            if (tripped) brush = "BadBrush";
            else if (on && !text.StartsWith("OFF")) brush = text.Contains("CC") || text.Contains("UNREG") ? "WarnBrush" : "GoodBrush";
            badge.Background = (Brush)FindResource(brush);
            label.Text = text;
        }

        int currentColorIdx = 0;

        private void HandleDataAcquired(MeasArray result) {
            // Add data to the data record, and overwrite the sampling period (it should be the same
            // for all datapoints)
            AcqDataRecord.SamplingPeriod = result.TimeInterval;
            if (result.Data != null)
            {
                AcqDataRecord.DataSeries.AddRange(result.Data);
                if (result.Data.Any(x => x.Any(double.IsInfinity)))
                    ShowOverRange();
            }

            var curveColor = CurveColors[currentColorIdx++ % (CurveColors.Length)];

            double[] xlist = Enumerable.Range(AcqDataRecord.AcqDetails.SampleOffset, result.Data[0].Length).Select(x => (double)((x) * result.TimeInterval)).ToArray();
            for (int i = 0; i < result.Data.Length; i++) {
                zgc.GraphPane.AddCurve("Acq" + (zgc.GraphPane.CurveList.Count).ToString(),
                    xlist, result.Data[i], curveColor, SymbolType.None).Line.Width = CurveWidth;
            }
            zgc.AxisChange();
            zgc.Invalidate();
        }

        private void OnMenuItem_Exit(object sender, RoutedEventArgs e) {
            this.Close();
        }

        void HandleProgramDetailsReadback(ProgramDetails details) {
            UpdatingControls = true;
            OCPCheckbox.IsChecked = details.OCP;
            SenseProtectionCheckbox.IsChecked = details.SenseProtection;
            VM.V1 = details.V1;
            VM.I1 = details.I1;
            VM.V2 = details.V2;
            VM.I2 = details.I2;
            VM.HasChannel2 = details.HasOutput2;
            VM.HasDVM = details.HasDVM;
            VM.HasOVP = details.HasOVP;

            VM.I1Ranges = details.I1Ranges.Select(x => new Current() { I = x }).ToArray();


            EnableOutputCheckbox.IsChecked = details.Enabled1;

            Enable2OutputCheckbox.IsChecked = details.HasOutput2 && details.Enabled2;

            OVPCheckbox.IsChecked = details.OVP;
            // Without OVP the level is not a number: keep the one in the box
            if (!double.IsNaN(details.OVPVal))
                VM.OVPLevel = details.OVPVal;
            var IDSplit = details.ID.Split(new char[] {','});
            ModelText.Text = IDSplit[1].Trim();
            ModelText.ToolTip = "Firmware " + details.swVersion + ", serial number " + IDSplit[2].Trim();

            // Limits for programming
            CH1VTextBox.MaxValue = details.MaxV1;
            CH1ITextBox.MaxValue = details.MaxI1;
            if (details.HasOutput2) {
                CH2VTextBox.MaxValue = details.MaxV2;
                CH2ITextBox.MaxValue = details.MaxI2;
            }

            CurrentRangeComboBox.SelectedIndex = MainWindowVm.RangeIndex(details.I1Ranges, details.I1Range);

            switch (details.Detector) {
                case CurrentDetectorEnum.DC: ACDCDetectorComboBox.SelectedIndex = 0; break;
                case CurrentDetectorEnum.ACDC: ACDCDetectorComboBox.SelectedIndex = 1; break;
            }

            if (ChooseLogOutput) {
                // Log the output in use, when only one is on
                ChooseLogOutput = false;
                // The instrument does not know what the list says
                VM.InstWorker?.SetMeasureWindowType(GetMeasWindowType((string)((ComboBoxItem)MeasWindowTypeBox.SelectedItem).Tag));
                if (details.HasOutput2 && details.Enabled1 != details.Enabled2)
                    (details.Enabled2 ? LogOutChannel2 : LogOutChannel1).IsChecked = true;
            }

            // Same order as the list
            if (details.Compensation.HasValue)
                OutCompMode.SelectedIndex = (int)details.Compensation.Value;

            UpdatingControls = false;
            VM.IsWorking = false;
            if (!VM.IsAcquiring && !VM.IsLogging && !VM.IsCounting)
                ActivityText.Text = "Idle";
        }

        private void CurrentRange_SelectionChanged(object sender, SelectionChangedEventArgs e) {

            if (!UpdatingControls && VM != null && VM.InstWorker != null && e.AddedItems.Count > 0) {
                Current item = (Current)e.AddedItems[0];
                VM.InstWorker.RequestIRange(item.I);
            }

        }

        void HandleLogDatapoint(LoggerDatapoint[] points) {
            if (!ZedgraphLoggingMode)
                return; // late points of a log that has already been replaced

            // Add every point in the batch to the curves first, then redraw the
            // graph a single time. Redrawing per-point causes visible UI lag when
            // logging at short intervals (many points arrive per batch).
            foreach (var dp in points)
            {
                // The graph leaves a gap there
                if (double.IsInfinity(dp.Mean) || double.IsInfinity(dp.Min) || double.IsInfinity(dp.Max))
                    ShowOverRange();
                if (!double.IsNaN(dp.Min))
                    zgc.GraphPane.CurveList[0].AddPoint(
                        dp.t, dp.Min);
                if (!double.IsNaN(dp.Mean))
                    zgc.GraphPane.CurveList[1].AddPoint(
                        dp.t, dp.Mean);
                if (!double.IsNaN(dp.Max))
                    zgc.GraphPane.CurveList[2].AddPoint(
                        dp.t, dp.Max);
                if (!double.IsNaN(dp.RMS))
                    zgc.GraphPane.CurveList[3].AddPoint(
                        dp.t, dp.RMS);
                if (!double.IsNaN(dp.Low))
                    zgc.GraphPane.CurveList[4].AddPoint(
                        dp.t, dp.Low);
                if (!double.IsNaN(dp.High))
                    zgc.GraphPane.CurveList[5].AddPoint(
                        dp.t, dp.High);
            }
            zgc.AxisChange();
            zgc.Invalidate();
        }

        private void ShowOverRange() {
            ErrorLog.Text = "Some readings are over the measuring range and not drawn." +
                (zgc.GraphPane.YAxis.Title.Text.Contains("Current") ? " Choose a higher current range in Measurement settings." : "");
        }

        private void LogButton_Click(object sender, RoutedEventArgs e) {
            if (VM.InstWorker == null)
                return;
            if (GetTreeErrors(LoggingTabItem).Count > 0) {
                MessageBox.Show(this, "The logging interval is not valid.", "Logging");
                return;
            }

            // Same order as HandleLogDatapoint and SaveLogDataButton_Click
            ClearGraph("Time (s)");
            string[] names = { "Min", "Mean", "Max", "RMS", "Low", "High" };
            for (int i = 0; i < names.Length; i++)
                zgc.GraphPane.AddCurve(names[i], new double[0], new double[0], CurveColors[i], SymbolType.None).Line.Width = CurveWidth;
            ZedgraphLoggingMode = true;
            ErrorLog.Text = "";
            ShowLogCurves();

            SenseModeEnum mode;
            if (LogVoltageRadioButton.IsChecked.Value)
                mode = SenseModeEnum.VOLTAGE;
            else if (LogCurrentRadioButton.IsChecked.Value)
                mode = SenseModeEnum.CURRENT;
            else
                mode = SenseModeEnum.DVM;
            string output = VM.HasChannel2 ? (GetSelectedChannel() == OutputEnum.Output_2 ? "Output 2 " : "Output 1 ") : "";
            zgc.GraphPane.YAxis.Title.Text = mode == SenseModeEnum.CURRENT ? output + "Current (A)" :
                mode == SenseModeEnum.VOLTAGE ? output + "Voltage (V)" : "DVM Voltage (V)";
            zgc.Invalidate();

            VM.IsLogging = true;
            UpdateSaveButtons();
            VM.InstWorker.StopAcquireRequested = false;
            VM.InstWorker.RequestLog(GetSelectedChannel(), mode, VM.LogInterval);
        }

        // The Connected state that follows enables Start again
        private void StopLoggingButton_Click(object sender, RoutedEventArgs e) {
            if (VM.InstWorker != null)
                VM.InstWorker.StopAcquireRequested = true;
            ActivityText.Text = "Stopping...";
        }

        private void ClearGraph(string xTitle) {
            var pane = zgc.GraphPane;
            pane.CurveList.Clear();
            pane.XAxis.Title.Text = xTitle;
            pane.YAxis.Type = AxisType.Linear;
            // Out of a zoom of the graph before
            foreach (var axis in new[] { (Axis)pane.XAxis, pane.YAxis }) {
                axis.Scale.MinAuto = true;
                axis.Scale.MaxAuto = true;
                axis.Scale.MajorStepAuto = true;
                axis.Scale.MinorStepAuto = true;
            }
            ShowingHistogram = false;
        }

        private void HistogramButton_Click(object sender, RoutedEventArgs e) {
            if (VM.InstWorker == null)
                return;
            if (GetTreeErrors(HistogramTabItem).Count > 0) {
                MessageBox.Show(this, "Invalid histogram settings.", "Histogram");
                return;
            }

            var details = new InstrumentWorker.HistogramDetails();
            if (HistogramVoltageRadioButton.IsChecked.Value)
                details.SenseMode = SenseModeEnum.VOLTAGE;
            else if (HistogramCurrentRadioButton.IsChecked.Value)
                details.SenseMode = SenseModeEnum.CURRENT;
            else
                details.SenseMode = SenseModeEnum.DVM;
            details.Interval = VM.HistogramInterval;
            details.Bins = VM.HistogramBins;
            details.Low = VM.HistogramLow;
            details.High = VM.HistogramHigh;

            string output = VM.HasChannel2 ? "Output 1 " : "";
            ClearGraph(details.SenseMode == SenseModeEnum.CURRENT ? output + "Current (A)" :
                details.SenseMode == SenseModeEnum.VOLTAGE ? output + "Voltage (V)" : "DVM Voltage (V)");
            zgc.GraphPane.YAxis.Title.Text = "Share of the time (%)";
            zgc.Invalidate();
            ZedgraphLoggingMode = false;
            ShowingHistogram = true;
            HistogramRecord = null;
            ErrorLog.Text = "";

            VM.IsCounting = true;
            UpdateSaveButtons();
            VM.InstWorker.StopAcquireRequested = false;
            VM.InstWorker.RequestHistogram(details);
        }

        void HandleHistogram(Histogram histogram) {
            HistogramRecord = histogram;
            ShowHistogram();
        }

        private void HistogramLogCheckBox_Click(object sender, RoutedEventArgs e) {
            ShowHistogram();
        }

        private void ShowHistogram() {
            if (!ShowingHistogram || HistogramRecord == null)
                return;
            bool log = HistogramLogCheckBox.IsChecked.Value;
            double[] percent = HistogramRecord.Percent();
            // A logarithmic scale has no zero: it starts under a single reading, where the empty bins are
            double empty = log ? 50 / Math.Max(1, HistogramRecord.Total) : 0;

            // The last point closes the last step
            var points = new PointPairList();
            for (int i = 0; i <= percent.Length; i++)
                points.Add(HistogramRecord.Level(i), Math.Max(empty, percent[Math.Min(i, percent.Length - 1)]));

            var pane = zgc.GraphPane;
            pane.CurveList.Clear();
            pane.YAxis.Type = log ? AxisType.Log : AxisType.Linear;
            pane.YAxis.Scale.MinAuto = !log;
            if (log)
                pane.YAxis.Scale.Min = empty;
            var line = pane.AddCurve($"{HistogramRecord.Seconds:F1} s, {HistogramRecord.Total:N0} readings", points, CurveColors[0], SymbolType.None).Line;
            line.Width = CurveWidth;
            line.StepType = StepType.ForwardStep;
            line.Fill = new Fill(Color.FromArgb(70, CurveColors[0]));
            zgc.AxisChange();
            zgc.Invalidate();
        }

        private void SaveHistogramButton_Click(object sender, RoutedEventArgs e) {
            Microsoft.Win32.SaveFileDialog sfd = new Microsoft.Win32.SaveFileDialog();
            sfd.DefaultExt = ".csv";
            sfd.Filter = "CSV file (.csv)|*.csv|All Files (*.*)|*.*"; // Filter files by extension
            if (sfd.ShowDialog(this) != true)
                return;
            try {
                using (StreamWriter sw = new StreamWriter(sfd.FileName))
                    MainWindowVm.WriteHistogram(sw, HistogramRecord);
            } catch (IOException ioex) {
                MessageBox.Show(this, "The file could not be written:\n\n" + ioex.Message, "Save");
            }
        }

        private MeasWindowType GetMeasWindowType(string itemSter)
        {
            MeasWindowType retType;
            if (itemSter == "Hanning")
            {
                retType = MeasWindowType.Hanning;
            }
            else if (itemSter == "Rect" )
            {
                retType = MeasWindowType.Rect;
            }
            else
            {
                retType = MeasWindowType.Null;
            }

            return retType;
        }

        private void AcquireButton_Click(object sender, RoutedEventArgs e) {
            if (VM.InstWorker != null) {
                var errors = GetTreeErrors(AcquisitionTabItem);

                if (errors.Count > 0) {
                    MessageBox.Show(this, "Invalid acquisition or trigger settings.", "Waveform");
                    return;
                }

                ClearGraph("Time (s)");
                currentColorIdx = 0;
                ZedgraphLoggingMode = false;
                VM.InstWorker.StopAcquireRequested = false;

                InstrumentWorker.AcquireDetails details = new InstrumentWorker.AcquireDetails();
                details.NumPoints = VM.AcqNumPoints;
                double duration = VM.AcqDuration;
                details.Interval = duration / details.NumPoints;
                details.Level = VM.TriggerLevel;
                details.SampleOffset = VM.TriggerOffset;
                details.TriggerHysteresis = VM.TriggerHysteresis;

                if (AcqVoltageRadioButton.IsChecked.Value) {
                    details.SenseMode = SenseModeEnum.VOLTAGE;
                    zgc.GraphPane.YAxis.Title.Text = "Voltage (V)";
                } else {
                    details.SenseMode = SenseModeEnum.CURRENT;
                    zgc.GraphPane.YAxis.Title.Text = "Current (A)";
                }

                details.SegmentCount = VM.AcqSegments;

                switch ((string)((ComboBoxItem)TriggerComboBox.SelectedItem).Tag) {
                    case "IMMED": details.triggerEdge = TriggerSlopeEnum.Immediate; break;
                    case "POS": details.triggerEdge = TriggerSlopeEnum.Positive; break;
                    case "NEG": details.triggerEdge = TriggerSlopeEnum.Negative; break;
                    case "EITHER": details.triggerEdge = TriggerSlopeEnum.Either; break;
                    default: throw new Exception();
                }

                details.windowType = GetMeasWindowType((string)((ComboBoxItem)MeasWindowTypeBox.SelectedItem).Tag);

                details.SelectedChannel = GetSelectedChannel();

                VM.IsAcquiring = true;
                AcqDataRecord = VM.InstWorker.RequestAcquire(details);
                UpdateSaveButtons();
            }
        }

        private void StopAcquireButton_Click(object sender, RoutedEventArgs e) {
            if (VM.InstWorker != null)
                VM.InstWorker.StopAcquireRequested = true;
            ActivityText.Text = "Stopping...";
        }

        private void OutputsOffButton_Click(object sender, RoutedEventArgs e) {
            if (VM.InstWorker != null)
                VM.InstWorker.RequestOutputsOff();
        }

        private void SaveLogDataButton_Click(object sender, RoutedEventArgs e)
        {
            Microsoft.Win32.SaveFileDialog sfd = new Microsoft.Win32.SaveFileDialog();
            sfd.DefaultExt = ".csv";
            sfd.Filter = "CSV file (.csv)|*.csv|All Files (*.*)|*.*"; // Filter files by extension
            if (sfd.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                using (StreamWriter sw = new StreamWriter(sfd.FileName))
                {
                    string sep = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
                    var curves = zgc.GraphPane.CurveList;
                    string[] curveNames = { "Min", "Mean", "Max", "RMS", "Low", "High" };

                    sw.WriteLine("Time" + sep + String.Join(sep, curveNames));

                    // Curves can have different point counts (a curve with no
                    // measured data for the current mode/instrument has zero points).
                    int rowCount = 0;
                    foreach (var curve in curves)
                    {
                        rowCount = Math.Max(rowCount, curve.Points.Count);
                    }

                    for (int i = 0; i < rowCount; i++)
                    {
                        double t = double.NaN;
                        var values = new string[curves.Count];
                        for (int c = 0; c < curves.Count; c++)
                        {
                            if (i < curves[c].Points.Count)
                            {
                                values[c] = MainWindowVm.ReadingText(curves[c].Points[i].Y, "");
                                if (double.IsNaN(t))
                                {
                                    t = curves[c].Points[i].X;
                                }
                            }
                            else
                            {
                                values[c] = "";
                            }
                        }

                        sw.Write(t.ToString(CultureInfo.CurrentCulture) + sep);
                        sw.WriteLine(String.Join(sep, values));
                    }
                }
            } catch (IOException ioex) {
                
                MessageBox.Show(this, "The file could not be written:\n\n" + ioex.Message, "Save");
            }
        }

        private void SaveAcquireButton_Click(object sender, RoutedEventArgs e) {
            Microsoft.Win32.SaveFileDialog sfd = new Microsoft.Win32.SaveFileDialog();
            sfd.DefaultExt = ".csv";
            sfd.Filter = "CSV file (.csv)|*.csv|All Files (*.*)|*.*"; // Filter files by extension
            if (sfd.ShowDialog(this) != true) {
                return;
            }
            try {
                using (StreamWriter sw = new StreamWriter(sfd.FileName)) {
                    // Use current culture; output files depend on the culture of the user's machine!
                    string sep = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
                    // Write header stuff
                    // Excel doesn't like when the file starts with "ID", so start with something else
                    sw.WriteLine("StartTime" + sep + AcqDataRecord.StartAcquisitionTime.ToString());
                    sw.WriteLine("ID" + sep + "\"" + AcqDataRecord.ProgramDetails.ID + "\"");

                    // Program Details
                    sw.WriteLine("OutputEnabled1" + sep + AcqDataRecord.ProgramDetails.Enabled1.ToString());

                    if (AcqDataRecord.ProgramDetails.HasOutput2)
                    {
                        sw.WriteLine("OutputEnabled2" + sep + AcqDataRecord.ProgramDetails.Enabled2.ToString());
                    }

                    sw.WriteLine("Detector" + sep + AcqDataRecord.ProgramDetails.Detector.ToString());
                    sw.WriteLine("V1" + sep + AcqDataRecord.ProgramDetails.V1.ToString());
                    sw.WriteLine("I1" + sep + AcqDataRecord.ProgramDetails.I1.ToString());
                    // Output second channel, even if it doesn't exist, to make header equal lengths always
                    sw.WriteLine("V2" + sep + (AcqDataRecord.ProgramDetails.HasOutput2 ?
                        AcqDataRecord.ProgramDetails.V2.ToString() : ""));
                    sw.WriteLine("I2" + sep + (AcqDataRecord.ProgramDetails.HasOutput2 ?
                        AcqDataRecord.ProgramDetails.I2.ToString() : ""));
                    sw.WriteLine("OCP" + sep + AcqDataRecord.ProgramDetails.OCP.ToString());
                    sw.WriteLine("OVP" + sep + (AcqDataRecord.ProgramDetails.OVP ?
                        AcqDataRecord.ProgramDetails.OVPVal.ToString() : "False"));
                    sw.WriteLine("CurrentRange" + sep + AcqDataRecord.ProgramDetails.I1Range.ToString());
                    // Trigger Details
                    sw.WriteLine("SamplingPeriod" + sep + AcqDataRecord.SamplingPeriod.ToString());
                    sw.WriteLine("NumPoints" + sep + AcqDataRecord.AcqDetails.NumPoints.ToString());
                    sw.WriteLine("SenseMode" + sep + AcqDataRecord.AcqDetails.SenseMode.ToString());
                    sw.WriteLine("TriggerEdge" + sep + AcqDataRecord.AcqDetails.triggerEdge.ToString());
                    sw.WriteLine("TriggerLevel" + sep + AcqDataRecord.AcqDetails.Level.ToString());
                    sw.WriteLine("TriggerHyst" + sep + AcqDataRecord.AcqDetails.TriggerHysteresis.ToString());
                    sw.WriteLine("SampleOffset" + sep + AcqDataRecord.AcqDetails.SampleOffset.ToString());

                    // Data Header
                    sw.Write("time");
                    for (int i = 0; i < AcqDataRecord.DataSeries.Count; i++)
                        sw.Write(sep + "Acq" + i.ToString());
                    sw.WriteLine("");
                    // Data
                    double t = AcqDataRecord.SamplingPeriod * AcqDataRecord.AcqDetails.SampleOffset;
                    for (int i = 0; i < AcqDataRecord.DataSeries[0].Length; i++) {
                        sw.Write(t.ToString() + sep);
                        sw.WriteLine(String.Join(sep,
                            AcqDataRecord.DataSeries.Select(x => MainWindowVm.ReadingText(x[i], ""))));
                        t += AcqDataRecord.SamplingPeriod;
                    }
                }
            } catch (IOException ioex) {
                MessageBox.Show(this, "The file could not be written:\n\n" + ioex.Message, "Save");
            }
        }
        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e) {
            if (VM.InstWorker != null) {
                VM.InstWorker.RequestShutdown();
                // Give it time to close the connection
                if (VM.InstThread != null)
                    VM.InstThread.Join(3000);
            }
        }

        private void ApplyProgramButton_Click(object sender, RoutedEventArgs e) {
            string ParseError = "";
            if (VM.InstWorker == null)
                return;

            bool ovp = OVPCheckbox.IsChecked.Value;

            if (Validation.GetHasError(CH1VTextBox) || Validation.GetHasError(CH1ITextBox)) {
                ParseError = ParseError + "Ch 1 Voltage or current is invalid.\n";
            }

            if (VM.HasChannel2 && (Validation.GetHasError(CH2VTextBox) || Validation.GetHasError(CH2ITextBox))) {
                ParseError = ParseError + "Ch 2 Voltage or current is invalid.\n";
            }

            // An empty box is not a validation error, but it is not a level either.
            if (VM.HasOVP && ovp && (Validation.GetHasError(OVPLevelTextBox) || string.IsNullOrWhiteSpace(OVPLevelTextBox.Text))) {
                ParseError = ParseError + "OVP level is invalid.\n";
            }

            if (ParseError != "") {
                MessageBox.Show(ParseError, "Invalid Data Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            VM.InstWorker.RequestProgram(VM.BuildProgram(
                EnableOutputCheckbox.IsChecked.Value,
                Enable2OutputCheckbox.IsChecked.Value,
                OCPCheckbox.IsChecked.Value,
                ovp));
        }

        private void ClearProtectionButton_Click(object sender, RoutedEventArgs e) {
            if (VM.InstWorker != null)
                VM.InstWorker.RequestClearProtection();
        }

        private void LoggerCurveCheckBox_Click(object sender, RoutedEventArgs e) {
            ShowLogCurves();
        }

        private void ShowLogCurves() {
            if (!ZedgraphLoggingMode)
                return;
            CheckBox[] boxes = { LoggerMinCheckBox, LoggerMeanCheckBox, LoggerMaxCheckBox,
                                 LoggerRMSCheckBox, LoggerLowCheckBox, LoggerHighCheckBox };
            for (int i = 0; i < boxes.Length; i++) {
                zgc.GraphPane.CurveList[i].IsVisible = boxes[i].IsChecked.Value;
                zgc.GraphPane.CurveList[i].Label.IsVisible = boxes[i].IsChecked.Value;
            }
            zgc.AxisChange();
            zgc.Invalidate();
        }

        // From http://stackoverflow.com/questions/127477/detecting-wpf-validation-errors
        private List<ValidationError> GetTreeErrors(DependencyObject obj, bool childrenOnly=false) {
            // The dependency object is valid if it has no errors and all
            // of its children (that are dependency objects) are error-free.
            List<ValidationError> errors = new List<ValidationError>();
            errors.AddRange(Validation.GetErrors(obj));

            errors.AddRange(LogicalTreeHelper.GetChildren(obj)
            .OfType<DependencyObject>()
            .SelectMany(x => GetTreeErrors(x)));
            return errors;
        }

        private void ACDCDetectorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) {
            if (!UpdatingControls && VM != null && VM.InstWorker != null) {
                switch ((string)((ComboBoxItem)e.AddedItems[0]).Tag) {
                    case "DC": VM.InstWorker.RequestACDCDetector(CurrentDetectorEnum.DC); break;
                    case "ACDC": VM.InstWorker.RequestACDCDetector(CurrentDetectorEnum.ACDC); break;
                }
            }
        }

        private void SenseProtectionCheckbox_Click(object sender, RoutedEventArgs e)
        {
            if (VM.InstWorker != null)
                VM.InstWorker.RequestSenseProtection(SenseProtectionCheckbox.IsChecked.Value);
        }

        private void MeasWindowType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (VM != null && VM.InstWorker != null)
            {
                switch ((string)((ComboBoxItem)e.AddedItems[0]).Tag)
                {
                    case "Rect": VM.InstWorker.SetMeasureWindowType(MeasWindowType.Rect); break;
                    case "Hanning": VM.InstWorker.SetMeasureWindowType(MeasWindowType.Hanning); break;
                }
            }
        }

        private void OutCompMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!UpdatingControls && VM != null && VM.InstWorker != null)
            {
                switch ((string)((ComboBoxItem)e.AddedItems[0]).Tag)
                {
                    case "Low": VM.InstWorker.SetOutputComp(OutputCompensationEnum.Low); break;
                    case "High": VM.InstWorker.SetOutputComp(OutputCompensationEnum.High); break;
                    case "High_Local": VM.InstWorker.SetOutputComp(OutputCompensationEnum.High_Local); break;
                    case "Low_Remote": VM.InstWorker.SetOutputComp(OutputCompensationEnum.Low_Remote); break;
                    case "High_Always": VM.InstWorker.SetOutputComp(OutputCompensationEnum.High_Always); break;
                }
            }
        }

        private void SendText_Btn_Click(object sender, RoutedEventArgs e)
        {
            if (VM.InstWorker != null)
            {
                VM.InstWorker.SendTextToDisplay(DisplayTextToSend.Text);
            }
        }

        private void ClearDisplay_Btn_Click(object sender, RoutedEventArgs e)
        {
            if (VM.InstWorker != null)
            {
                VM.InstWorker.ClearDisplay();
            }
        }

        private void DisableDisplay_Btn_Click(object sender, RoutedEventArgs e)
        {
            if (VM.InstWorker != null)
            {
                // The button says what the next click does.
                if (DisplayState == DisplayState.ON)
                {
                    DisplayState = DisplayState.OFF;
                    DisableDisplay_Btn.Content = "Turn on";
                }
                else
                {
                    DisplayState = DisplayState.ON;
                    DisableDisplay_Btn.Content = "Turn off";
                }

                VM.InstWorker.SetDisplayState(DisplayState);
            }
        }

        private void GetErrors_Click(object sender, RoutedEventArgs e)
        {
            if (VM.InstWorker != null)
            {
                ErrorLog.Text = "Reading...";
                VM.InstWorker.RequestErrors();
            }
        }

        private void RecallProgramButton_Click(object sender, RoutedEventArgs e)
        {
            if (InstrumentProgramsList.SelectedItem != null)
            {
                var programStr = InstrumentProgramsList.SelectedItem as string;
                var programID = int.Parse(programStr) - 1;  // Programs are 0 based 

                VM.InstWorker.ExecuteProgramOp(ProgramOpType.Program_Op_Recall, programID);

                // Ends when the settings have been read again
                VM.IsWorking = true;
                ActivityText.Text = "Recalling...";
            }
        }

        private void SaveProgramButton_Click(object sender, RoutedEventArgs e)
        {
            if (InstrumentProgramsList.SelectedItem != null)
            {
                var programStr = InstrumentProgramsList.SelectedItem as string;
                var programID = int.Parse(programStr) - 1;  // Programs are 0 based 

                VM.InstWorker.ExecuteProgramOp(ProgramOpType.Program_Op_Set, programID);
            }
        }

        private void ResetInstrumentButton_Click(object sender, RoutedEventArgs e)
        {
            if (VM.InstWorker == null)
                return;
            // Ends when the settings have been read again
            VM.IsWorking = true;
            ActivityText.Text = "Resetting...";
            VM.InstWorker.ExecuteResetInstrument();
        }
    }
}
