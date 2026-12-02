using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BrightnessLink
{
    static class Program
    {
        public static string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        public static string LogPath = Path.Combine(BaseDir, "log.txt");

        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            bool isNew = false;
            using (var mtx = new Mutex(true, "BrightnessLink_SingleInstance", out isNew))
            {
                if (!isNew)
                {
                    try
                    {
                        using (var ev = EventWaitHandle.OpenExisting("BrightnessLink_Show"))
                        {
                            ev.Set();
                        }
                    }
                    catch { }
                    return;
                }
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Log("==== start " + DateTime.Now.ToString("s") + " admin=" + IsAdmin());
                var form = new MainForm();
                var showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, "BrightnessLink_Show");
                var watcher = new Thread(delegate()
                {
                    while (true)
                    {
                        try
                        {
                            showEvt.WaitOne();
                            try
                            {
                                form.BeginInvoke((MethodInvoker)delegate { form.ShowFromTray(); });
                            }
                            catch { }
                        }
                        catch { }
                    }
                });
                watcher.IsBackground = true;
                watcher.Start();
                Application.Run(form);
                Log("==== exit");
            }
        }

        public static bool IsAdmin()
        {
            try
            {
                var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(id)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        public static void Log(string s)
        {
            try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + Environment.NewLine); }
            catch { }
        }
    }

    // ---------- DDC/CI 外接屏 ----------
    class DdcMonitor
    {
        public IntPtr Handle;
        public string Name = "Monitor";
        public Rectangle Bounds;
        public bool Supported;
        public int Current = -1;

        [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
        [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr h, uint v);
        [DllImport("dxva2.dll")] public static extern bool DestroyPhysicalMonitor(IntPtr h);

        public bool Read()
        {
            if (Handle == IntPtr.Zero) return false;
            uint mn, cur, mx;
            for (int t = 0; t < 2; t++)
            {
                if (GetMonitorBrightness(Handle, out mn, out cur, out mx) && mx > 0)
                {
                    Supported = true;
                    Current = (int)cur;
                    return true;
                }
                Thread.Sleep(50);
            }
            return false;
        }

        public bool Write(int percent)
        {
            if (Handle == IntPtr.Zero) return false;
            uint v = (uint)Math.Max(0, Math.Min(100, percent));
            for (int t = 0; t < 2; t++)
            {
                if (SetMonitorBrightness(Handle, v)) { Supported = true; Current = (int)v; return true; }
                Thread.Sleep(50);
            }
            return false;
        }
    }

    static class Ddc
    {
        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
        delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, IntPtr rc, IntPtr data);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFO mi);
        [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr h, out uint n);
        [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr h, uint n, [Out] PHYSICAL_MONITOR[] arr);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PHYSICAL_MONITOR { public IntPtr hPhysicalMonitor; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription; }

        public static List<DdcMonitor> Enumerate()
        {
            var list = new List<DdcMonitor>();
            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hMon, IntPtr hdc, IntPtr rc, IntPtr d)
                {
                    var mi = new MONITORINFO();
                    mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                    GetMonitorInfo(hMon, ref mi);
                    var bounds = Rectangle.FromLTRB(mi.rcMonitor.left, mi.rcMonitor.top, mi.rcMonitor.right, mi.rcMonitor.bottom);
                    uint n;
                    if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out n) && n > 0)
                    {
                        var arr = new PHYSICAL_MONITOR[n];
                        if (GetPhysicalMonitorsFromHMONITOR(hMon, n, arr))
                        {
                            for (int i = 0; i < n; i++)
                            {
                                var m = new DdcMonitor();
                                m.Handle = arr[i].hPhysicalMonitor;
                                m.Name = arr[i].szPhysicalMonitorDescription;
                                m.Bounds = bounds;
                                m.Read();
                                list.Add(m);
                                Program.Log("ddc " + m.Bounds + " supported=" + m.Supported + " cur=" + m.Current);
                            }
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch (Exception e) { Program.Log("ddc enum err " + e.Message); }
            return list;
        }
    }

    // ---------- 内置屏 WMI ----------
    class InternalPanel
    {
        public bool Available;
        public bool WriteDenied;
        public int Current = -1;

        public bool Init()
        {
            try
            {
                using (var s = new ManagementObjectSearcher("root\\wmi", "SELECT * FROM WmiMonitorBrightness"))
                using (var c = s.Get())
                {
                    foreach (ManagementObject o in c) { Available = true; break; }
                }
            }
            catch (Exception e) { Program.Log("wmi init err " + e.Message); }
            Program.Log("internal available=" + Available);
            return Available;
        }

        public int Read()
        {
            if (!Available) return -1;
            try
            {
                using (var s = new ManagementObjectSearcher("root\\wmi", "SELECT * FROM WmiMonitorBrightness"))
                using (var c = s.Get())
                {
                    foreach (ManagementObject o in c)
                    {
                        object v = o["CurrentBrightness"];
                        if (v != null) { Current = Convert.ToInt32(v); return Current; }
                    }
                }
            }
            catch (Exception e) { Program.Log("wmi read err " + e.Message); }
            return -1;
        }

        public bool Write(int percent)
        {
            if (!Available) return false;
            int target = Math.Max(0, Math.Min(100, percent));
            string err = null;
            try
            {
                using (var mc = new ManagementClass("root\\wmi", "WmiMonitorBrightnessMethods", null))
                using (var inst = mc.GetInstances())
                {
                    foreach (ManagementObject o in inst)
                    {
                        try
                        {
                            var inP = o.GetMethodParameters("WmiSetBrightness");
                            inP["Timeout"] = (uint)0;
                            inP["Brightness"] = (byte)target;
                            o.InvokeMethod("WmiSetBrightness", inP, null);
                        }
                        catch (Exception e) { err = e.Message; }
                        break;
                    }
                }
            }
            catch (Exception e) { err = e.Message; }

            int now = Read();
            if (now < 0) { Current = target; WriteDenied = false; return true; }
            if (Math.Abs(now - target) <= 2) { Current = now; WriteDenied = false; return true; }
            if (err != null) Program.Log("wmi write fail " + err + " target=" + target + " now=" + now);
            WriteDenied = true;
            Current = now;
            return false;
        }
    }

    // ---------- 自绘滑块 ----------
    class FlatSlider : Control
    {
        int value = 50;
        bool dragging;

        public event EventHandler ValueChanged;
        public event EventHandler UserInteracting;
        public event EventHandler DragEnded;

        public FlatSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Height = 34;
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        public Color Accent = Color.FromArgb(245, 197, 66);
        public Color TrackColor = Color.FromArgb(58, 61, 66);

        public int Value
        {
            get { return value; }
            set
            {
                int v = Math.Max(0, Math.Min(100, value));
                if (v == this.value) return;
                this.value = v;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        public void SetSilent(int v)
        {
            v = Math.Max(0, Math.Min(100, v));
            if (v == value) return;
            value = v;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            int pad = 10;
            int cy = Height / 2;
            int w = Width - pad * 2;
            using (var b = new SolidBrush(TrackColor)) FillRound(g, b, new Rectangle(pad, cy - 3, w, 6), 3);
            int fx = pad + (int)Math.Round(w * value / 100.0);
            using (var b = new SolidBrush(Accent)) FillRound(g, b, new Rectangle(pad, cy - 3, Math.Max(0, fx - pad), 6), 3);
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, fx - 8, cy - 8, 16, 16);
            using (var b = new SolidBrush(Accent)) g.FillEllipse(b, fx - 5, cy - 5, 10, 10);
        }

        static void FillRound(Graphics g, Brush b, Rectangle r, int rad)
        {
            if (r.Width <= 0) return;
            using (var p = new GraphicsPath())
            {
                int d = rad * 2;
                p.AddArc(r.X, r.Y, d, d, 90, 180);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
                p.CloseFigure();
                g.FillPath(b, p);
            }
        }

        int ValFromMouse(int x)
        {
            int pad = 10;
            int w = Math.Max(1, Width - pad * 2);
            double t = (x - pad) / (double)w;
            return (int)Math.Round(Math.Max(0, Math.Min(1, t)) * 100);
        }

        void Fire()
        {
            if (UserInteracting != null) UserInteracting(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            dragging = true;
            Focus();
            Fire();
            Value = ValFromMouse(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) { Fire(); Value = ValFromMouse(e.X); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
            if (DragEnded != null) DragEnded(this, EventArgs.Empty);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Up || keyData == Keys.Down) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) { Fire(); Value -= 2; e.Handled = true; }
            if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) { Fire(); Value += 2; e.Handled = true; }
        }
    }

    // ---------- 主窗口 ----------
    class MainForm : Form
    {
        readonly InternalPanel internalPanel = new InternalPanel();
        readonly List<DdcMonitor> ddcMonitors = new List<DdcMonitor>();
        readonly FlatSlider slider = new FlatSlider();
        readonly CheckBox mirrorBox = new CheckBox();
        readonly Label pctLabel = new Label();
        readonly Label intLabel = new Label();
        readonly Label extLabel = new Label();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();

        volatile int volInt = -1;
        volatile int volExt = -1;
        volatile bool volMirror = true;
        volatile int volRequest = -1;
        volatile bool volCommit = false;
        volatile bool volQuit = false;
        volatile int extOffset = 0;
        volatile int pendingExt = -1;
        DateTime pendingExtAt = DateTime.MinValue;

        int lastInt = -1, lastExt = -1;
        DateTime lastWriteInt = DateTime.MinValue;
        DateTime lastWriteExt = DateTime.MinValue;
        DateTime lastUserInput = DateTime.MinValue;
        readonly object ioLock = new object();

        public MainForm()
        {
            double k = 1.0;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96.0;

            Text = "亮度联动";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size((int)(430 * k), (int)(272 * k));
            BackColor = Color.FromArgb(31, 33, 36);
            ForeColor = Color.FromArgb(236, 236, 236);
            Font = new Font("Microsoft YaHei UI", 9.5f);
            AutoScaleMode = AutoScaleMode.None;

            var title = new Label();
            title.Text = "亮度联动";
            title.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
            title.ForeColor = Color.White;
            title.AutoSize = true;
            title.Location = new Point((int)(20 * k), (int)(16 * k));
            Controls.Add(title);

            var sub = new Label();
            sub.Text = "内置屏 + 外接显示器，调节一次两边一起变";
            sub.ForeColor = Color.FromArgb(150, 152, 156);
            sub.AutoSize = true;
            sub.Location = new Point((int)(21 * k), (int)(50 * k));
            Controls.Add(sub);

            pctLabel.Text = "--%";
            pctLabel.Font = new Font("Segoe UI", 20f, FontStyle.Bold);
            pctLabel.ForeColor = Color.FromArgb(245, 197, 66);
            pctLabel.TextAlign = ContentAlignment.MiddleRight;
            pctLabel.Location = new Point((int)(322 * k), (int)(16 * k));
            pctLabel.Size = new Size((int)(90 * k), (int)(40 * k));
            Controls.Add(pctLabel);

            slider.BackColor = BackColor;
            slider.Location = new Point((int)(14 * k), (int)(78 * k));
            slider.Size = new Size((int)(402 * k), (int)(38 * k));
            slider.ValueChanged += delegate
            {
                pctLabel.Text = slider.Value + "%";
                volRequest = slider.Value;
            };
            slider.UserInteracting += delegate { lastUserInput = DateTime.Now; };
            slider.DragEnded += delegate { volCommit = true; lastUserInput = DateTime.Now; };
            Controls.Add(slider);

            intLabel.Text = "内置屏    —";
            intLabel.ForeColor = Color.FromArgb(190, 192, 196);
            intLabel.AutoSize = true;
            intLabel.Location = new Point((int)(22 * k), (int)(128 * k));
            Controls.Add(intLabel);

            extLabel.Text = "外接屏    —";
            extLabel.ForeColor = Color.FromArgb(190, 192, 196);
            extLabel.AutoSize = true;
            extLabel.Location = new Point((int)(22 * k), (int)(154 * k));
            Controls.Add(extLabel);

            extOffset = LoadOffset();

            var offHint = new Label();
            offHint.Text = "外接屏补偿";
            offHint.ForeColor = Color.FromArgb(150, 152, 156);
            offHint.AutoSize = true;
            offHint.Location = new Point((int)(22 * k), (int)(188 * k));
            Controls.Add(offHint);

            var offVal = new Label();
            offVal.Text = FmtOffset();
            offVal.ForeColor = Color.FromArgb(220, 221, 224);
            offVal.AutoSize = true;
            offVal.Location = new Point((int)(110 * k), (int)(188 * k));
            Controls.Add(offVal);

            Func<int, Button> mkBtn = delegate(int delta)
            {
                var b = new Button();
                b.Text = delta < 0 ? "−" : "+";
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Color.FromArgb(70, 73, 78);
                b.BackColor = Color.FromArgb(43, 46, 50);
                b.ForeColor = Color.FromArgb(230, 231, 233);
                b.Font = new Font("Microsoft YaHei UI", 9f);
                b.TabStop = false;
                b.Size = new Size((int)(26 * k), (int)(22 * k));
                b.Location = new Point((int)((delta < 0 ? 156 : 190) * k), (int)(184 * k));
                b.Click += delegate
                {
                    int v = Math.Max(-30, Math.Min(30, extOffset + delta));
                    extOffset = v;
                    SaveOffset(v);
                    offVal.Text = FmtOffset();
                };
                return b;
            };
            Controls.Add(mkBtn(-1));
            Controls.Add(mkBtn(1));

            var offNote = new Label();
            offNote.Text = "外接屏偏亮就调小";
            offNote.ForeColor = Color.FromArgb(110, 112, 116);
            offNote.AutoSize = true;
            offNote.Location = new Point((int)(228 * k), (int)(188 * k));
            Controls.Add(offNote);

            mirrorBox.Text = "联动调节（调任意一处，另一边自动跟随）";
            mirrorBox.ForeColor = Color.FromArgb(220, 221, 224);
            mirrorBox.BackColor = BackColor;
            mirrorBox.AutoSize = true;
            mirrorBox.Checked = true;
            mirrorBox.Location = new Point((int)(18 * k), (int)(216 * k));
            mirrorBox.CheckedChanged += delegate { volMirror = mirrorBox.Checked; Program.Log("mirror=" + volMirror); };
            Controls.Add(mirrorBox);

            var hint = new Label();
            hint.Text = "关闭窗口 = 仍在托盘运行";
            hint.ForeColor = Color.FromArgb(110, 112, 116);
            hint.AutoSize = true;
            hint.Location = new Point((int)(272 * k), (int)(246 * k));
            Controls.Add(hint);

            BuildTray();
            uiTimer.Interval = 250;
            uiTimer.Tick += delegate { RefreshUi(); };
            uiTimer.Start();

            Load += delegate
            {
                StartWorker();
                if (Program.IsAdmin() && !IsAutostart()) SetAutostart(true);
            };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            };
            Shown += delegate { Program.Log("form shown on " + Screen.FromControl(this).DeviceName); };
        }

        public void ShowFromTray()
        {
            try
            {
                ShowInTaskbar = true;
                Show();
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
                BringToFront();
            }
            catch { }
        }

        void BuildTray()
        {
            tray.Icon = MakeIcon();
            tray.Text = "亮度联动";
            tray.Visible = true;
            var menu = new ContextMenuStrip();
            var show = new ToolStripMenuItem("打开控制面板");
            show.Click += delegate { Show(); WindowState = FormWindowState.Normal; Activate(); };
            var mirror = new ToolStripMenuItem("联动调节");
            mirror.Checked = true;
            mirror.Click += delegate
            {
                mirror.Checked = !mirror.Checked;
                mirrorBox.Checked = mirror.Checked;
            };
            var auto = new ToolStripMenuItem("开机自动启动");
            auto.Checked = IsAutostart();
            auto.Click += delegate
            {
                auto.Checked = !auto.Checked;
                SetAutostart(auto.Checked);
            };
            var quit = new ToolStripMenuItem("退出");
            quit.Click += delegate
            {
                volQuit = true;
                uiTimer.Stop();
                tray.Visible = false;
                Application.Exit();
            };
            menu.Items.Add(show);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(mirror);
            menu.Items.Add(auto);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(quit);
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { Show(); WindowState = FormWindowState.Normal; Activate(); };
            tray.BalloonTipTitle = "亮度联动已启动";
            tray.BalloonTipText = "内置屏与外接屏现在会一起变化。";
            tray.ShowBalloonTip(2500);
        }

        static Icon MakeIcon()
        {
            var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var pen = new Pen(Color.FromArgb(245, 197, 66), 3f))
                {
                    for (int i = 0; i < 8; i++)
                    {
                        double a = Math.PI * i / 4;
                        g.DrawLine(pen, 16 + (float)(Math.Cos(a) * 9f), 16 + (float)(Math.Sin(a) * 9f),
                                        16 + (float)(Math.Cos(a) * 13f), 16 + (float)(Math.Sin(a) * 13f));
                    }
                }
                using (var b = new SolidBrush(Color.FromArgb(245, 197, 66))) g.FillEllipse(b, 8, 8, 16, 16);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        void StartWorker()
        {
            internalPanel.Init();
            ddcMonitors.AddRange(Ddc.Enumerate());
            var th = new Thread(WorkerLoop);
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.MTA);
            th.Start();
        }

        int appliedInt = -1, appliedExt = -1;

        void WorkerLoop()
        {
            int tick = 0;
            int lastTv = -1;
            DateTime lastTvAt = DateTime.MinValue;

            while (!volQuit)
            {
                try
                {
                    int tv = volRequest;
                    bool commit = volCommit;
                    volCommit = false;
                    var now = DateTime.Now;

                    if (tv != lastTv) { lastTv = tv; lastTvAt = now; }
                    else if (tv >= 0 && (now - lastTvAt).TotalMilliseconds > 1500)
                    {
                        volRequest = -1; tv = -1; lastTv = -1;
                    }

                    if (tv >= 0)
                    {
                        if (appliedInt != tv && (commit || (now - lastWriteInt).TotalMilliseconds >= 90))
                        {
                            lock (ioLock) internalPanel.Write(tv);
                            appliedInt = tv;
                            lastWriteInt = DateTime.Now;
                            lastInt = tv;
                            volInt = internalPanel.Current >= 0 ? internalPanel.Current : tv;
                        }

                        int ext = clamp(tv + extOffset);
                        if (appliedExt != ext && (commit || (now - lastWriteExt).TotalMilliseconds >= 500))
                        {
                            lock (ioLock) WriteExternal(tv);
                            appliedExt = ext;
                            lastWriteExt = DateTime.Now;
                        }
                    }
                    else if (tick % 10 == 0)
                    {
                        PollAndMirror();
                        appliedInt = volInt;
                        appliedExt = volExt;
                    }

                    tick++;
                }
                catch (Exception e) { Program.Log("worker err " + e.Message); }
                Thread.Sleep(25);
            }
        }

        void PollAndMirror()
        {
            int ci = internalPanel.Available ? internalPanel.Read() : -1;
            int ce = ReadExternal();
            bool mirror = volMirror;
            var now = DateTime.Now;

            if (mirror && pendingExt < 0 && volRequest < 0)
            {
                if (ci >= 0 && lastInt >= 0 && Math.Abs(ci - lastInt) >= 2 && (now - lastWriteInt).TotalMilliseconds > 900)
                {
                    lock (ioLock) WriteExternal(ci);
                    lastWriteExt = DateTime.Now;
                    ce = clamp(ci + extOffset);
                }
                else if (ce >= 0 && lastExt >= 0 && Math.Abs(ce - lastExt) >= 2 && (now - lastWriteExt).TotalMilliseconds > 900)
                {
                    lock (ioLock) internalPanel.Write(clamp(ce - extOffset));
                    lastWriteInt = DateTime.Now;
                    ci = clamp(ce - extOffset);
                }
            }

            if (ci >= 0) { volInt = ci; lastInt = ci; }
            if (ce >= 0) { volExt = ce; lastExt = ce; }
        }

        static int clamp(int v) { return Math.Max(0, Math.Min(100, v)); }

        int ReadExternal()
        {
            int val = -1;
            foreach (var m in ddcMonitors)
            {
                if (m.Read()) val = m.Current;
            }
            return val;
        }

        void WriteExternal(int percent)
        {
            int target = clamp(percent + extOffset);
            var sw = DateTime.Now;
            foreach (var m in ddcMonitors)
            {
                m.Write(target);
            }
            Program.Log("ext write " + target + " " + (int)(DateTime.Now - sw).TotalMilliseconds + "ms");
            lastExt = target;
            volExt = target;
        }

        string FmtOffset()
        {
            return (extOffset > 0 ? "+" : "") + extOffset + "%";
        }

        const string RegPath = @"Software\BrightnessLink";

        static int LoadOffset()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RegPath))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("ExtOffset");
                        if (v != null) return Convert.ToInt32(v);
                    }
                }
            }
            catch { }
            return 0;
        }

        static void SaveOffset(int v)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RegPath))
                    if (k != null) k.SetValue("ExtOffset", v, RegistryValueKind.DWord);
            }
            catch (Exception e) { Program.Log("save offset err " + e.Message); }
        }

        void RefreshUi()
        {
            int ci = volInt, ce = volExt;
            intLabel.Text = internalPanel.Available
                ? (internalPanel.WriteDenied
                    ? "内置屏    需要管理员权限"
                    : (ci >= 0 ? "内置屏    " + ci + "%" : "内置屏    ——"))
                : "内置屏    不支持";
            extLabel.Text = ce >= 0
                ? "外接屏    " + ce + "%"
                : (volExt >= 0 ? "外接屏    " + volExt + "%" : "外接屏    ——");

            int cur = ci >= 0 ? ci : ce;
            bool recent = (DateTime.Now - lastUserInput).TotalMilliseconds < 700;
            if (cur >= 0 && !recent && volRequest < 0)
            {
                pctLabel.Text = cur + "%";
                slider.SetSilent(cur);
            }
        }

        const string TaskName = "BrightnessLink";

        bool IsAutostart()
        {
            int code = RunHidden("schtasks.exe", "/query /tn \"" + TaskName + "\"");
            return code == 0;
        }

        void SetAutostart(bool on)
        {
            if (on)
            {
                string path = Application.ExecutablePath;
                string tr = path.IndexOf(' ') >= 0 ? "\\\"" + path + "\\\"" : path;
                string args = "/create /tn \"" + TaskName + "\" /tr " + tr + " /sc onlogon /rl highest /f";
                int code = RunHidden("schtasks.exe", args);
                Program.Log("task create code=" + code + " args=" + args);
                if (code != 0) MessageBox.Show("创建开机自启任务失败（需要管理员权限）。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                int code = RunHidden("schtasks.exe", "/delete /tn \"" + TaskName + "\" /f");
                Program.Log("task delete code=" + code);
            }

            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    if (k != null) k.DeleteValue(TaskName, false);
            }
            catch { }
        }

        static int RunHidden(string exe, string args)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    return p.HasExited ? p.ExitCode : -1;
                }
            }
            catch (Exception e) { Program.Log("runhidden err " + e.Message); return -1; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { tray.Dispose(); } catch { }
                foreach (var m in ddcMonitors) { try { DdcMonitor.DestroyPhysicalMonitor(m.Handle); } catch { } }
            }
            base.Dispose(disposing);
        }
    }
}
