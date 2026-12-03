using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using Eve.Core;
using Forms = System.Windows.Forms;
using MColor = System.Windows.Media.Color;
using MBrush = System.Windows.Media.Brush;
using MBrushes = System.Windows.Media.Brushes;
using MFontFamily = System.Windows.Media.FontFamily;
using MPoint = System.Windows.Point;

namespace Eve.Ui
{
    static class GlassNative
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MARGINS { public int Left, Right, Top, Bottom; }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("dwmapi.dll")]
        static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

        [DllImport("kernel32.dll")]
        static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern bool DestroyIcon(IntPtr handle);

        public static bool IsLightTheme()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k == null) return false;
                    var v = k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v == 1;
                }
            }
            catch { return false; }
        }

        public static bool IsTransparencyEnabled()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k == null) return true;
                    var v = k.GetValue("EnableTransparency");
                    return !(v is int && (int)v == 0);
                }
            }
            catch { return true; }
        }

        // True Windows 11 Desktop Acrylic (DWMSBT_TRANSIENTWINDOW = 3) with transparent WPF CompositionTarget
        // so the desktop wallpaper visibly blurs through the client area (not optical refraction shaders).
        public static bool ApplyWin11Acrylic(IntPtr hwnd, bool lightTheme, bool transparencyEnabled)
        {
            try
            {
                var src = HwndSource.FromHwnd(hwnd);
                if (src != null && src.CompositionTarget != null)
                    src.CompositionTarget.BackgroundColor = Colors.Transparent;

                int dark = lightTheme ? 0 : 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, 4);   // DWMWA_USE_IMMERSIVE_DARK_MODE

                int corner = 2;
                DwmSetWindowAttribute(hwnd, 33, ref corner, 4); // DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUND

                int backdrop = transparencyEnabled ? 3 : 1;     // 3 = DWMSBT_TRANSIENTWINDOW (Acrylic), 1 = None
                int hrBackdrop = DwmSetWindowAttribute(hwnd, 38, ref backdrop, 4);

                var m = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                int hrFrame = DwmExtendFrameIntoClientArea(hwnd, ref m);
                return hrBackdrop == 0 && hrFrame == 0;
            }
            catch { return false; }
        }

        public static void TrimMemory()
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
                SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
            }
            catch { }
        }
    }

    class EveChecklistWindow : Window
    {
        readonly TrueTunerEngine _engine;
        readonly Action<TrayVisualState> _onTrayState;
        readonly DispatcherTimer _liveTimer;

        readonly Border _rootBorder;
        readonly TextBlock _headline, _subtext, _footerMeta;
        readonly ScrollViewer _scroll;
        readonly StackPanel _stageStack;
        readonly Button _primaryBtn, _undoBtn, _btnPopOut;
        readonly HashSet<int> _expandedStages = new HashSet<int>();
        readonly HashSet<int> _expandedEvidence = new HashSet<int>();
        readonly HashSet<int> _expandedRawDiagnostics = new HashSet<int>();
        readonly HashSet<string> _expandedSubFixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _selectedFixIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, HashSet<string>> _selectedSubItems = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        EngineReport _lastReport;
        UpdateCheckResult _updateResult;
        bool _updateDismissed = false;
        bool _updateCheckedOnce = false;
        bool _poppedOut = false;
        bool _busy = false;
        bool _lightTheme = false;
        bool _transparency = true;
        bool _ignoredExpanded = false;
        bool _justAppliedFixes = false;
        bool _hasInitialExpand = false;

        static readonly MFontFamily UiFont = new MFontFamily("Segoe UI Variable Text, Segoe UI");
        static readonly MFontFamily FluentIcons = new MFontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        // Dynamic theme-aware glass palette (controlled translucency so DWM Acrylic is visibly active)
        MBrush BrText, BrSubText, BrMuted, BrHover, BrSubtleTint, BrDivider, BrOk, BrOptional, BrWarn, BrAttention, BrCtaBg, BrCtaFg;
        Style _cleanFocusStyle;

        public EveChecklistWindow(TrueTunerEngine engine, Action<TrayVisualState> onTrayState)
        {
            _engine = engine;
            _onTrayState = onTrayState;
            _lightTheme = GlassNative.IsLightTheme();
            _transparency = GlassNative.IsTransparencyEnabled();
            InitPalette();
            _cleanFocusStyle = CreateAccessibleFocusStyle();

            Title = "EVE";
            var winIcon = BrandAssets.LoadWindowIcon();
            if (winIcon != null) Icon = winIcon;
            Width = 438;
            MaxHeight = 660;
            SizeToContent = SizeToContent.Height;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            Background = MBrushes.Transparent;
            FontFamily = UiFont;

            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                CornerRadius = new CornerRadius(14),
                GlassFrameThickness = new Thickness(-1),
                ResizeBorderThickness = new Thickness(0)
            });

            SourceInitialized += (s, e) =>
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                GlassNative.ApplyWin11Acrylic(hwnd, _lightTheme, _transparency);
                PositionAboveTray();
            };

            Deactivated += (s, e) => { if (!_poppedOut) { Hide(); GlassNative.TrimMemory(); } };

            _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            _liveTimer.Tick += (s, e) => { if (IsVisible && _poppedOut && !_busy) ScanAsync(); };

            // Single cohesive translucent glass sheet with specular edge gradient (no stacked opaque panels)
            var edgeBrush = new System.Windows.Media.LinearGradientBrush(
                _lightTheme ? MColor.FromArgb(140, 255, 255, 255) : MColor.FromArgb(62, 255, 255, 255),
                _lightTheme ? MColor.FromArgb(45, 0, 0, 0) : MColor.FromArgb(18, 255, 255, 255),
                new MPoint(0, 0), new MPoint(0, 1));

            MBrush glassTint;
            if (!_transparency)
                glassTint = new SolidColorBrush(_lightTheme ? MColor.FromArgb(242, 245, 247, 250) : MColor.FromArgb(242, 24, 26, 32));
            else
                glassTint = new SolidColorBrush(_lightTheme ? MColor.FromArgb(118, 246, 248, 252) : MColor.FromArgb(72, 18, 21, 28));

            _rootBorder = new Border
            {
                Background = glassTint,
                BorderBrush = edgeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(20, 18, 20, 16)
            };

            var stack = new StackPanel();

            // Header (draggable when popped out)
            var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 14), Background = MBrushes.Transparent };
            hdr.MouseLeftButtonDown += (s, e) => { if (_poppedOut && e.ButtonState == MouseButtonState.Pressed) DragMove(); };

            var hdrBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            var btnRefresh = MakeIconBtn("\uE72C", "Run full triage", () => ScanAsync());
            _btnPopOut = MakeIconBtn("\uE8A7", "Pop out window", TogglePopOut);
            var btnClose = MakeIconBtn("\uE711", "Hide to tray", () => { _poppedOut = false; _liveTimer.Stop(); Topmost = true; Hide(); GlassNative.TrimMemory(); });
            hdrBtns.Children.Add(btnRefresh);
            hdrBtns.Children.Add(_btnPopOut);
            hdrBtns.Children.Add(btnClose);
            DockPanel.SetDock(hdrBtns, Dock.Right);
            hdr.Children.Add(hdrBtns);

            var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            brand.Children.Add(BrandAssets.CreateHeaderEmblem());
            var brandText = new StackPanel();
            _headline = new TextBlock { Text = "EVE", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = BrText };
            _subtext = new TextBlock { Text = "Running system triage...", FontSize = 11.5, Foreground = BrSubText, TextWrapping = TextWrapping.Wrap, MaxWidth = 265 };
            brandText.Children.Add(_headline);
            brandText.Children.Add(_subtext);
            brand.Children.Add(brandText);
            hdr.Children.Add(brand);
            stack.Children.Add(hdr);

            stack.Children.Add(new Border { Height = 1, Background = BrDivider, Margin = new Thickness(0, 0, 0, 6) });

            // Scrollable unified checklist with restrained Acrylic-compatible scrollbar (no bright Win32 chrome)
            _scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 450,
                Margin = new Thickness(0, 0, 0, 10),
                Focusable = false
            };
            _scroll.Resources.Add(typeof(System.Windows.Controls.Primitives.ScrollBar), CreateRestrainedScrollBarStyle());
            _stageStack = new StackPanel();
            _scroll.Content = _stageStack;
            stack.Children.Add(_scroll);

            // Footer: truthful status + working set + contextual primary action
            stack.Children.Add(new Border { Height = 1, Background = BrDivider, Margin = new Thickness(0, 0, 0, 12) });
            var footer = new DockPanel();
            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
            _undoBtn = MakePillBtn("Undo", false, OnUndoAction);
            _undoBtn.Margin = new Thickness(0, 0, 8, 0);
            _undoBtn.Visibility = Visibility.Collapsed;
            _primaryBtn = MakePillBtn("Run full triage", true, OnPrimaryAction);
            rightBtns.Children.Add(_undoBtn);
            rightBtns.Children.Add(_primaryBtn);
            DockPanel.SetDock(rightBtns, Dock.Right);
            footer.Children.Add(rightBtns);

            _footerMeta = new TextBlock
            {
                Text = "Initializing...",
                FontSize = 10.5,
                Foreground = BrMuted,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 205
            };
            footer.Children.Add(_footerMeta);
            stack.Children.Add(footer);

            _rootBorder.Child = stack;
            Content = _rootBorder;
        }

        void InitPalette()
        {
            if (_lightTheme)
            {
                BrText      = new SolidColorBrush(MColor.FromRgb(20, 22, 26));
                BrSubText   = new SolidColorBrush(MColor.FromArgb(205, 36, 40, 48));
                BrMuted     = new SolidColorBrush(MColor.FromArgb(150, 56, 60, 70));
                BrHover     = new SolidColorBrush(MColor.FromArgb(18, 0, 0, 0));
                BrSubtleTint= new SolidColorBrush(MColor.FromArgb(14, 0, 0, 0));
                BrDivider   = new SolidColorBrush(MColor.FromArgb(24, 0, 0, 0));
                BrOk        = BrandAssets.StatusBrush(TrayVisualState.Verified, true);
                BrOptional  = BrandAssets.StatusBrush(TrayVisualState.Improvements, true);
                BrWarn      = BrandAssets.StatusBrush(TrayVisualState.Attention, true);
                BrAttention = BrandAssets.StatusBrush(TrayVisualState.Failed, true);
                BrCtaBg     = new SolidColorBrush(MColor.FromRgb(22, 24, 28));
                BrCtaFg     = new SolidColorBrush(MColor.FromRgb(248, 249, 252));
            }
            else
            {
                BrText      = new SolidColorBrush(MColor.FromRgb(246, 247, 250));
                BrSubText   = new SolidColorBrush(MColor.FromArgb(204, 232, 236, 244));
                BrMuted     = new SolidColorBrush(MColor.FromArgb(145, 220, 224, 234));
                BrHover     = new SolidColorBrush(MColor.FromArgb(22, 255, 255, 255));
                BrSubtleTint= new SolidColorBrush(MColor.FromArgb(16, 255, 255, 255));
                BrDivider   = new SolidColorBrush(MColor.FromArgb(24, 255, 255, 255));
                BrOk        = BrandAssets.StatusBrush(TrayVisualState.Verified, false);
                BrOptional  = BrandAssets.StatusBrush(TrayVisualState.Improvements, false);
                BrWarn      = BrandAssets.StatusBrush(TrayVisualState.Attention, false);
                BrAttention = BrandAssets.StatusBrush(TrayVisualState.Failed, false);
                BrCtaBg     = new SolidColorBrush(MColor.FromRgb(244, 245, 248));
                BrCtaFg     = new SolidColorBrush(MColor.FromRgb(18, 20, 24));
            }
        }

        // Accessible keyboard-only subtle rounded focus ring (replaces ugly native dotted outline)
        Style CreateRestrainedScrollBarStyle()
        {
            string argb = _lightTheme ? "#3F1E242E" : "#48EBF2FA";
            string xaml =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='ScrollBar'>" +
                "<Setter Property='Width' Value='6'/>" +
                "<Setter Property='MinWidth' Value='6'/>" +
                "<Setter Property='Background' Value='Transparent'/>" +
                "<Setter Property='Template'><Setter.Value>" +
                "<ControlTemplate TargetType='ScrollBar'>" +
                "<Track x:Name='PART_Track' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' IsDirectionReversed='True'>" +
                "<Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'>" +
                "<Border CornerRadius='3' Background='" + argb + "' Margin='1,2,1,2'/>" +
                "</ControlTemplate></Thumb.Template></Thumb></Track.Thumb>" +
                "</Track></ControlTemplate></Setter.Value></Setter></Style>";
            return (Style)System.Windows.Markup.XamlReader.Parse(xaml);
        }

        Style CreateAccessibleFocusStyle()
        {
            var st = new Style();
            var tpl = new ControlTemplate(typeof(Control));
            var bdr = new FrameworkElementFactory(typeof(Border));
            bdr.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            bdr.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
            bdr.SetValue(Border.BorderBrushProperty, new SolidColorBrush(_lightTheme ? MColor.FromArgb(140, 32, 86, 128) : MColor.FromArgb(145, 160, 210, 255)));
            bdr.SetValue(Border.MarginProperty, new Thickness(-1));
            tpl.VisualTree = bdr;
            st.Setters.Add(new Setter(Control.TemplateProperty, tpl));
            return st;
        }

        void PositionAboveTray()
        {
            var wa = SystemParameters.WorkArea;
            Left = Math.Max(12, wa.Right - Width - 12);
            Top = Math.Max(12, wa.Bottom - ActualHeight - 12);
        }

        void TogglePopOut()
        {
            _poppedOut = !_poppedOut;
            Topmost = !_poppedOut;
            ShowInTaskbar = _poppedOut;
            if (_poppedOut)
            {
                _btnPopOut.ToolTip = "Dock back to tray";
                _liveTimer.Start();
            }
            else
            {
                _btnPopOut.ToolTip = "Pop out window";
                _liveTimer.Stop();
                PositionAboveTray();
            }
        }

        public void ShowAndRefresh()
        {
            Show();
            Activate();
            UpdateLayout();
            if (!_poppedOut) PositionAboveTray();
            ScanAsync();
            if (!_updateCheckedOnce)
            {
                _updateCheckedOnce = true;
                CheckUpdatesAsync(false);
            }
        }

        public void CheckUpdatesAsync(bool showUpToDateStatus)
        {
            Task.Run(() => EveUpdater.CheckForUpdates()).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (t.Exception != null || t.Result == null) return;
                    _updateResult = t.Result;
                    if (_updateResult.UpdateAvailable)
                    {
                        _updateDismissed = false;
                        if (_lastReport != null) RenderReport(_lastReport);
                    }
                    else if (showUpToDateStatus)
                    {
                        _subtext.Text = _updateResult.StatusMessage;
                    }
                }));
            });
        }

        void EmitTrayState(TrayVisualState st)
        {
            if (_onTrayState != null) _onTrayState(st);
        }

        static TrayVisualState MapReportToTrayState(EngineReport r)
        {
            if (r == null) return TrayVisualState.Standby;
            if (r.Condition == SystemCondition.RestartRequired || r.Condition == SystemCondition.AttentionNeeded)
                return TrayVisualState.Attention;
            if (r.AutoFixCount > 0 || r.OptionalFixCount > 0)
                return TrayVisualState.Improvements;
            if (r.InvestigationCount > 0)
                return TrayVisualState.Attention;
            // Per README: use 'verified' ONLY for completed verification, not merely standby!
            if (r.Operation == OperationMode.TuneAndVerify && r.LastVerification == VerificationOutcome.ConfigVerifiedPerformanceUnmeasured)
                return TrayVisualState.Verified;
            return TrayVisualState.Standby;
        }

        static string FormatFreshnessAge(DateTime capturedUtc)
        {
            if (capturedUtc == DateTime.MinValue) return "previous scan";
            var age = DateTime.UtcNow - capturedUtc;
            if (age.TotalSeconds < 10) return "just now";
            if (age.TotalMinutes < 1) return string.Format("{0:0}s ago", age.TotalSeconds);
            if (age.TotalHours < 1) return string.Format("{0:0}m ago", age.TotalMinutes);
            return string.Format("{0:0}h ago", age.TotalHours);
        }

        public void ScanAsync()
        {
            if (_busy) return;
            _busy = true;
            _primaryBtn.IsEnabled = false;
            // Never present cached results as freshly measured: display honest age while updating live sensors off-thread.
            if (_lastReport != null && _lastReport.Capabilities != null)
            {
                _subtext.Text = string.Format("Showing results from {0} · Updating live sensors...", FormatFreshnessAge(_lastReport.Capabilities.CapturedAt));
            }
            else
            {
                _subtext.Text = "Inspecting hardware & live sensors...";
            }
            EmitTrayState(TrayVisualState.Investigating);

            Task.Run(() => _engine.ScanAndPlan(st =>
            {
                if (st == null) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_busy) _subtext.Text = string.Format("Checking stage {0}/8: {1}...", st.StageNumber, st.Name);
                }));
            }, OperationMode.ComprehensiveTriage)).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _busy = false;
                    _primaryBtn.IsEnabled = true;
                    if (t.Exception != null || t.Result == null)
                    {
                        _subtext.Text = "Triage failed to complete.";
                        EmitTrayState(TrayVisualState.Failed);
                        return;
                    }
                    _lastReport = t.Result;
                    // Auto-expand open stages on first load ONLY; preserve user's expanded stages & selections thereafter
                    var availableFixIds = new HashSet<string>(_lastReport.Model.Stages.SelectMany(s => s.Checks).Where(c => c.IsFix).Select(c => c.ActionId), StringComparer.OrdinalIgnoreCase);
                    _selectedFixIds.RemoveWhere(id => !availableFixIds.Contains(id));
                    if (!_hasInitialExpand)
                    {
                        _expandedStages.Clear();
                        _selectedFixIds.Clear();
                        _hasInitialExpand = true;
                        foreach (var st in _lastReport.Model.Stages)
                        {
                            if (st.Status == StageStatus.Investigate || st.Status == StageStatus.FixAvailable)
                                _expandedStages.Add(st.StageNumber);
                            foreach (var chk in st.Checks)
                                if (chk.IsFix && chk.IsAutoSelected && _lastReport.Condition != SystemCondition.AttentionNeeded)
                                    _selectedFixIds.Add(chk.ActionId);
                        }
                    }

                    RenderReport(_lastReport);
                    EmitTrayState(MapReportToTrayState(_lastReport));
                    UpdateLayout();
                    if (!_poppedOut) PositionAboveTray();
                }));
            });
        }

        void RunMeasurementAsync(string measureActionId, int stageNumber)
        {
            if (_busy) return;
            _busy = true;
            _primaryBtn.IsEnabled = false;
            _subtext.Text = measureActionId == "measure.frame_pacing"
                ? "Measuring frame pacing with PresentMon..."
                : "Measuring sustained thermal & load behavior...";
            EmitTrayState(TrayVisualState.Investigating);

            Task.Run(() =>
            {
                string msg = _engine.ExecuteMeasurementAction(measureActionId);
                var rep = _engine.ScanAndPlan(null, OperationMode.ActiveInvestigation);
                return Tuple.Create(msg, rep);
            }).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _busy = false;
                    _primaryBtn.IsEnabled = true;
                    if (t.Exception == null && t.Result != null)
                    {
                        _lastReport = t.Result.Item2;
                        _expandedStages.Add(stageNumber);
                        RenderReport(_lastReport);
                        if (!string.IsNullOrEmpty(t.Result.Item1)) _subtext.Text = t.Result.Item1;
                        EmitTrayState(MapReportToTrayState(_lastReport));
                        UpdateLayout();
                        if (!_poppedOut) PositionAboveTray();
                    }
                    else
                    {
                        EmitTrayState(TrayVisualState.Failed);
                    }
                }));
            });
        }

        void RunExperimentAsync(string ruleId, int stageNumber)
        {
            if (_busy) return;
            _busy = true;
            _primaryBtn.IsEnabled = false;
            _subtext.Text = "Running bounded reversible test...";
            EmitTrayState(TrayVisualState.Tuning);

            Task.Run(() =>
            {
                var exp = _engine.RunExperiment(ruleId, false, 3, 500);
                var rep = _engine.ScanAndPlan(null, OperationMode.TuneAndVerify);
                return new Tuple<ExperimentRecord, EngineReport>(exp, rep);
            }).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _busy = false;
                    _primaryBtn.IsEnabled = true;
                    if (t.Exception == null && t.Result != null)
                    {
                        _lastReport = t.Result.Item2;
                        _expandedStages.Add(stageNumber);
                        RenderReport(_lastReport);
                        if (t.Result.Item1 != null && !string.IsNullOrEmpty(t.Result.Item1.OutcomeSummary))
                            _subtext.Text = t.Result.Item1.OutcomeSummary;
                        EmitTrayState(MapReportToTrayState(_lastReport));
                        UpdateLayout();
                        if (!_poppedOut) PositionAboveTray();
                    }
                    else
                    {
                        EmitTrayState(TrayVisualState.Failed);
                    }
                }));
            });
        }

        void RunInvestigationAsync(string investigationId)
        {
            if (_busy) return;
            _busy = true;
            _primaryBtn.IsEnabled = false;
            _subtext.Text = "Investigating graphics activity & sensors...";
            EmitTrayState(TrayVisualState.Investigating);

            Task.Run(() =>
            {
                _engine.RunInvestigation(investigationId);
                return _engine.ScanAndPlan(null, OperationMode.ActiveInvestigation);
            }).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _busy = false;
                    _primaryBtn.IsEnabled = true;
                    if (t.Exception == null && t.Result != null)
                    {
                        _lastReport = t.Result;
                        _expandedStages.Add(3);
                        RenderReport(_lastReport);
                        EmitTrayState(MapReportToTrayState(_lastReport));
                        UpdateLayout();
                        if (!_poppedOut) PositionAboveTray();
                    }
                    else
                    {
                        EmitTrayState(TrayVisualState.Failed);
                    }
                }));
            });
        }

        void OnPrimaryAction()
        {
            if (_busy || _lastReport == null) return;

            // 1. If user has selected fixes, compile and execute via unified FixCompiler (single elevation only if required!)
            if (_selectedFixIds.Count > 0)
            {
                var ids = _selectedFixIds.ToList();
                var subMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in _selectedSubItems)
                    if (kv.Value.Count > 0) subMap[kv.Key] = kv.Value.ToList();

                _busy = true;
                _primaryBtn.IsEnabled = false;
                _subtext.Text = "Preparing improvements...";
                EmitTrayState(TrayVisualState.Tuning);

                Task.Run(() =>
                {
                    var manifest = FixCompiler.Compile(_lastReport, ids, false, subMap);
                    var execRes = FixCompiler.Execute(_engine, manifest, msg =>
                    {
                        Dispatcher.BeginInvoke(new Action(() => { _subtext.Text = msg; }));
                    });
                    var refreshed = _engine.ScanAndPlan(null, OperationMode.TuneAndVerify);
                    return new Tuple<ElevatedExecutionResult, EngineReport>(execRes, refreshed);
                }).ContinueWith(t =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _busy = false;
                        _primaryBtn.IsEnabled = true;
                        if (t.Exception == null && t.Result != null)
                        {
                            var exec = t.Result.Item1;
                            _lastReport = t.Result.Item2;
                            _justAppliedFixes = exec.Completed && !exec.UacCanceled;
                            _selectedFixIds.Clear();
                            _selectedSubItems.Clear();
                            foreach (var st in _lastReport.Model.Stages)
                                foreach (var chk in st.Checks)
                                    if (chk.IsFix && chk.IsAutoSelected) _selectedFixIds.Add(chk.ActionId);
                            RenderReport(_lastReport);
                            if (exec.UacCanceled)
                            {
                                _subtext.Text = "Administrator approval canceled. No changes made.";
                                EmitTrayState(MapReportToTrayState(_lastReport));
                            }
                            else if (!exec.Completed && !string.IsNullOrEmpty(exec.ErrorMessage))
                            {
                                _subtext.Text = exec.ErrorMessage;
                                EmitTrayState(TrayVisualState.Failed);
                            }
                            else
                            {
                                EmitTrayState(MapReportToTrayState(_lastReport));
                            }
                        }
                        else
                        {
                            EmitTrayState(TrayVisualState.Failed);
                        }
                    }));
                });
                return;
            }

            // 2. Otherwise if an investigation is open, run the first open investigation
            var openInv = _lastReport.Model.Stages
                .SelectMany(s => s.Checks)
                .FirstOrDefault(c => c.Outcome == CheckOutcome.Investigate && c.IsInvestigation);
            if (openInv != null)
            {
                RunInvestigationAsync(openInv.ActionId);
                return;
            }

            // 3. Otherwise re-run comprehensive triage / verification
            ScanAsync();
        }

        void OnUndoAction()
        {
            if (_busy) return;
            _busy = true;
            _primaryBtn.IsEnabled = false;
            _undoBtn.IsEnabled = false;
            _subtext.Text = "Restoring original settings...";
            EmitTrayState(TrayVisualState.Tuning);

            Task.Run(() =>
            {
                var rbExec = FixCompiler.ExecuteRollback(_engine, null, msg =>
                {
                    Dispatcher.BeginInvoke(new Action(() => { _subtext.Text = msg; }));
                });
                var refreshed = _engine.ScanAndPlan(null, OperationMode.ComprehensiveTriage);
                return new Tuple<ElevatedExecutionResult, EngineReport>(rbExec, refreshed);
            }).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _busy = false;
                    _primaryBtn.IsEnabled = true;
                    _undoBtn.IsEnabled = true;
                    if (t.Exception == null && t.Result != null)
                    {
                        var rbExec = t.Result.Item1;
                        _lastReport = t.Result.Item2;
                        RenderReport(_lastReport);
                        if (rbExec.UacCanceled)
                        {
                            _subtext.Text = "Administrator approval canceled. Original changes remain active.";
                            EmitTrayState(MapReportToTrayState(_lastReport));
                        }
                        else if (!rbExec.Completed)
                        {
                            _subtext.Text = !string.IsNullOrEmpty(rbExec.ErrorMessage) ? rbExec.ErrorMessage : "Rollback could not complete cleanly.";
                            EmitTrayState(TrayVisualState.Attention);
                        }
                        else
                        {
                            EmitTrayState(MapReportToTrayState(_lastReport));
                        }
                    }
                    else
                    {
                        EmitTrayState(TrayVisualState.Failed);
                    }
                }));
            });
        }

        void UpdatePrimaryButtonLabel()
        {
            if (_lastReport == null) return;
            if (_selectedFixIds.Count > 0)
                _primaryBtn.Content = _selectedFixIds.Count == 1 ? "Apply Fix" : ("Apply Fixes (" + _selectedFixIds.Count + ")");
            else
                _primaryBtn.Content = _lastReport.PrimaryActionLabel;
        }

        void RenderReport(EngineReport r)
        {
            double savedScroll = _scroll != null ? _scroll.VerticalOffset : 0;
            _headline.Text = "EVE";
            _subtext.Text = r.ConditionHeadline;
            UpdatePrimaryButtonLabel();

            var activeSess = _engine.State.Sessions.LastOrDefault(s => !s.RolledBack && s.Outcome == "Completed");
            var recoverySess = _engine.State.Sessions.LastOrDefault(s => !s.RolledBack && s.RollbackState == "RecoveryRequired");
            bool unresolvedRec = r.Condition == SystemCondition.AttentionNeeded || recoverySess != null;
            bool hasRollback = activeSess != null || recoverySess != null;
            _undoBtn.Visibility = hasRollback ? Visibility.Visible : Visibility.Collapsed;
            _undoBtn.Content = unresolvedRec ? "Retry Undo" : "Undo";

            string opText = r.Operation == OperationMode.ActiveInvestigation
                ? "Investigation updated"
                : (unresolvedRec
                    ? "Recovery required — tuning paused"
                    : (activeSess != null ? TrueTunerEngine.HumanizeVerification(_engine.State.LastVerification) : "No active changes"));
            if (!string.IsNullOrEmpty(_engine.StateLoadWarning)) opText = _engine.StateLoadWarning;
            _footerMeta.Text = opText;

            _stageStack.Children.Clear();

            // Subtle, dismissible update pill when a newer GitHub Release is available
            if (_updateResult != null && _updateResult.UpdateAvailable && !_updateDismissed)
            {
                var updBar = new Border
                {
                    Background = BrSubtleTint,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                var ud = new DockPanel();
                var dismissBtn = MakeLinkBtn("\uE711", () => { _updateDismissed = true; RenderReport(_lastReport); });
                dismissBtn.FontFamily = FluentIcons;
                dismissBtn.FontSize = 9;
                dismissBtn.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(dismissBtn, Dock.Right);
                ud.Children.Add(dismissBtn);

                string relUrl = _updateResult.ReleaseUrl;
                var openRelBtn = MakeLinkBtn("View release", () =>
                {
                    try { Process.Start(new ProcessStartInfo(relUrl) { UseShellExecute = true }); } catch { }
                });
                openRelBtn.Foreground = BrOptional;
                DockPanel.SetDock(openRelBtn, Dock.Right);
                ud.Children.Add(openRelBtn);

                ud.Children.Add(new TextBlock
                {
                    Text = "Update available: " + _updateResult.LatestTag,
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Foreground = BrText,
                    VerticalAlignment = VerticalAlignment.Center
                });
                updBar.Child = ud;
                _stageStack.Children.Add(updBar);
            }

            // Post-apply prompt: allow ignoring remaining non-critical recommendations collectively (zero dialogs/UAC)
            if (_justAppliedFixes && (r.AutoFixCount + r.OptionalFixCount) > 0)
            {
                var banner = new Border
                {
                    Background = BrSubtleTint,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                var bd = new DockPanel();
                var ignRemBtn = MakeLinkBtn("Ignore remaining", () =>
                {
                    _engine.IgnoreRemainingRecommendations(_lastReport);
                    _justAppliedFixes = false;
                    _selectedFixIds.Clear();
                    _selectedSubItems.Clear();
                    ScanAsync();
                });
                ignRemBtn.Foreground = BrOptional;
                DockPanel.SetDock(ignRemBtn, Dock.Right);
                bd.Children.Add(ignRemBtn);
                bd.Children.Add(new TextBlock
                {
                    Text = "Selected changes applied.",
                    FontSize = 11,
                    Foreground = BrOk,
                    VerticalAlignment = VerticalAlignment.Center
                });
                banner.Child = bd;
                _stageStack.Children.Add(banner);
            }

            foreach (var st in r.Model.Stages)
            {
                _stageStack.Children.Add(BuildStageElement(st, r));
            }

            // Collapsed "Ignored recommendations" drawer with individual Restore + Restore all
            if (r.ActiveIgnored != null && r.ActiveIgnored.Count > 0)
            {
                _stageStack.Children.Add(BuildIgnoredSection(r));
            }
            if (_scroll != null && savedScroll > 0)
            {
                double restore = savedScroll;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    if (_scroll != null) _scroll.ScrollToVerticalOffset(restore);
                }));
            }
        }

        UIElement BuildIgnoredSection(EngineReport r)
        {
            var wrap = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            wrap.Children.Add(new Border { Height = 1, Background = BrDivider, Margin = new Thickness(4, 0, 4, 6) });

            var hdr = new DockPanel { Margin = new Thickness(6, 2, 6, 2) };
            if (_ignoredExpanded)
            {
                var restoreAll = MakeLinkBtn("Restore all", () =>
                {
                    _engine.RestoreAllIgnored();
                    _ignoredExpanded = false;
                    ScanAsync();
                });
                restoreAll.Foreground = BrOptional;
                DockPanel.SetDock(restoreAll, Dock.Right);
                hdr.Children.Add(restoreAll);
            }
            var toggle = MakeLinkBtn(
                (_ignoredExpanded ? "\uE70E  " : "\uE70D  ") + "Preferences & exceptions (" + r.ActiveIgnored.Count + ")",
                () =>
                {
                    _ignoredExpanded = !_ignoredExpanded;
                    RenderReport(_lastReport);
                    UpdateLayout();
                    if (!_poppedOut) PositionAboveTray();
                });
            hdr.Children.Add(toggle);
            wrap.Children.Add(hdr);

            if (_ignoredExpanded)
            {
                var list = new StackPanel { Margin = new Thickness(14, 4, 6, 4) };
                foreach (var pref in r.ActiveIgnored)
                {
                    string rid = pref.RuleId;
                    string sid = pref.SubItemId ?? "";
                    string kindTag = pref.Kind == ExceptionKind.ExpectedBehavior ? "Expected"
                                   : (pref.Kind == ExceptionKind.DismissedObservation ? "Dismissed" : "Ignored");
                    var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                    var restBtn = MakeLinkBtn("Restore", () =>
                    {
                        _engine.RestoreIgnored(rid, sid);
                        ScanAsync();
                    });
                    restBtn.Foreground = BrOptional;
                    DockPanel.SetDock(restBtn, Dock.Right);
                    row.Children.Add(restBtn);
                    row.Children.Add(new TextBlock
                    {
                        Text = kindTag + " · " + pref.Label,
                        FontSize = 11,
                        Foreground = pref.Kind == ExceptionKind.ExpectedBehavior ? BrSubText : BrMuted,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    list.Children.Add(row);
                }
                wrap.Children.Add(list);
            }
            return wrap;
        }

        UIElement BuildStageElement(TriageStageRecord st, EngineReport r)
        {
            var container = new StackPanel();
            bool isExpanded = _expandedStages.Contains(st.StageNumber);

            // Stage header row (clickable, accessible keyboard focus, zero dotted outline)
            var rowBtn = new Button
            {
                Background = MBrushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 9, 4, 9),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Cursor = Cursors.Hand,
                FocusVisualStyle = _cleanFocusStyle
            };
            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.Name = "bd";
            bd.SetValue(Border.BackgroundProperty, MBrushes.Transparent);
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            bd.SetValue(Border.PaddingProperty, new Thickness(6, 7, 6, 7));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            bd.AppendChild(cp);
            tpl.VisualTree = bd;
            var trig = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            trig.Setters.Add(new Setter(Border.BackgroundProperty, BrHover, "bd"));
            tpl.Triggers.Add(trig);
            rowBtn.Template = tpl;

            var rowDock = new DockPanel();

            // Left status icon (neutral accent for optional improvements; warning/attention reserved for genuine issues)
            string glyph = "\uE73E"; // Check
            MBrush glyphColor = BrOk;
            if (st.Status == StageStatus.Investigate) { glyph = "\uE721"; glyphColor = BrWarn; }
            else if (st.Status == StageStatus.FixAvailable)
            {
                bool allOptional = st.Checks.Where(c => c.Outcome == CheckOutcome.FixAvailable).All(c => c.IsOptionalFix);
                glyph = allOptional ? "\uE9E9" : "\uE90F";
                glyphColor = allOptional ? BrOptional : BrAttention;
            }
            else if (st.Status == StageStatus.MeasurementNeeded) { glyph = "\uE9D9"; glyphColor = BrMuted; }
            else if (st.Status == StageStatus.PartiallyChecked || st.Status == StageStatus.NotEvaluated) { glyph = "\uE946"; glyphColor = BrMuted; }
            else if (st.Status == StageStatus.Complete) { glyph = "\uE73E"; glyphColor = BrSubText; }

            var iconTb = new TextBlock
            {
                Text = glyph,
                FontFamily = FluentIcons,
                FontSize = 11.5,
                Foreground = glyphColor,
                Width = 20,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(iconTb, Dock.Left);
            rowDock.Children.Add(iconTb);

            // Right status text + subtle chevron
            var rightMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            rightMeta.Children.Add(new TextBlock
            {
                Text = st.Summary,
                FontSize = 11.5,
                FontWeight = (st.Status == StageStatus.Investigate || st.Status == StageStatus.FixAvailable) ? FontWeights.Medium : FontWeights.Normal,
                Foreground = (st.Status == StageStatus.Investigate || st.Status == StageStatus.FixAvailable) ? glyphColor : BrSubText,
                Margin = new Thickness(0, 0, 6, 0)
            });
            rightMeta.Children.Add(new TextBlock
            {
                Text = isExpanded ? "\uE70E" : "\uE70D",
                FontFamily = FluentIcons,
                FontSize = 9,
                Foreground = BrMuted,
                VerticalAlignment = VerticalAlignment.Center
            });
            DockPanel.SetDock(rightMeta, Dock.Right);
            rowDock.Children.Add(rightMeta);

            rowDock.Children.Add(new TextBlock
            {
                Text = st.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                Foreground = BrText,
                VerticalAlignment = VerticalAlignment.Center
            });

            rowBtn.Content = rowDock;
            int stageNum = st.StageNumber;
            rowBtn.Click += (s, e) =>
            {
                if (_expandedStages.Contains(stageNum)) _expandedStages.Remove(stageNum);
                else _expandedStages.Add(stageNum);
                RenderReport(_lastReport);
                UpdateLayout();
                if (!_poppedOut) PositionAboveTray();
            };
            container.Children.Add(rowBtn);

            if (isExpanded)
            {
                var expPanel = new StackPanel { Margin = new Thickness(26, 2, 6, 10) };

                // 1. Show actionable / investigative / measurement-needed checks grouped cleanly around meaningful outcomes
                var prominentChecks = st.Checks.Where(c =>
                    c.Outcome == CheckOutcome.Investigate ||
                    c.Outcome == CheckOutcome.FixAvailable ||
                    c.Outcome == CheckOutcome.MeasurementNeeded)
                    .OrderBy(c => c.Outcome == CheckOutcome.Investigate ? 0 : (c.Outcome == CheckOutcome.FixAvailable ? 1 : 2))
                    .ThenBy(c => c.OutcomeGroup ?? "")
                    .ToList();

                bool showOutcomeHeaders = prominentChecks.Count(c => c.IsFix && !string.IsNullOrEmpty(c.OutcomeGroup)) >= 2;
                string lastOutcomeGroup = null;
                foreach (var chk in prominentChecks)
                {
                    if (showOutcomeHeaders && chk.IsFix && !string.IsNullOrEmpty(chk.OutcomeGroup) &&
                        !string.Equals(lastOutcomeGroup, chk.OutcomeGroup, StringComparison.OrdinalIgnoreCase))
                    {
                        lastOutcomeGroup = chk.OutcomeGroup;
                        expPanel.Children.Add(new TextBlock
                        {
                            Text = chk.OutcomeGroup,
                            FontSize = 10.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = BrMuted,
                            Margin = new Thickness(2, lastOutcomeGroup == null ? 0 : 4, 0, 4)
                        });
                    }
                    var card = new Border
                    {
                        Background = BrSubtleTint,
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(10, 7, 10, 7),
                        Margin = new Thickness(0, 0, 0, 6)
                    };
                    var cs = new StackPanel();
                    if (chk.IsFix)
                    {
                        string fixId = chk.ActionId;
                        var subItems = chk.SubItems ?? new List<SelectableSubItem>();
                        HashSet<string> chosenSubs;
                        if (!_selectedSubItems.TryGetValue(fixId, out chosenSubs))
                        {
                            chosenSubs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            _selectedSubItems[fixId] = chosenSubs;
                        }

                        var cb = new CheckBox
                        {
                            IsChecked = subItems.Count > 0
                                ? (chosenSubs.Count == 0 ? (bool?)false : (chosenSubs.Count == subItems.Count ? (bool?)true : null))
                                : (bool?)_selectedFixIds.Contains(fixId),
                            IsThreeState = false,
                            Foreground = BrText,
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Margin = new Thickness(0, 0, 0, 3),
                            Content = chk.Title,
                            Cursor = Cursors.Hand,
                            FocusVisualStyle = _cleanFocusStyle
                        };
                        cb.Checked += (s, e) =>
                        {
                            _selectedFixIds.Add(fixId);
                            if (subItems.Count > 0)
                            {
                                foreach (var si in subItems) chosenSubs.Add(si.Id);
                                RenderReport(_lastReport);
                            }
                            else UpdatePrimaryButtonLabel();
                        };
                        cb.Unchecked += (s, e) =>
                        {
                            _selectedFixIds.Remove(fixId);
                            if (subItems.Count > 0)
                            {
                                chosenSubs.Clear();
                                RenderReport(_lastReport);
                            }
                            else UpdatePrimaryButtonLabel();
                        };
                        cs.Children.Add(cb);
                    }
                    else
                    {
                        cs.Children.Add(new TextBlock
                        {
                            Text = chk.Title,
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = BrText,
                            Margin = new Thickness(0, 0, 0, 3)
                        });
                    }

                    // Show completed investigation conclusion or experiment note if available for this check (concise, avoid duplicating title)
                    var completedInv = r.Model.Investigations.FirstOrDefault(iv => iv.InvestigationId == chk.ActionId && iv.Completed);
                    string bodyText = completedInv != null ? completedInv.Conclusion : chk.Summary;
                    if (!string.IsNullOrEmpty(bodyText) && !string.Equals(bodyText.Trim(), chk.Title.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        cs.Children.Add(new TextBlock
                        {
                            Text = bodyText,
                            FontSize = 11,
                            Foreground = BrSubText,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 0, 0, 5)
                        });
                    }
                    if (!string.IsNullOrEmpty(chk.ExperimentOutcomeNote) &&
                        !string.Equals(chk.ExperimentOutcomeNote.Trim(), bodyText != null ? bodyText.Trim() : "", StringComparison.OrdinalIgnoreCase))
                    {
                        cs.Children.Add(new TextBlock
                        {
                            Text = chk.ExperimentOutcomeNote,
                            FontSize = 10.5,
                            Foreground = BrMuted,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 0, 0, 4)
                        });
                    }

                    var actionRow = new DockPanel();
                    if (chk.IsInvestigation && completedInv == null)
                    {
                        string invId = chk.ActionId;
                        var btn = MakeCompactActionBtn("Investigate", () => RunInvestigationAsync(invId));
                        DockPanel.SetDock(btn, Dock.Right);
                        actionRow.Children.Add(btn);
                        if (chk.SupportsMarkExpected)
                        {
                            string expId = chk.CheckId;
                            string expLbl = chk.Title;
                            var markBtn = MakeLinkBtn("Mark expected", () =>
                            {
                                _engine.MarkBehaviorAsExpected(expId, "", expLbl, r.Capabilities);
                                ScanAsync();
                            });
                            markBtn.Margin = new Thickness(8, 0, 8, 0);
                            DockPanel.SetDock(markBtn, Dock.Right);
                            actionRow.Children.Add(markBtn);
                        }
                        else if (chk.SupportsDismiss)
                        {
                            string disId = chk.CheckId;
                            string disLbl = chk.Title;
                            var disBtn = MakeLinkBtn("Dismiss", () =>
                            {
                                _engine.DismissObservation(disId, disLbl, r.Capabilities);
                                ScanAsync();
                            });
                            disBtn.Margin = new Thickness(8, 0, 8, 0);
                            DockPanel.SetDock(disBtn, Dock.Right);
                            actionRow.Children.Add(disBtn);
                        }
                    }
                    else if (chk.CanMeasure && completedInv == null)
                    {
                        string mId = chk.MeasureActionId;
                        string mLbl = !string.IsNullOrEmpty(chk.MeasureActionLabel) ? chk.MeasureActionLabel : "Measure";
                        var btn = MakeCompactActionBtn(mLbl, () => RunMeasurementAsync(mId, stageNum));
                        DockPanel.SetDock(btn, Dock.Right);
                        actionRow.Children.Add(btn);
                        if (chk.SupportsDismiss)
                        {
                            string disId = chk.CheckId;
                            string disLbl = chk.Title;
                            var disBtn = MakeLinkBtn("Dismiss", () =>
                            {
                                _engine.DismissObservation(disId, disLbl, r.Capabilities);
                                ScanAsync();
                            });
                            disBtn.Margin = new Thickness(8, 0, 8, 0);
                            DockPanel.SetDock(disBtn, Dock.Right);
                            actionRow.Children.Add(disBtn);
                        }
                    }
                    else if (chk.IsFix && chk.CanIgnore)
                    {
                        string ignRuleId = chk.ActionId;
                        string ignLabel = chk.Title;
                        var ignBtn = MakeLinkBtn("Ignore", () =>
                        {
                            _engine.IgnoreRecommendation(ignRuleId, "", ignLabel, r.Capabilities);
                            _selectedFixIds.Remove(ignRuleId);
                            _selectedSubItems.Remove(ignRuleId);
                            ScanAsync();
                        });
                        ignBtn.Margin = new Thickness(8, 0, 0, 0);
                        DockPanel.SetDock(ignBtn, Dock.Right);
                        actionRow.Children.Add(ignBtn);
                    }
                    if (chk.SupportsExperiment)
                    {
                        string expRuleId = chk.CheckId;
                        var testBtn = MakeLinkBtn("Test change", () => RunExperimentAsync(expRuleId, stageNum));
                        testBtn.Margin = new Thickness(8, 0, 0, 0);
                        DockPanel.SetDock(testBtn, Dock.Right);
                        actionRow.Children.Add(testBtn);
                    }

                    string badgeLine = !string.IsNullOrEmpty(chk.MetricBadge) && !string.IsNullOrEmpty(chk.TrustBadge)
                        ? (chk.MetricBadge + "  ·  " + chk.TrustBadge)
                        : (!string.IsNullOrEmpty(chk.MetricBadge) ? chk.MetricBadge : (chk.TrustBadge ?? ""));
                    actionRow.Children.Add(new TextBlock
                    {
                        Text = badgeLine,
                        FontSize = 10.5,
                        Foreground = chk.Outcome == CheckOutcome.MeasurementNeeded ? BrMuted : (chk.IsOptionalFix ? BrOptional : BrMuted),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    });
                    cs.Children.Add(actionRow);

                    // Expandable per-item sub-selection for compound fixes (e.g., individual startup apps)
                    if (chk.IsFix && chk.SubItems != null && chk.SubItems.Count > 0)
                    {
                        string fixId = chk.ActionId;
                        HashSet<string> chosenSubs = _selectedSubItems[fixId];
                        bool subOpen = _expandedSubFixes.Contains(fixId);
                        string toggleLabel = subOpen
                            ? "Hide individual items"
                            : string.Format("Choose apps ({0} of {1} selected)", chosenSubs.Count, chk.SubItems.Count);
                        var subToggle = MakeLinkBtn(toggleLabel, () =>
                        {
                            if (_expandedSubFixes.Contains(fixId)) _expandedSubFixes.Remove(fixId);
                            else _expandedSubFixes.Add(fixId);
                            RenderReport(_lastReport);
                            UpdateLayout();
                            if (!_poppedOut) PositionAboveTray();
                        });
                        subToggle.Margin = new Thickness(0, 5, 0, 0);
                        cs.Children.Add(subToggle);

                        if (subOpen)
                        {
                            var subStack = new StackPanel { Margin = new Thickness(14, 5, 0, 2) };
                            foreach (var si in chk.SubItems)
                            {
                                string subId = si.Id;
                                string subLabel = si.Label;
                                var subRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                                var subIgn = MakeLinkBtn("Ignore", () =>
                                {
                                    _engine.IgnoreRecommendation(fixId, subId, subLabel + " (startup)", r.Capabilities);
                                    chosenSubs.Remove(subId);
                                    if (chosenSubs.Count == 0) _selectedFixIds.Remove(fixId);
                                    ScanAsync();
                                });
                                subIgn.Margin = new Thickness(8, 0, 0, 0);
                                DockPanel.SetDock(subIgn, Dock.Right);
                                subRow.Children.Add(subIgn);

                                var scb = new CheckBox
                                {
                                    IsChecked = chosenSubs.Contains(subId),
                                    Foreground = BrSubText,
                                    FontSize = 11,
                                    Content = si.Label + " — " + si.Detail,
                                    Cursor = Cursors.Hand,
                                    FocusVisualStyle = _cleanFocusStyle
                                };
                                scb.Checked += (s, e) =>
                                {
                                    chosenSubs.Add(subId);
                                    _selectedFixIds.Add(fixId);
                                    RenderReport(_lastReport);
                                };
                                scb.Unchecked += (s, e) =>
                                {
                                    chosenSubs.Remove(subId);
                                    if (chosenSubs.Count == 0) _selectedFixIds.Remove(fixId);
                                    RenderReport(_lastReport);
                                };
                                subRow.Children.Add(scb);
                                subStack.Children.Add(subRow);
                            }
                            cs.Children.Add(subStack);
                        }
                    }

                    // If investigation ran, show concise attributed causes
                    if (completedInv != null && completedInv.AttributedCauses.Count > 0)
                    {
                        foreach (var cause in completedInv.AttributedCauses.Take(3))
                        {
                            cs.Children.Add(new TextBlock
                            {
                                Text = "· " + cause,
                                FontSize = 10.5,
                                Foreground = BrOk,
                                TextWrapping = TextWrapping.Wrap,
                                Margin = new Thickness(0, 4, 0, 0)
                            });
                        }
                    }

                    card.Child = cs;
                    expPanel.Children.Add(card);
                }

                // 1b. Concise informational cross-component notes (neutral text — never buried in technical wall or misused amber!)
                foreach (var crossNote in st.CrossComponentInputs)
                {
                    expPanel.Children.Add(new TextBlock
                    {
                        Text = "Cross-system · " + crossNote,
                        FontSize = 10.5,
                        Foreground = BrSubText,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 2, 0, 4)
                    });
                }

                // 2a. Acknowledged intentional behaviors (subtle green/neutral — distinct from optimized/fixed!)
                foreach (var ack in st.Checks.Where(c => c.IsAcknowledgedExpected))
                {
                    var aRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                    var ackTag = new TextBlock { Text = "Expected", FontSize = 10, Foreground = BrOk, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                    DockPanel.SetDock(ackTag, Dock.Right);
                    aRow.Children.Add(ackTag);
                    aRow.Children.Add(new TextBlock { Text = "\uE91F", FontFamily = FluentIcons, FontSize = 9, Foreground = BrOk, Width = 15, VerticalAlignment = VerticalAlignment.Center });
                    aRow.Children.Add(new TextBlock { Text = ack.VerifiedConditionTitle, FontSize = 11, Foreground = BrSubText, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                    expPanel.Children.Add(aRow);
                }

                // 2b. Concise routine verified conditions (never falsely show ignored/dismissed items as verified!)
                foreach (var passed in st.Checks.Where(c => c.Outcome == CheckOutcome.Passed && !c.IsIgnoredByUser && !c.IsAcknowledgedExpected))
                {
                    var pRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                    pRow.Children.Add(new TextBlock { Text = "\uE73E", FontFamily = FluentIcons, FontSize = 9.5, Foreground = BrOk, Width = 15, VerticalAlignment = VerticalAlignment.Center });
                    string condText = !string.IsNullOrEmpty(passed.VerifiedConditionTitle) ? passed.VerifiedConditionTitle : passed.Title;
                    pRow.Children.Add(new TextBlock { Text = condText, FontSize = 11, Foreground = BrSubText, VerticalAlignment = VerticalAlignment.Center });
                    expPanel.Children.Add(pRow);
                }

                // 3. Level 2 ("Technical details") + Level 3 ("Raw diagnostics" + "Copy diagnostics") progressive disclosure
                bool showTech = _expandedEvidence.Contains(st.StageNumber);
                var techToggle = MakeLinkBtn(showTech ? "Hide technical details" : "Technical details", () =>
                {
                    if (_expandedEvidence.Contains(stageNum)) _expandedEvidence.Remove(stageNum);
                    else _expandedEvidence.Add(stageNum);
                    RenderReport(_lastReport);
                    UpdateLayout();
                    if (!_poppedOut) PositionAboveTray();
                });
                techToggle.Margin = new Thickness(0, 6, 0, 0);
                expPanel.Children.Add(techToggle);

                if (showTech)
                {
                    var techPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 2) };
                    if (st.Coverage != null)
                    {
                        techPanel.Children.Add(new TextBlock
                        {
                            Text = "Coverage: " + st.Coverage.CoverageLabel,
                            FontSize = 10.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = BrSubText,
                            Margin = new Thickness(0, 0, 0, 4)
                        });
                    }
                    // Show compact key-value details ONLY for actionable, acknowledged, or unknown checks (never dump routine boilerplate)
                    var notable = st.Checks.Where(c => c.Outcome != CheckOutcome.Passed || c.IsAcknowledgedExpected || !string.IsNullOrEmpty(c.ExperimentOutcomeNote)).ToList();
                    foreach (var chk in notable)
                    {
                        string kvLine = chk.Title + ": " + (!string.IsNullOrEmpty(chk.MetricBadge) ? chk.MetricBadge : chk.Outcome.ToString());
                        if (!string.IsNullOrEmpty(chk.DecisionReason)) kvLine += " · " + chk.DecisionReason;
                        techPanel.Children.Add(new TextBlock
                        {
                            Text = kvLine,
                            FontSize = 10.5,
                            Foreground = BrMuted,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 2, 0, 2)
                        });
                    }
                    foreach (var u in st.Unknowns)
                    {
                        techPanel.Children.Add(new TextBlock
                        {
                            Text = "Limitation: " + u,
                            FontSize = 10,
                            Foreground = BrMuted,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 2, 0, 2)
                        });
                    }

                    // Level 3: Raw diagnostics (collapsed separately) + Copy diagnostics
                    bool showRaw = _expandedRawDiagnostics.Contains(stageNum);
                    var rawRow = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
                    var copyBtn = MakeLinkBtn("Copy diagnostics", () =>
                    {
                        try
                        {
                            var sb = new System.Text.StringBuilder();
                            sb.AppendLine("EVE Stage " + st.StageNumber + " (" + st.Name + ") — " + st.Status);
                            if (st.Coverage != null) sb.AppendLine("Coverage: " + st.Coverage.CoverageLabel);
                            foreach (var c in st.Checks)
                                sb.AppendLine(string.Format("[{0}] {1} ({2}) | {3} | {4}", c.Outcome, c.CheckId, c.MetricBadge, c.TechnicalEvidence, c.DecisionReason));
                            Clipboard.SetText(sb.ToString());
                            _subtext.Text = "Diagnostics copied to clipboard.";
                        }
                        catch { }
                    });
                    DockPanel.SetDock(copyBtn, Dock.Right);
                    rawRow.Children.Add(copyBtn);
                    var rawToggle = MakeLinkBtn(showRaw ? "Hide raw diagnostics" : "Raw diagnostics", () =>
                    {
                        if (_expandedRawDiagnostics.Contains(stageNum)) _expandedRawDiagnostics.Remove(stageNum);
                        else _expandedRawDiagnostics.Add(stageNum);
                        RenderReport(_lastReport);
                        UpdateLayout();
                        if (!_poppedOut) PositionAboveTray();
                    });
                    rawRow.Children.Add(rawToggle);
                    techPanel.Children.Add(rawRow);

                    if (showRaw)
                    {
                        var rawBox = new StackPanel { Margin = new Thickness(8, 4, 0, 2) };
                        foreach (var chk in st.Checks)
                        {
                            rawBox.Children.Add(new TextBlock
                            {
                                Text = string.Format("[{0}] {1} — {2}", chk.Outcome, chk.CheckId, chk.TechnicalEvidence),
                                FontSize = 9.5,
                                Foreground = BrMuted,
                                TextWrapping = TextWrapping.Wrap,
                                Margin = new Thickness(0, 1.5, 0, 1.5)
                            });
                        }
                        techPanel.Children.Add(rawBox);
                    }
                    expPanel.Children.Add(techPanel);
                }

                container.Children.Add(expPanel);
            }

            if (st.StageNumber < 8)
                container.Children.Add(new Border { Height = 1, Background = BrDivider, Margin = new Thickness(4, 0, 4, 0) });

            return container;
        }

        Button MakeIconBtn(string glyph, string tip, Action onClick)
        {
            var b = new Button
            {
                Content = glyph,
                FontFamily = FluentIcons,
                FontSize = 11.5,
                Foreground = BrSubText,
                Background = MBrushes.Transparent,
                BorderThickness = new Thickness(0),
                Width = 28, Height = 28,
                ToolTip = tip,
                Cursor = Cursors.Hand,
                FocusVisualStyle = _cleanFocusStyle
            };
            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.Name = "bd";
            bd.SetValue(Border.BackgroundProperty, MBrushes.Transparent);
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;
            var t = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            t.Setters.Add(new Setter(Border.BackgroundProperty, BrHover, "bd"));
            tpl.Triggers.Add(t);
            b.Template = tpl;
            b.Click += (s, e) => onClick();
            return b;
        }

        Button MakeCompactActionBtn(string text, Action onClick)
        {
            var b = new Button
            {
                Content = text,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = BrCtaFg,
                Background = BrCtaBg,
                Padding = new Thickness(11, 4, 11, 4),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FocusVisualStyle = _cleanFocusStyle
            };
            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;
            b.Template = tpl;
            b.Click += (s, e) => onClick();
            return b;
        }

        Button MakeLinkBtn(string text, Action onClick)
        {
            var b = new Button
            {
                Content = text,
                FontSize = 10.5,
                Foreground = BrMuted,
                Background = MBrushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Cursor = Cursors.Hand,
                FocusVisualStyle = _cleanFocusStyle
            };
            var tpl = new ControlTemplate(typeof(Button));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            tpl.VisualTree = cp;
            b.Template = tpl;
            b.Click += (s, e) => onClick();
            return b;
        }

        Button MakePillBtn(string text, bool primary, Action onClick)
        {
            var b = new Button
            {
                Content = text,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = primary ? BrCtaFg : BrText,
                Background = primary ? BrCtaBg : BrHover,
                Padding = new Thickness(16, 7, 16, 7),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FocusVisualStyle = _cleanFocusStyle
            };
            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(16));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;
            b.Template = tpl;
            b.Click += (s, e) => onClick();
            return b;
        }
    }

    public class EveApp : Application
    {
        static Mutex _mutex;
        static EventWaitHandle _wakeEvent;
        Forms.NotifyIcon _tray;
        EveChecklistWindow _win;
        TrueTunerEngine _engine;

        [STAThread]
        public static void Main()
        {
            bool created;
            _mutex = new Mutex(true, "EVE_TrueTuner_SingleInstance_v3", out created);
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "EVE_TrueTuner_WakeEvent_v3");
            if (!created)
            {
                try { _wakeEvent.Set(); } catch { }
                return;
            }
            var app = new EveApp();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.Run();
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            _engine = new TrueTunerEngine(new WindowsSystemProbe(), new WindowsSystemMutator());
            try { _engine.ReconcileInterruptedSessions(); }
            catch (Exception ex) { _engine.State.UnresolvedRecoverySummary = "Startup recovery check failed: " + ex.Message; }
            _win = new EveChecklistWindow(_engine, UpdateTrayIcon);
            Task.Run(() =>
            {
                while (_wakeEvent.WaitOne())
                {
                    try { Dispatcher.BeginInvoke(new Action(() => { if (_win != null) _win.ShowAndRefresh(); })); }
                    catch { break; }
                }
            });

            _tray = new Forms.NotifyIcon { Text = "EVE — Standby" };
            UpdateTrayIcon(TrayVisualState.Standby);
            _tray.Visible = true;
            _tray.MouseClick += (s, me) =>
            {
                if (me.Button == Forms.MouseButtons.Left)
                {
                    if (_win.IsVisible) { _win.Hide(); GlassNative.TrimMemory(); }
                    else _win.ShowAndRefresh();
                }
            };

            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Open EVE", null, (s, ev) => _win.ShowAndRefresh());
            menu.Items.Add("Check for updates", null, (s, ev) => { _win.Show(); _win.Activate(); _win.CheckUpdatesAsync(true); });
            var startupItem = new Forms.ToolStripMenuItem("Start with Windows") { Checked = IsStartupEnabled() };
            startupItem.Click += (s, ev) => { SetStartup(!startupItem.Checked); startupItem.Checked = IsStartupEnabled(); };
            menu.Items.Add(startupItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Exit EVE", null, (s, ev) =>
            {
                _tray.Visible = false;
                _tray.Dispose();
                Shutdown();
            });
            _tray.ContextMenuStrip = menu;

            _win.ShowAndRefresh();
        }

        void UpdateTrayIcon(TrayVisualState state)
        {
            if (_tray == null) return;
            try
            {
                var next = BrandAssets.LoadTrayIcon(state);
                var old = _tray.Icon;
                _tray.Icon = next;
                _tray.Text = BrandAssets.GetTooltip(state);
                if (old != null && !ReferenceEquals(old, SystemIcons.Application) && !ReferenceEquals(old, next))
                    old.Dispose();
            }
            catch { }
        }

        const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        static bool IsStartupEnabled()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("EVE_TrueTuner") != null; }
            catch { return false; }
        }
        static void SetStartup(bool enable)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (enable) k.SetValue("EVE_TrueTuner", "\"" + Process.GetCurrentProcess().MainModule.FileName + "\"");
                    else k.DeleteValue("EVE_TrueTuner", false);
                }
            }
            catch { }
        }
    }
}
