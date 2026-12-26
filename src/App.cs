// 밝기 조절 앱. 윈도우 내장 컴파일러(C# 5)로 빌드하므로 최신 문법은 쓰지 않는다.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("밝기 조절")]
[assembly: AssemblyProduct("밝기 조절")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace BrightnessTray
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool first;
            using (var mutex = new Mutex(true, @"Local\BrightnessTray.Single", out first))
            using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\BrightnessTray.Show"))
            {
                // 이미 켜져 있으면 새로 띄우지 않고 기존 창만 연다.
                if (!first) { showSignal.Set(); return; }

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                bool startHidden = Array.IndexOf(args, "--tray") >= 0;
                using (var ui = new TrayApp(app, startHidden))
                {
                    var wait = ThreadPool.RegisterWaitForSingleObject(showSignal,
                        delegate { app.Dispatcher.BeginInvoke(new Action(ui.Open)); }, null, Timeout.Infinite, false);
                    app.Run();
                    wait.Unregister(null);
                }
                GC.KeepAlive(mutex);
            }
        }
    }

    sealed class TrayApp : IDisposable
    {
        const int HotkeyUp = 1, HotkeyDown = 2;

        readonly Application _app;
        readonly MonitorControl _monitor = new MonitorControl();
        readonly Settings _settings = new Settings();
        readonly DimOverlay _overlay = new DimOverlay();
        readonly Forms.NotifyIcon _tray;
        readonly HwndSource _hotkeyWindow;
        readonly DispatcherTimer _autoHide;

        readonly Window _popup;
        readonly Slider _brightness, _contrast, _dim;
        readonly TextBlock _brightnessText, _contrastText, _dimText, _status;
        readonly FrameworkElement _presets, _contrastRow;
        readonly CheckBox _autoStart;

        bool _syncing;          // 모니터 값을 화면에 반영하는 중 (모니터로 다시 보내지 않음)
        int _edits;             // 사용자가 값을 바꾼 횟수. 늦게 도착한 읽기 결과를 버리는 데 쓴다.
        bool _exiting;
        bool _moved;            // 사용자가 창을 끌어 옮겼으면 그 자리를 유지한다.

        public TrayApp(Application app, bool startHidden)
        {
            _app = app;

            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Popup.xaml"))
                _popup = (Window)XamlReader.Load(xaml);

            _brightness = Find<Slider>("Brightness");
            _contrast = Find<Slider>("Contrast");
            _dim = Find<Slider>("Dim");
            _brightnessText = Find<TextBlock>("BrightnessText");
            _contrastText = Find<TextBlock>("ContrastText");
            _dimText = Find<TextBlock>("DimText");
            _status = Find<TextBlock>("Status");
            _presets = Find<FrameworkElement>("Presets");
            _contrastRow = Find<FrameworkElement>("ContrastRow");
            _autoStart = Find<CheckBox>("AutoStart");

            _brightness.ValueChanged += delegate
            {
                _brightnessText.Text = Percent(_brightness);
                UpdateTooltip();
                SendToMonitor(MonitorControl.Brightness, _brightness);
            };
            _contrast.ValueChanged += delegate
            {
                _contrastText.Text = Percent(_contrast);
                SendToMonitor(MonitorControl.Contrast, _contrast);
            };
            _dim.ValueChanged += delegate
            {
                _dimText.Text = Percent(_dim);
                _overlay.SetLevel((int)_dim.Value);
                _settings.Dim = (int)_dim.Value;
            };
            foreach (var slider in new[] { _brightness, _contrast, _dim })
                slider.PreviewMouseWheel += OnSliderWheel;

            Preset("Day", 70);
            Preset("Evening", 40);
            Preset("Night", 20);
            Find<Button>("Reset").Click += delegate { ResetToOriginal(); };
            Find<Button>("NightLight").Click += delegate { Process.Start("ms-settings:nightlight"); };
            Find<Button>("Close").Click += delegate { HidePopup(); };
            Find<Button>("Theme").Click += delegate
            {
                _settings.LightTheme = !_settings.LightTheme;
                ApplyTheme();
                _settings.Save();
            };
            Find<FrameworkElement>("Header").MouseLeftButtonDown += delegate { DragPopup(); };
            ApplyTheme();

            AutoStart.RefreshPath();
            _autoStart.IsChecked = AutoStart.Enabled;
            _autoStart.Checked += delegate { AutoStart.Enabled = true; };
            _autoStart.Unchecked += delegate { AutoStart.Enabled = false; };

            // 단축키로 잠깐 뜬 창도 한 번 클릭하면 X를 누를 때까지 열어 둔다.
            _popup.Activated += delegate { _autoHide.Stop(); };
            _popup.SizeChanged += delegate { PlacePopup(); };
            _popup.PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) HidePopup(); };
            _popup.Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (_exiting) return;
                e.Cancel = true; // Alt+F4는 종료가 아니라 숨기기
                HidePopup();
            };

            _autoHide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _autoHide.Tick += delegate { if (!_popup.IsMouseOver) HidePopup(); };

            _tray = new Forms.NotifyIcon
            {
                Icon = Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location),
                Text = "밝기 조절",
                Visible = true,
                ContextMenuStrip = new Forms.ContextMenuStrip()
            };
            _tray.ContextMenuStrip.Items.Add("열기", null, delegate { Open(); });
            _tray.ContextMenuStrip.Items.Add("종료", null, delegate { _exiting = true; _app.Shutdown(); });
            _tray.MouseUp += delegate(object s, Forms.MouseEventArgs e)
            {
                if (e.Button != Forms.MouseButtons.Left) return;
                if (_popup.IsVisible) HidePopup(); else Open();
            };

            _hotkeyWindow = new HwndSource(new HwndSourceParameters("BrightnessTray.Hotkeys") { ParentWindow = new IntPtr(-3) });
            _hotkeyWindow.AddHook(OnWindowMessage);
            const uint ctrlAlt = 0x0002 | 0x0001;
            bool up = Native.RegisterHotKey(_hotkeyWindow.Handle, HotkeyUp, ctrlAlt, 0x21);     // PgUp
            bool down = Native.RegisterHotKey(_hotkeyWindow.Handle, HotkeyDown, ctrlAlt, 0x22); // PgDn
            if (!up || !down) Find<TextBlock>("HotkeyHint").Text = "단축키를 다른 프로그램이 쓰고 있어요";

            _monitor.WriteFailed += delegate
            {
                _app.Dispatcher.BeginInvoke(new Action(delegate { ShowStatus("모니터에 값을 보내지 못했어요. 잠시 후 다시 해보세요."); }));
            };
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            _app.SessionEnding += delegate { _exiting = true; _settings.Save(); };

            _dim.Value = _settings.Dim;
            if (startHidden) SyncFromMonitor(); else Open();
        }

        T Find<T>(string name) where T : class { return (T)_popup.FindName(name); }

        static string Percent(Slider s) { return ((int)s.Value).ToString(CultureInfo.InvariantCulture) + "%"; }

        void Preset(string name, int percent)
        {
            Find<Button>(name).Click += delegate { _brightness.Value = percent; };
        }

        static void OnSliderWheel(object sender, MouseWheelEventArgs e)
        {
            ((Slider)sender).Value += e.Delta > 0 ? 5 : -5;
            e.Handled = true;
        }

        void SendToMonitor(byte code, Slider slider)
        {
            if (_syncing) return;
            _edits++;
            _monitor.Set(code, (int)slider.Value);
        }

        void ResetToOriginal()
        {
            if (_brightness.IsEnabled && _settings.OriginalBrightness >= 0) _brightness.Value = _settings.OriginalBrightness;
            if (_contrast.IsEnabled && _settings.OriginalContrast >= 0) _contrast.Value = _settings.OriginalContrast;
            _dim.Value = 0;
        }

        // 모니터 버튼으로 바꾼 값도 맞게 보이도록, 창을 열 때마다 실제 값을 읽어온다.
        void SyncFromMonitor()
        {
            int editsAtStart = _edits;
            Task.Factory.StartNew(delegate
            {
                var state = _monitor.Read();
                _app.Dispatcher.BeginInvoke(new Action(delegate { Apply(state, editsAtStart); }));
            });
        }

        void Apply(MonitorState state, int editsAtStart)
        {
            bool hasBrightness = state.Brightness >= 0, hasContrast = state.Contrast >= 0;
            _brightness.IsEnabled = _presets.IsEnabled = hasBrightness;
            _contrast.IsEnabled = hasContrast;
            _contrastRow.Visibility = hasContrast ? Visibility.Visible : Visibility.Collapsed;

            if (_edits == editsAtStart)
            {
                _syncing = true;
                if (hasBrightness) _brightness.Value = state.Brightness;
                if (hasContrast) _contrast.Value = state.Contrast;
                _syncing = false;
                if (hasBrightness && _settings.OriginalBrightness < 0) _settings.OriginalBrightness = state.Brightness;
                if (hasContrast && _settings.OriginalContrast < 0) _settings.OriginalContrast = state.Contrast;
            }

            _brightnessText.Text = hasBrightness ? Percent(_brightness) : "-";
            _contrastText.Text = Percent(_contrast);
            ShowStatus(hasBrightness ? null
                : "모니터가 밝기 신호에 응답하지 않아요. 모니터 메뉴에서 DDC/CI를 켜거나, 아래 '더 어둡게'를 쓰세요.");
            UpdateTooltip();
        }

        void ShowStatus(string text)
        {
            _status.Text = text ?? "";
            _status.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        void UpdateTooltip()
        {
            if (_tray != null && _brightness.IsEnabled) _tray.Text = "밝기 " + Percent(_brightness);
        }

        public void Open()
        {
            _autoHide.Stop();
            SyncFromMonitor();
            _popup.ShowActivated = true;
            _popup.Show();
            PlacePopup();
            _popup.Activate();
        }

        // 단축키를 눌렀을 때: 하던 작업의 포커스를 뺏지 않고 잠깐만 보여준다.
        void Peek()
        {
            if (_popup.IsVisible && !_autoHide.IsEnabled) return; // 직접 열어 둔 창은 그대로 둔다
            if (!_popup.IsVisible)
            {
                _popup.ShowActivated = false;
                _popup.Show();
                PlacePopup();
            }
            _autoHide.Stop();
            _autoHide.Start();
        }

        void HidePopup()
        {
            _autoHide.Stop();
            if (_exiting || !_popup.IsVisible) return;
            _popup.Hide();
            _settings.Save();
        }

        void ApplyTheme()
        {
            var themes = _popup.Resources.MergedDictionaries;
            themes.Clear();
            themes.Add((ResourceDictionary)_popup.Resources[_settings.LightTheme ? "LightTheme" : "DarkTheme"]);
        }

        void DragPopup()
        {
            double left = _popup.Left, top = _popup.Top;
            _popup.DragMove(); // 마우스를 놓을 때까지 돌아오지 않는다
            if (_popup.Left != left || _popup.Top != top) _moved = true;
        }

        void PlacePopup()
        {
            if (_moved) return;
            var area = SystemParameters.WorkArea;
            _popup.Left = area.Right - _popup.ActualWidth - 12;
            _popup.Top = area.Bottom - _popup.ActualHeight - 12;
        }

        IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_HOTKEY = 0x0312;
            if (msg == WM_HOTKEY)
            {
                handled = true;
                if (_brightness.IsEnabled) _brightness.Value += wParam.ToInt32() == HotkeyUp ? 5 : -5;
                Peek();
            }
            return IntPtr.Zero;
        }

        void OnDisplayChanged(object sender, EventArgs e)
        {
            _app.Dispatcher.BeginInvoke(new Action(delegate
            {
                _overlay.CoverAllScreens();
                _moved = false; // 화면 구성이 바뀌면 창이 화면 밖에 남지 않게 제자리로
                PlacePopup();
                SyncFromMonitor();
            }));
        }

        public void Dispose()
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeyUp);
            Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeyDown);
            _hotkeyWindow.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _overlay.Dispose();
            _settings.Save();
            _monitor.Dispose();
        }
    }

    struct MonitorState
    {
        public int Brightness, Contrast; // 0~100, 지원하지 않으면 -1
    }

    // DDC/CI로 모니터 자체의 밝기를 바꾼다. 통신이 느려서(수십 ms) 별도 스레드에서 마지막 값만 보낸다.
    sealed class MonitorControl : IDisposable
    {
        public const byte Brightness = 0x10, Contrast = 0x12;

        sealed class Display
        {
            public IntPtr Handle;
            public readonly Dictionary<byte, uint> Max = new Dictionary<byte, uint>();
        }

        readonly object _io = new object();
        readonly List<Display> _displays = new List<Display>();
        readonly Dictionary<byte, int> _pending = new Dictionary<byte, int>();
        readonly AutoResetEvent _wake = new AutoResetEvent(false);
        readonly Thread _worker;
        volatile bool _stopping;

        public event Action WriteFailed;

        public MonitorControl()
        {
            _worker = new Thread(WriteLoop) { IsBackground = true, Name = "DDC writer" };
            _worker.Start();
        }

        public void Set(byte code, int percent)
        {
            lock (_pending) _pending[code] = percent;
            _wake.Set();
        }

        public MonitorState Read()
        {
            lock (_io)
            {
                Rescan();
                return new MonitorState { Brightness = ReadPercent(Brightness), Contrast = ReadPercent(Contrast) };
            }
        }

        void WriteLoop()
        {
            while (true)
            {
                _wake.WaitOne();
                while (true)
                {
                    KeyValuePair<byte, int>[] batch;
                    lock (_pending)
                    {
                        batch = new List<KeyValuePair<byte, int>>(_pending).ToArray();
                        _pending.Clear();
                    }
                    if (batch.Length == 0) break;
                    foreach (var item in batch)
                    {
                        bool ok;
                        lock (_io)
                        {
                            ok = Write(item.Key, item.Value);
                            if (!ok)
                            {
                                // 절전에서 깨어난 뒤 등 핸들이 무효가 된 경우: 다시 찾아서 한 번 더 시도
                                Rescan();
                                ReadPercent(item.Key);
                                ok = Write(item.Key, item.Value);
                            }
                        }
                        var failed = WriteFailed;
                        if (!ok && failed != null) failed();
                    }
                }
                if (_stopping) return;
            }
        }

        bool Write(byte code, int percent)
        {
            bool any = false;
            foreach (var d in _displays)
            {
                uint max;
                if (!d.Max.TryGetValue(code, out max)) continue;
                uint value = (uint)Math.Round(percent / 100.0 * max);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (Native.SetVCPFeature(d.Handle, code, value)) { any = true; break; }
                    Thread.Sleep(50);
                }
            }
            return any;
        }

        // 응답한 첫 번째 모니터의 값을 돌려주고, 모든 모니터의 최댓값을 기억해 둔다.
        int ReadPercent(byte code)
        {
            int result = -1;
            foreach (var d in _displays)
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    uint current, max;
                    if (Native.GetVCPFeatureAndVCPFeatureReply(d.Handle, code, IntPtr.Zero, out current, out max) && max > 0)
                    {
                        d.Max[code] = max;
                        if (result < 0) result = (int)Math.Round(Math.Min(current, max) * 100.0 / max);
                        break;
                    }
                    Thread.Sleep(50);
                }
            }
            return result;
        }

        void Rescan()
        {
            Release();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data)
            {
                uint count;
                if (Native.GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out count) && count > 0)
                {
                    var found = new Native.PhysicalMonitor[count];
                    if (Native.GetPhysicalMonitorsFromHMONITOR(monitor, count, found))
                        foreach (var p in found) _displays.Add(new Display { Handle = p.Handle });
                }
                return true;
            }, IntPtr.Zero);
        }

        void Release()
        {
            foreach (var d in _displays) Native.DestroyPhysicalMonitor(d.Handle);
            _displays.Clear();
        }

        public void Dispose()
        {
            // 종료 직전에 바꾼 값까지 보내고 끝낸다.
            _stopping = true;
            _wake.Set();
            if (_worker.Join(2000)) lock (_io) Release();
        }
    }

    // 모니터 최저 밝기로도 부족할 때 화면 전체에 까는 반투명 검은 막. 클릭은 그대로 통과한다.
    sealed class DimOverlay : Forms.Form
    {
        public DimOverlay()
        {
            FormBorderStyle = Forms.FormBorderStyle.None;
            StartPosition = Forms.FormStartPosition.Manual;
            ShowInTaskbar = false;
            BackColor = Drawing.Color.Black;
            Opacity = 0;
            CoverAllScreens();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x00000008   // TOPMOST
                           | 0x00000020   // TRANSPARENT (클릭 통과)
                           | 0x00000080   // TOOLWINDOW (Alt+Tab에서 숨김)
                           | 0x00080000   // LAYERED
                           | 0x08000000;  // NOACTIVATE
                return p;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetWindowDisplayAffinity(Handle, 0x11); // 캡처한 화면은 어두워지지 않게 제외
        }

        public void CoverAllScreens() { Bounds = Forms.SystemInformation.VirtualScreen; }

        public void SetLevel(int percent)
        {
            Opacity = percent / 100.0;
            if (percent > 0 && !Visible) { Show(); CoverAllScreens(); }
            else if (percent == 0 && Visible) Hide();
        }
    }

    // 실행 파일 옆의 settings.ini 에 저장한다.
    sealed class Settings
    {
        readonly string _path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini");
        public int OriginalBrightness = -1, OriginalContrast = -1, Dim;
        public bool LightTheme;

        public Settings()
        {
            try
            {
                foreach (var line in File.ReadAllLines(_path))
                {
                    var parts = line.Split('=');
                    int value;
                    if (parts.Length != 2 || !int.TryParse(parts[1], out value)) continue;
                    if (parts[0] == "originalBrightness") OriginalBrightness = Math.Min(100, value);
                    else if (parts[0] == "originalContrast") OriginalContrast = Math.Min(100, value);
                    else if (parts[0] == "dim") Dim = Math.Max(0, Math.Min(70, value));
                    else if (parts[0] == "lightTheme") LightTheme = value == 1;
                }
            }
            catch (IOException) { }                 // 첫 실행이라 파일이 없음
            catch (UnauthorizedAccessException) { }
        }

        public void Save()
        {
            try
            {
                File.WriteAllLines(_path, new[]
                {
                    "originalBrightness=" + OriginalBrightness,
                    "originalContrast=" + OriginalContrast,
                    "dim=" + Dim,
                    "lightTheme=" + (LightTheme ? 1 : 0)
                });
            }
            catch (IOException) { }                 // 저장 못 해도 밝기 조절은 계속 되어야 함
            catch (UnauthorizedAccessException) { }
        }
    }

    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", ValueName = "BrightnessTray";

        static string Command { get { return "\"" + Assembly.GetExecutingAssembly().Location + "\" --tray"; } }

        public static bool Enabled
        {
            get { using (var key = Registry.CurrentUser.OpenSubKey(RunKey)) return key != null && key.GetValue(ValueName) != null; }
            set
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) key.SetValue(ValueName, Command);
                    else key.DeleteValue(ValueName, false);
                }
            }
        }

        // 실행 파일을 다른 폴더로 옮겼으면 등록된 경로를 새 위치로 고친다.
        public static void RefreshPath() { if (Enabled) Enabled = true; }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PhysicalMonitor
        {
            public IntPtr Handle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        }

        public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

        [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("dxva2.dll")] public static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
        [DllImport("dxva2.dll")] public static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PhysicalMonitor[] monitors);
        [DllImport("dxva2.dll")] public static extern bool DestroyPhysicalMonitor(IntPtr handle);
        [DllImport("dxva2.dll")] public static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr handle, byte code, IntPtr type, out uint current, out uint max);
        [DllImport("dxva2.dll")] public static extern bool SetVCPFeature(IntPtr handle, byte code, uint value);
    }
}
