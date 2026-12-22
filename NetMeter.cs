// عدّاد النت - الإصدار 1
// برنامج صغير يسجل استهلاك الإنترنت على الكمبيوتر يوم بيوم ويعرض إجمالي الشهر.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NetMeter
{
    static class Program
    {
        public const string AppVersion = "1";
        public const string AppName = "عدّاد النت";

        [STAThread]
        static void Main(string[] args)
        {
            bool created;
            using (Mutex m = new Mutex(true, "NetMeter_ByClaude_SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("البرنامج شغال بالفعل - دوّر على أيقونته جنب الساعة تحت.", AppName,
                        MessageBoxButtons.OK, MessageBoxIcon.Information,
                        MessageBoxDefaultButton.Button1, MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool startHidden = args.Any(a => a.Equals("/tray", StringComparison.OrdinalIgnoreCase));
                Application.Run(new MainForm(startHidden));
            }
        }
    }

    // ===================== تخزين البيانات =====================
    class DayUsage
    {
        public DateTime Date;
        public long Down;
        public long Up;
        public long Total { get { return Down + Up; } }
    }

    class UsageStore
    {
        readonly string path;
        readonly object locker = new object();
        public readonly SortedDictionary<DateTime, DayUsage> Days = new SortedDictionary<DateTime, DayUsage>();

        public UsageStore(string filePath)
        {
            path = filePath;
            Load();
        }

        public string FilePath { get { return path; } }

        void Load()
        {
            if (!File.Exists(path)) return;
            try
            {
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string[] p = line.Split(',');
                    if (p.Length < 3) continue;
                    DateTime d;
                    if (!DateTime.TryParseExact(p[0].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) continue;
                    long down, up;
                    if (!long.TryParse(p[1].Trim(), out down)) continue;
                    if (!long.TryParse(p[2].Trim(), out up)) continue;
                    Days[d] = new DayUsage { Date = d, Down = down, Up = up };
                }
            }
            catch { }
        }

        public void Add(DateTime day, long down, long up)
        {
            lock (locker)
            {
                DayUsage u;
                if (!Days.TryGetValue(day.Date, out u))
                {
                    u = new DayUsage { Date = day.Date };
                    Days[day.Date] = u;
                }
                u.Down += down;
                u.Up += up;
            }
        }

        public DayUsage Get(DateTime day)
        {
            lock (locker)
            {
                DayUsage u;
                if (Days.TryGetValue(day.Date, out u)) return u;
                return new DayUsage { Date = day.Date };
            }
        }

        public List<DayUsage> Month(int year, int month)
        {
            lock (locker)
            {
                return Days.Values.Where(d => d.Date.Year == year && d.Date.Month == month)
                    .Select(d => new DayUsage { Date = d.Date, Down = d.Down, Up = d.Up }).ToList();
            }
        }

        public List<DateTime> Months()
        {
            lock (locker)
            {
                return Days.Keys.Select(d => new DateTime(d.Year, d.Month, 1)).Distinct().OrderByDescending(d => d).ToList();
            }
        }

        public void Save()
        {
            lock (locker)
            {
                try
                {
                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("date,download_bytes,upload_bytes");
                    foreach (DayUsage u in Days.Values)
                        sb.AppendLine(u.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "," + u.Down + "," + u.Up);
                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                }
                catch { }
            }
        }
    }

    // ===================== قراءة عدادات كارت الشبكة =====================
    class NetSampler
    {
        class Last { public long Rx; public long Tx; }
        readonly Dictionary<string, Last> last = new Dictionary<string, Last>();

        static readonly string[] SkipWords = { "virtual", "vmware", "virtualbox", "hyper-v", "loopback", "pseudo",
            "tap-", "tap ", "wireguard", "tunnel", "vpn", "teredo", "isatap", "bluetooth", "wan miniport", "npcap", "filter" };

        static bool Counted(NetworkInterface ni)
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) return false;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return false;
            string desc = ((ni.Description ?? "") + " " + (ni.Name ?? "")).ToLowerInvariant();
            foreach (string w in SkipWords) if (desc.Contains(w)) return false;
            return true;
        }

        static long Delta(long cur, long prev)
        {
            if (cur >= prev) return cur - prev;
            // العداد رجع لورا: إما لفّ (عداد 32 بت عدّى 4 جيجا) أو الكارت اتفصل واتوصل تاني
            if (prev > 0xC0000000L && prev <= 0xFFFFFFFFL) return (0xFFFFFFFFL - prev) + cur + 1;
            return cur;
        }

        // يرجع الاستهلاك من آخر قراءة (تحميل، رفع)
        public void Sample(out long down, out long up)
        {
            down = 0; up = 0;
            NetworkInterface[] all;
            try { all = NetworkInterface.GetAllNetworkInterfaces(); }
            catch { return; }

            foreach (NetworkInterface ni in all)
            {
                try
                {
                    if (!Counted(ni)) continue;
                    if (ni.OperationalStatus != OperationalStatus.Up) { last.Remove(ni.Id); continue; }
                    IPv4InterfaceStatistics s = ni.GetIPv4Statistics();
                    long rx = s.BytesReceived, tx = s.BytesSent;
                    Last l;
                    if (last.TryGetValue(ni.Id, out l))
                    {
                        long dr = Delta(rx, l.Rx), dt = Delta(tx, l.Tx);
                        // حماية من أرقام غريبة (أكتر من 2 جيجا في 5 ثواني)
                        if (dr < 2000000000L) down += dr;
                        if (dt < 2000000000L) up += dt;
                        l.Rx = rx; l.Tx = tx;
                    }
                    else
                    {
                        last[ni.Id] = new Last { Rx = rx, Tx = tx };
                    }
                }
                catch { }
            }
        }
    }

    // ===================== أدوات =====================
    static class Fmt
    {
        public static string Size(long bytes)
        {
            double b = bytes;
            if (b >= 1024.0 * 1024 * 1024) return (b / (1024.0 * 1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + " جيجا";
            if (b >= 1024.0 * 1024) return (b / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " ميجا";
            if (b >= 1024.0) return (b / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " كيلو";
            return bytes.ToString(CultureInfo.InvariantCulture) + " بايت";
        }

        static readonly string[] DayNames = { "الأحد", "الإثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت" };
        static readonly string[] MonthNames = { "يناير", "فبراير", "مارس", "أبريل", "مايو", "يونيو", "يوليو", "أغسطس", "سبتمبر", "أكتوبر", "نوفمبر", "ديسمبر" };

        public static string DayName(DateTime d) { return DayNames[(int)d.DayOfWeek]; }
        public static string MonthName(DateTime d) { return MonthNames[d.Month - 1] + " " + d.Year; }
        public static string DateText(DateTime d) { return d.Day + " " + MonthNames[d.Month - 1]; }
    }

    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "NetMeterByClaude";

        public static bool IsOn()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(ValueName) != null;
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(ValueName, "\"" + Application.ExecutablePath + "\" /tray");
                    else if (k.GetValue(ValueName) != null) k.DeleteValue(ValueName);
                }
            }
            catch { }
        }
    }

    // ===================== الشاشة الرئيسية =====================
    class MainForm : Form
    {
        readonly UsageStore store;
        readonly NetSampler sampler = new NetSampler();
        readonly System.Windows.Forms.Timer sampleTimer = new System.Windows.Forms.Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        bool reallyExit;
        bool startHidden;
        int ticks;
        DateTime lastDay = DateTime.Today;

        Label lblTodayTotal, lblTodayDetail, lblMonthTotal, lblMonthDetail, lblAvg, lblFooter;
        ComboBox cboMonth;
        DataGridView grid;
        CheckBox chkAuto;

        static readonly Color Bg = Color.FromArgb(24, 28, 38);
        static readonly Color Card = Color.FromArgb(36, 42, 56);
        static readonly Color Accent = Color.FromArgb(64, 196, 255);
        static readonly Color Accent2 = Color.FromArgb(120, 230, 150);
        static readonly Color TextDim = Color.FromArgb(170, 178, 195);

        public MainForm(bool hidden)
        {
            startHidden = hidden;
            string dir = Path.GetDirectoryName(Application.ExecutablePath);
            store = new UsageStore(Path.Combine(dir, "NetData.csv"));

            Text = Program.AppName + " - الإصدار " + Program.AppVersion;
            RightToLeft = RightToLeft.Yes;
            RightToLeftLayout = true;
            Font = new Font("Segoe UI", 10f);
            BackColor = Bg;
            ForeColor = Color.White;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(620, 640);
            MinimumSize = new Size(560, 520);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildUi();

            tray.Icon = Icon ?? SystemIcons.Application;
            tray.Text = Program.AppName;
            tray.Visible = true;
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.RightToLeft = RightToLeft.Yes;
            menu.Items.Add("فتح البرنامج", null, delegate { ShowMe(); });
            menu.Items.Add("خروج نهائي (هيوقف التسجيل)", null, delegate { ExitApp(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowMe(); };

            long b1, b2;
            sampler.Sample(out b1, out b2); // أول قراءة = نقطة البداية بس
            sampleTimer.Interval = 5000;
            sampleTimer.Tick += OnTick;
            sampleTimer.Start();

            SystemEvents.SessionEnding += delegate { store.Save(); };
            RefreshAll();
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden)
            {
                startHidden = false;
                if (!IsHandleCreated) CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        Label MakeLabel(string text, float size, Color color, bool bold)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = false;
            l.Dock = DockStyle.Top;
            l.TextAlign = ContentAlignment.MiddleCenter;
            l.ForeColor = color;
            l.Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            l.Height = (int)(size * 2.1f) + 4;
            return l;
        }

        Panel MakeCard(string title, out Label big, out Label detail, Color color)
        {
            Panel p = new Panel();
            p.BackColor = Card;
            p.Dock = DockStyle.Fill;
            p.Margin = new Padding(8);
            p.Padding = new Padding(6);
            detail = MakeLabel("", 9.5f, TextDim, false);
            big = MakeLabel("0", 20f, color, true);
            Label t = MakeLabel(title, 11f, TextDim, false);
            p.Controls.Add(detail);
            p.Controls.Add(big);
            p.Controls.Add(t);
            return p;
        }

        void BuildUi()
        {
            TableLayoutPanel cards = new TableLayoutPanel();
            cards.Dock = DockStyle.Top;
            cards.Height = 140;
            cards.ColumnCount = 2;
            cards.RowCount = 1;
            cards.Padding = new Padding(8, 8, 8, 0);
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            cards.Controls.Add(MakeCard("النهارده", out lblTodayTotal, out lblTodayDetail, Accent), 0, 0);
            cards.Controls.Add(MakeCard("الشهر ده", out lblMonthTotal, out lblMonthDetail, Accent2), 1, 0);

            Panel monthBar = new Panel();
            monthBar.Dock = DockStyle.Top;
            monthBar.Height = 44;
            monthBar.Padding = new Padding(16, 8, 16, 4);
            Label lm = new Label();
            lm.Text = "اعرض شهر:";
            lm.AutoSize = true;
            lm.Dock = DockStyle.Right;
            lm.TextAlign = ContentAlignment.MiddleRight;
            lm.ForeColor = TextDim;
            lm.Padding = new Padding(0, 5, 0, 0);
            cboMonth = new ComboBox();
            cboMonth.DropDownStyle = ComboBoxStyle.DropDownList;
            cboMonth.Width = 180;
            cboMonth.Dock = DockStyle.Right;
            cboMonth.SelectedIndexChanged += delegate { FillGrid(); };
            lblAvg = new Label();
            lblAvg.Dock = DockStyle.Fill;
            lblAvg.TextAlign = ContentAlignment.MiddleLeft;
            lblAvg.ForeColor = TextDim;
            monthBar.Controls.Add(lblAvg);
            monthBar.Controls.Add(cboMonth);
            monthBar.Controls.Add(lm);

            grid = new DataGridView();
            grid.Dock = DockStyle.Fill;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.BackgroundColor = Bg;
            grid.BorderStyle = BorderStyle.None;
            grid.GridColor = Color.FromArgb(50, 58, 75);
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Card;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Accent;
            grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            grid.ColumnHeadersHeight = 34;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            grid.DefaultCellStyle.BackColor = Bg;
            grid.DefaultCellStyle.ForeColor = Color.White;
            grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(45, 70, 100);
            grid.DefaultCellStyle.SelectionForeColor = Color.White;
            grid.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(30, 35, 47);
            grid.RowTemplate.Height = 30;
            grid.Columns.Add("day", "اليوم");
            grid.Columns.Add("date", "التاريخ");
            grid.Columns.Add("down", "تحميل ↓");
            grid.Columns.Add("up", "رفع ↑");
            grid.Columns.Add("total", "الإجمالي");
            grid.Columns["total"].DefaultCellStyle.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            grid.Columns["total"].DefaultCellStyle.ForeColor = Accent2;
            foreach (DataGridViewColumn c in grid.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;

            Panel gridWrap = new Panel();
            gridWrap.Dock = DockStyle.Fill;
            gridWrap.Padding = new Padding(16, 4, 16, 4);
            gridWrap.Controls.Add(grid);

            lblFooter = new Label();
            lblFooter.Dock = DockStyle.Top;
            lblFooter.Height = 30;
            lblFooter.TextAlign = ContentAlignment.MiddleCenter;
            lblFooter.ForeColor = Accent2;
            lblFooter.Font = new Font("Segoe UI", 11f, FontStyle.Bold);

            TableLayoutPanel bottom = new TableLayoutPanel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 86;
            bottom.Padding = new Padding(16, 0, 16, 8);
            bottom.ColumnCount = 2;
            bottom.RowCount = 2;
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            chkAuto = new CheckBox();
            chkAuto.Text = "يشتغل لوحده مع تشغيل الويندوز (مهم عشان ميفوّتش أي يوم)";
            chkAuto.ForeColor = Color.White;
            chkAuto.AutoSize = true;
            chkAuto.Anchor = AnchorStyles.Right;
            chkAuto.Checked = AutoStart.IsOn();
            chkAuto.CheckedChanged += delegate { AutoStart.Set(chkAuto.Checked); };
            Button btnExcel = new Button();
            btnExcel.Text = "افتح البيانات في Excel";
            btnExcel.FlatStyle = FlatStyle.Flat;
            btnExcel.BackColor = Card;
            btnExcel.ForeColor = Color.White;
            btnExcel.FlatAppearance.BorderColor = Accent;
            btnExcel.Size = new Size(180, 34);
            btnExcel.Anchor = AnchorStyles.Left;
            btnExcel.Click += delegate
            {
                store.Save();
                try { System.Diagnostics.Process.Start(store.FilePath); }
                catch { MessageBox.Show("مفيش برنامج يفتح ملفات CSV. الملف موجود هنا:\n" + store.FilePath, Program.AppName); }
            };
            lblFooter.Dock = DockStyle.Fill;
            bottom.Controls.Add(lblFooter, 0, 0);
            bottom.SetColumnSpan(lblFooter, 2);
            bottom.Controls.Add(chkAuto, 0, 1);
            bottom.Controls.Add(btnExcel, 1, 1);

            Controls.Add(gridWrap);
            Controls.Add(bottom);
            Controls.Add(monthBar);
            Controls.Add(cards);

            // أول مرة: نشغّل التشغيل التلقائي من نفسنا
            if (!File.Exists(store.FilePath) && !AutoStart.IsOn())
            {
                AutoStart.Set(true);
                chkAuto.Checked = true;
            }
        }

        void OnTick(object sender, EventArgs e)
        {
            long down, up;
            sampler.Sample(out down, out up);
            DateTime now = DateTime.Now;
            if (down > 0 || up > 0) store.Add(now, down, up);

            ticks++;
            if (ticks % 12 == 0) store.Save(); // حفظ كل دقيقة

            DayUsage today = store.Get(now);
            string tip = "النهارده: " + Fmt.Size(today.Total);
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;

            bool newDay = now.Date != lastDay;
            lastDay = now.Date;
            if (Visible) { if (newDay) RefreshAll(); else RefreshNumbers(); }
        }

        void RefreshAll()
        {
            DateTime keep = DateTime.MinValue;
            if (cboMonth.SelectedItem != null) keep = ((MonthItem)cboMonth.SelectedItem).Month;
            cboMonth.BeginUpdate();
            cboMonth.Items.Clear();
            DateTime thisMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            List<DateTime> months = store.Months();
            if (!months.Contains(thisMonth)) months.Insert(0, thisMonth);
            int sel = 0;
            for (int i = 0; i < months.Count; i++)
            {
                cboMonth.Items.Add(new MonthItem(months[i]));
                if (months[i] == keep) sel = i;
            }
            cboMonth.SelectedIndex = sel;
            cboMonth.EndUpdate();
            FillGrid();
        }

        void RefreshNumbers()
        {
            DateTime now = DateTime.Today;
            DayUsage t = store.Get(now);
            lblTodayTotal.Text = Fmt.Size(t.Total);
            lblTodayDetail.Text = "↓ " + Fmt.Size(t.Down) + "    ↑ " + Fmt.Size(t.Up);

            List<DayUsage> m = store.Month(now.Year, now.Month);
            long md = m.Sum(x => x.Down), mu = m.Sum(x => x.Up);
            lblMonthTotal.Text = Fmt.Size(md + mu);
            lblMonthDetail.Text = "↓ " + Fmt.Size(md) + "    ↑ " + Fmt.Size(mu);

            // تحديث سطر النهارده في الجدول لو الشهر الحالي معروض
            MonthItem mi = cboMonth.SelectedItem as MonthItem;
            if (mi != null && mi.Month.Year == now.Year && mi.Month.Month == now.Month) FillGrid();
        }

        void FillGrid()
        {
            MonthItem mi = cboMonth.SelectedItem as MonthItem;
            if (mi == null) return;
            List<DayUsage> days = store.Month(mi.Month.Year, mi.Month.Month).OrderByDescending(d => d.Date).ToList();

            int firstRow = grid.FirstDisplayedScrollingRowIndex;
            grid.Rows.Clear();
            foreach (DayUsage d in days)
            {
                int r = grid.Rows.Add(Fmt.DayName(d.Date), Fmt.DateText(d.Date), Fmt.Size(d.Down), Fmt.Size(d.Up), Fmt.Size(d.Total));
                if (d.Date == DateTime.Today) grid.Rows[r].DefaultCellStyle.ForeColor = Accent;
            }
            if (firstRow > 0 && firstRow < grid.Rows.Count) grid.FirstDisplayedScrollingRowIndex = firstRow;
            grid.ClearSelection();

            long total = days.Sum(x => x.Total);
            lblFooter.Text = "إجمالي " + mi + ": " + Fmt.Size(total);
            lblAvg.Text = days.Count > 0 ? "متوسط اليوم: " + Fmt.Size(total / days.Count) + "   (" + days.Count + " يوم)" : "لسه مفيش بيانات";

            DateTime now = DateTime.Today;
            DayUsage t = store.Get(now);
            lblTodayTotal.Text = Fmt.Size(t.Total);
            lblTodayDetail.Text = "↓ " + Fmt.Size(t.Down) + "    ↑ " + Fmt.Size(t.Up);
            List<DayUsage> m = store.Month(now.Year, now.Month);
            long md = m.Sum(x => x.Down), mu = m.Sum(x => x.Up);
            lblMonthTotal.Text = Fmt.Size(md + mu);
            lblMonthDetail.Text = "↓ " + Fmt.Size(md) + "    ↑ " + Fmt.Size(mu);
        }

        class MonthItem
        {
            public readonly DateTime Month;
            public MonthItem(DateTime m) { Month = m; }
            public override string ToString() { return Fmt.MonthName(Month); }
        }

        void ShowMe()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            RefreshAll();
        }

        void ExitApp()
        {
            reallyExit = true;
            Close();
        }

        bool hintShown;
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!hintShown)
                {
                    hintShown = true;
                    tray.ShowBalloonTip(3000, Program.AppName, "البرنامج لسه شغال وبيسجل جنب الساعة. دبل كليك على الأيقونة عشان تفتحه.", ToolTipIcon.Info);
                }
                return;
            }
            sampleTimer.Stop();
            store.Save();
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosing(e);
        }
    }
}
