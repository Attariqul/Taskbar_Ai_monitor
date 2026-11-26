using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace TaskbarForAi
{
    public struct ProviderStat
    {
        public string Name;
        public string Model;
        public string Status;
        public long InputTokens;
        public long CacheTokens;
        public long OutputTokens;
        public int Turns;
        public double CostUsd;
        public DateTime LastUpdated;
        public long TotalTokens { get { return InputTokens + CacheTokens + OutputTokens; } }
    }

    public static class TokenCore
    {
        private static readonly Regex RxModel = new Regex("\"model\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex RxInput = new Regex("\"input_tokens\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxCacheR = new Regex("\"cache_read(?:_input)?_tokens\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxCacheW = new Regex("\"cache_creation_input_tokens\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxOutput = new Regex("\"output_tokens\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxMsgId = new Regex("\"id\"\\s*:\\s*\"(msg_[^\"]+|m\\d+)\"", RegexOptions.Compiled);
        private static readonly Regex RxPtMode = new Regex("PONYTAIL MODE (?:ACTIVE.*?level:\\s*(lite|full|ultra)|OFF)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RxSlashPt = new Regex("/ponytail(?:\\s+(lite|full|ultra|off))?\\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static string FormatTokens(long n)
        {
            if (n < 0) n = 0;
            if (n < 1000) return n.ToString(CultureInfo.InvariantCulture);
            if (n < 1000000) return (n / 1000.0).ToString("0.0", CultureInfo.InvariantCulture).Replace(".0", "") + "k";
            return (n / 1000000.0).ToString("0.0", CultureInfo.InvariantCulture).Replace(".0", "") + "M";
        }

        // Pricing [input, cacheRead, output] per 1M tokens
        public static double EstimateCost(string model, long input, long cache, long output)
        {
            string m = (model ?? "").ToLowerInvariant();
            double pIn = 2.0, pCache = 0.2, pOut = 10.0;
            if (m.Contains("opus-5-5")) { pIn = 4.0; pCache = 0.2; pOut = 20.0; }
            else if (m.Contains("opus")) { pIn = 5.0; pCache = 0.5; pOut = 25.0; }
            else if (m.Contains("sonnet")) { pIn = 3.0; pCache = 0.3; pOut = 15.0; }
            else if (m.Contains("haiku")) { pIn = 0.25; pCache = 0.03; pOut = 1.25; }
            else if (m.Contains("carbon") || m.Contains("pro")) { pIn = 2.5; pCache = 0.25; pOut = 10.0; }
            else if (m.Contains("neon") || m.Contains("argon") || m.Contains("flash")) { pIn = 0.5; pCache = 0.05; pOut = 2.0; }
            return (input * pIn + cache * pCache + output * pOut) / 1000000.0;
        }

        public static ProviderStat ParseJsonlLines(string providerName, IEnumerable<string> lines, DateTime lastWrite, out string detectedPonytailMode)
        {
            var stat = new ProviderStat
            {
                Name = providerName,
                Model = "-",
                Status = "Idle",
                LastUpdated = lastWrite
            };
            detectedPonytailMode = null;
            var seenIds = new HashSet<string>();

            foreach (string line in lines)
            {
                if (string.IsNullOrEmpty(line)) continue;

                var mPt = RxPtMode.Match(line);
                if (mPt.Success)
                    detectedPonytailMode = string.IsNullOrEmpty(mPt.Groups[1].Value) ? "off" : mPt.Groups[1].Value.ToLowerInvariant();
                else if (line.Contains("/ponytail"))
                {
                    var mSl = RxSlashPt.Match(line);
                    if (mSl.Success)
                        detectedPonytailMode = string.IsNullOrEmpty(mSl.Groups[1].Value) ? "full" : mSl.Groups[1].Value.ToLowerInvariant();
                }

                var mIn = RxInput.Match(line);
                var mOut = RxOutput.Match(line);
                if (!mIn.Success && !mOut.Success) continue;

                var mId = RxMsgId.Match(line);
                if (mId.Success && !seenIds.Add(mId.Groups[1].Value)) continue;

                long inp = mIn.Success ? long.Parse(mIn.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                long outp = mOut.Success ? long.Parse(mOut.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                long cr = 0;
                var mCr = RxCacheR.Match(line);
                if (mCr.Success) cr += long.Parse(mCr.Groups[1].Value, CultureInfo.InvariantCulture);
                var mCw = RxCacheW.Match(line);
                if (mCw.Success) cr += long.Parse(mCw.Groups[1].Value, CultureInfo.InvariantCulture);

                var mMod = RxModel.Match(line);
                if (mMod.Success && mMod.Groups[1].Value != "<synthetic>")
                    stat.Model = mMod.Groups[1].Value;

                stat.InputTokens += inp;
                stat.CacheTokens += cr;
                stat.OutputTokens += outp;
                stat.Turns++;
                stat.CostUsd += EstimateCost(stat.Model, inp, cr, outp);
            }

            if (stat.Turns > 0)
            {
                double ageSec = (DateTime.Now - lastWrite).TotalSeconds;
                stat.Status = ageSec < 45 ? "Active" : "Ready";
            }
            return stat;
        }

        public static IEnumerable<string> ReadLinesShared(string path)
        {
            var list = new List<string>();
            if (!File.Exists(path)) return list;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null) list.Add(line);
                }
            }
            catch { }
            return list;
        }
    }

    public sealed class MultiAiMonitor
    {
        public List<ProviderStat> Providers = new List<ProviderStat>();
        public string PonytailMode = "full";
        public string ConfigPath;

        public MultiAiMonitor(string appDir)
        {
            ConfigPath = Path.Combine(appDir, "ponytail-state.json");
            LoadSavedMode();
        }

        private void LoadSavedMode()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string txt = File.ReadAllText(ConfigPath).Trim().ToLowerInvariant();
                    if (txt == "lite" || txt == "full" || txt == "ultra" || txt == "off") PonytailMode = txt;
                }
            }
            catch { }
        }

        public void SetPonytailMode(string mode)
        {
            PonytailMode = mode;
            try { File.WriteAllText(ConfigPath, mode); } catch { }
        }

        public void Refresh()
        {
            var list = new List<ProviderStat>();
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // 1. Antigravity (Gemini / Claude in Antigravity brain transcripts)
            list.Add(ScanLatestJsonl("Antigravity", Path.Combine(home, ".gemini", "antigravity", "brain"), "transcript.jsonl"));

            // 2. Claude Code (~/.claude/projects)
            list.Add(ScanLatestJsonl("Claude Code", Path.Combine(home, ".claude", "projects"), "*.jsonl"));

            // 3. Codex / OpenAI (~/.codex)
            list.Add(ScanLatestJsonl("Codex / OpenAI", Path.Combine(home, ".codex"), "*.jsonl"));

            // 4. Ponytail Band Ledger CSV (~/.config/ponytail/band or D:\laporan antigravity\taskbar_for_ai)
            var ptLedger = ScanPonytailBandCsv(home);
            if (ptLedger.Turns > 0) list.Add(ptLedger);

            // 5. Cursor / Copilot process & state detector
            list.Add(ScanRunningProcesses("Cursor / IDE"));

            Providers = list;
        }

        private ProviderStat ScanLatestJsonl(string name, string rootDir, string pattern)
        {
            var empty = new ProviderStat { Name = name, Model = "-", Status = "Offline", LastUpdated = DateTime.MinValue };
            if (!Directory.Exists(rootDir)) return empty;
            try
            {
                FileInfo latest = null;
                foreach (string f in Directory.GetFiles(rootDir, pattern, SearchOption.AllDirectories))
                {
                    var fi = new FileInfo(f);
                    if (latest == null || fi.LastWriteTime > latest.LastWriteTime) latest = fi;
                }
                if (latest == null) return empty;
                string pt;
                var stat = TokenCore.ParseJsonlLines(name, TokenCore.ReadLinesShared(latest.FullName), latest.LastWriteTime, out pt);
                if (!string.IsNullOrEmpty(pt) && name == "Antigravity") PonytailMode = pt;
                return stat;
            }
            catch { return empty; }
        }

        private ProviderStat ScanPonytailBandCsv(string home)
        {
            var stat = new ProviderStat { Name = "Ponytail Ledger", Model = "multi", Status = "Idle" };
            string[] dirs = new string[]
            {
                Path.Combine(home, ".config", "ponytail", "band"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ponytail", "band")
            };
            foreach (string d in dirs)
            {
                if (!Directory.Exists(d)) continue;
                try
                {
                    foreach (string csv in Directory.GetFiles(d, "*.csv"))
                    {
                        foreach (string ln in TokenCore.ReadLinesShared(csv))
                        {
                            if (ln.StartsWith("key,") || string.IsNullOrWhiteSpace(ln)) continue;
                            string[] cols = ln.Split(',');
                            if (cols.Length >= 9)
                            {
                                double cost; long tot, outp; int turns;
                                if (double.TryParse(cols[4], NumberStyles.Any, CultureInfo.InvariantCulture, out cost)) stat.CostUsd += cost;
                                if (int.TryParse(cols[5], out turns)) stat.Turns += turns;
                                if (long.TryParse(cols[7], out tot)) stat.InputTokens += tot;
                                if (long.TryParse(cols[8], out outp)) stat.OutputTokens += outp;
                                if (cols.Length >= 15 && !string.IsNullOrEmpty(cols[14])) stat.Model = cols[14];
                                stat.Status = "Synced";
                            }
                        }
                    }
                }
                catch { }
            }
            return stat;
        }

        private ProviderStat ScanRunningProcesses(string name)
        {
            var stat = new ProviderStat { Name = name, Model = "-", Status = "Offline" };
            try
            {
                string[] targets = new string[] { "Cursor", "Code", "Antigravity", "claude", "node" };
                var found = new List<string>();
                foreach (string t in targets)
                {
                    if (Process.GetProcessesByName(t).Length > 0) found.Add(t);
                }
                if (found.Count > 0)
                {
                    stat.Model = string.Join(", ", found.ToArray());
                    stat.Status = "Running";
                }
            }
            catch { }
            return stat;
        }
    }

    public sealed class TaskbarWidgetForm : Form
    {
        // Exact Blueberry Palette from uploaded image
        public static readonly Color ColDarkNavy   = ColorTranslator.FromHtml("#0B274C");
        public static readonly Color ColCobalt     = ColorTranslator.FromHtml("#2776BB");
        public static readonly Color ColSkyBlue    = ColorTranslator.FromHtml("#63B5E5");
        public static readonly Color ColIceBlue    = ColorTranslator.FromHtml("#BFDDF7");
        public static readonly Color ColFrostWhite = ColorTranslator.FromHtml("#E3F0F8");

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        private readonly MultiAiMonitor _monitor;
        private readonly NotifyIcon _tray;
        private readonly Timer _timer;
        private bool _expanded = true;
        private Point _dragStart;
        private bool _dragging;
        private Rectangle _btnModeRect = new Rectangle(196, 12, 74, 24);
        private Rectangle _btnMinRect  = new Rectangle(276, 12, 24, 24);

        public TaskbarWidgetForm(MultiAiMonitor monitor)
        {
            _monitor = monitor;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            BackColor = ColDarkNavy;
            Size = new Size(312, 246);
            PositionNearTray();

            var menu = new ContextMenuStrip();
            menu.Items.Add("Ponytail: LITE", null, (s, e) => SwitchMode("lite"));
            menu.Items.Add("Ponytail: FULL (Default)", null, (s, e) => SwitchMode("full"));
            menu.Items.Add("Ponytail: ULTRA", null, (s, e) => SwitchMode("ultra"));
            menu.Items.Add("Ponytail: OFF", null, (s, e) => SwitchMode("off"));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Tampilkan / Sembunyikan Panel", null, (s, e) => ToggleVisible());
            menu.Items.Add("Refresh Sekarang", null, (s, e) => DoRefresh());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Keluar", null, (s, e) => Application.Exit());

            _tray = new NotifyIcon
            {
                Visible = true,
                Text = "Ponytail Multi-AI Token Monitor",
                ContextMenuStrip = menu
            };
            _tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleVisible(); };

            _timer = new Timer { Interval = 2000 };
            _timer.Tick += (s, e) => DoRefresh();
            _timer.Start();

            DoRefresh();
        }

        private void PositionNearTray()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - 14, wa.Bottom - Height - 14);
        }

        private void ToggleVisible()
        {
            if (Visible) Hide();
            else { Show(); PositionNearTray(); Activate(); }
        }

        private void SwitchMode(string mode)
        {
            _monitor.SetPonytailMode(mode);
            UpdateTrayIcon(TotalAllTokens());
            Invalidate();
        }

        private void CycleMode()
        {
            string m = _monitor.PonytailMode;
            string next = m == "full" ? "ultra" : m == "ultra" ? "lite" : m == "lite" ? "off" : "full";
            SwitchMode(next);
        }

        private long TotalAllTokens()
        {
            long sum = 0;
            foreach (var p in _monitor.Providers) sum += p.TotalTokens;
            return sum;
        }

        private double TotalAllCost()
        {
            double sum = 0;
            foreach (var p in _monitor.Providers) sum += p.CostUsd;
            return sum;
        }

        private void DoRefresh()
        {
            _monitor.Refresh();
            long tot = TotalAllTokens();
            UpdateTrayIcon(tot);
            string tip = string.Format("Ponytail [{0}] | Total: {1} tok (${2:0.00})",
                _monitor.PonytailMode.ToUpperInvariant(), TokenCore.FormatTokens(tot), TotalAllCost());
            _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            Invalidate();
        }

        private void UpdateTrayIcon(long totalTokens)
        {
            using (var bmp = new Bitmap(16, 16))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(ColDarkNavy);
                using (var pen = new Pen(ColSkyBlue, 1.5f))
                    g.DrawRectangle(pen, 1, 1, 13, 13);
                Color dotCol = _monitor.PonytailMode == "off" ? ColIceBlue : ColSkyBlue;
                using (var br = new SolidBrush(dotCol))
                    g.FillEllipse(br, 3, 3, 4, 4);
                string badge = _monitor.PonytailMode.Substring(0, 1).ToUpperInvariant();
                using (var f = new Font("Segoe UI", 6.5f, FontStyle.Bold))
                using (var tbr = new SolidBrush(ColFrostWhite))
                    g.DrawString(badge, f, tbr, 5, 4);

                IntPtr hIcon = bmp.GetHicon();
                Icon old = _tray.Icon;
                _tray.Icon = (Icon)Icon.FromHandle(hIcon).Clone();
                DestroyIcon(hIcon);
                if (old != null) old.Dispose();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // Outer frame
            using (var bg = new SolidBrush(ColDarkNavy))
                g.FillRectangle(bg, ClientRectangle);
            using (var border = new Pen(ColCobalt, 2f))
                g.DrawRectangle(border, 1, 1, Width - 2, Height - 2);

            // Top header bar
            using (var hdr = new SolidBrush(Color.FromArgb(45, ColCobalt)))
                g.FillRectangle(hdr, 2, 2, Width - 4, 44);

            // Live pulse dot + Title
            using (var pulse = new SolidBrush(ColSkyBlue))
                g.FillEllipse(pulse, 14, 19, 9, 9);
            using (var fTitle = new Font("Segoe UI", 10f, FontStyle.Bold))
            using (var brWhite = new SolidBrush(ColFrostWhite))
                g.DrawString("AI Token · Taskbar", fTitle, brWhite, 28, 14);

            // Ponytail Mode Pill Button
            Color pillBg = _monitor.PonytailMode == "ultra" ? ColSkyBlue :
                           _monitor.PonytailMode == "off"   ? Color.FromArgb(80, ColCobalt) : ColCobalt;
            Color pillFg = _monitor.PonytailMode == "ultra" ? ColDarkNavy : ColFrostWhite;
            using (var pBr = new SolidBrush(pillBg))
                g.FillRectangle(pBr, _btnModeRect);
            using (var pPen = new Pen(ColIceBlue, 1f))
                g.DrawRectangle(pPen, _btnModeRect);
            using (var fPill = new Font("Consolas", 8.2f, FontStyle.Bold))
            using (var fBr = new SolidBrush(pillFg))
            {
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("PT:" + _monitor.PonytailMode.ToUpperInvariant(), fPill, fBr, _btnModeRect, sf);
            }

            // Collapse/Expand button
            using (var mBr = new SolidBrush(ColCobalt))
                g.FillRectangle(mBr, _btnMinRect);
            using (var fMin = new Font("Consolas", 9f, FontStyle.Bold))
            using (var fBr = new SolidBrush(ColFrostWhite))
            {
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(_expanded ? "–" : "+", fMin, fBr, _btnMinRect, sf);
            }

            // Hero total bar
            long grandTotal = TotalAllTokens();
            double grandCost = TotalAllCost();
            Rectangle heroRect = new Rectangle(12, 54, Width - 24, 48);
            using (var hBr = new SolidBrush(ColCobalt))
                g.FillRectangle(hBr, heroRect);
            using (var fLbl = new Font("Segoe UI", 7.8f, FontStyle.Regular))
            using (var fBig = new Font("Consolas", 13.5f, FontStyle.Bold))
            using (var brIce = new SolidBrush(ColIceBlue))
            using (var brFrost = new SolidBrush(ColFrostWhite))
            {
                g.DrawString("TOTAL TOKENS (REAL-TIME)", fLbl, brIce, 20, 58);
                g.DrawString(TokenCore.FormatTokens(grandTotal), fBig, brFrost, 20, 74);
                string costStr = string.Format(CultureInfo.InvariantCulture, "Est. ${0:0.00}", grandCost);
                SizeF cSz = g.MeasureString(costStr, fBig);
                g.DrawString("MULTI-AI COST", fLbl, brIce, Width - 20 - cSz.Width, 58);
                g.DrawString(costStr, fBig, brFrost, Width - 20 - cSz.Width, 74);
            }

            if (!_expanded) return;

            // Provider Rows
            int y = 112;
            using (var fRowTitle = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var fRowSub   = new Font("Consolas", 7.8f, FontStyle.Regular))
            using (var brFrost   = new SolidBrush(ColFrostWhite))
            using (var brIce     = new SolidBrush(ColIceBlue))
            using (var brSky     = new SolidBrush(ColSkyBlue))
            using (var penDiv    = new Pen(Color.FromArgb(70, ColCobalt), 1f))
            {
                foreach (var p in _monitor.Providers)
                {
                    if (y + 28 > Height - 10) break;
                    Color dot = p.Status == "Active" || p.Status == "Running" ? ColSkyBlue :
                                p.Status == "Ready"  || p.Status == "Synced"  ? ColIceBlue : ColCobalt;
                    using (var dBr = new SolidBrush(dot))
                        g.FillEllipse(dBr, 14, y + 5, 7, 7);

                    g.DrawString(p.Name, fRowTitle, brFrost, 26, y + 1);
                    string modelShort = p.Model.Length > 18 ? p.Model.Substring(0, 18) : p.Model;
                    g.DrawString(modelShort + " · " + p.Status, fRowSub, brIce, 26, y + 15);

                    string tokText = p.TotalTokens > 0
                        ? string.Format("{0} ({1} out)", TokenCore.FormatTokens(p.TotalTokens), TokenCore.FormatTokens(p.OutputTokens))
                        : p.Status;
                    SizeF tSz = g.MeasureString(tokText, fRowSub);
                    g.DrawString(tokText, fRowSub, brSky, Width - 14 - tSz.Width, y + 7);

                    y += 32;
                    g.DrawLine(penDiv, 14, y - 3, Width - 14, y - 3);
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                if (_btnModeRect.Contains(e.Location)) { CycleMode(); return; }
                if (_btnMinRect.Contains(e.Location))
                {
                    _expanded = !_expanded;
                    Height = _expanded ? 246 : 112;
                    PositionNearTray();
                    Invalidate();
                    return;
                }
                _dragging = true;
                _dragStart = e.Location;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
                Location = new Point(Left + e.X - _dragStart.X, Top + e.Y - _dragStart.Y);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_timer != null) _timer.Dispose();
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }

    public static class Program
    {
        private static void RunSelfTest()
        {
            string[] sample = new string[]
            {
                "{\"step_index\":1,\"model\":\"gemini-4-argon\",\"input_tokens\":1200,\"cache_read_tokens\":800,\"output_tokens\":500}",
                "{\"type\":\"user\",\"content\":\"/ponytail ultra\"}",
                "{\"id\":\"m1\",\"model\":\"claude-opus-5-5\",\"input_tokens\":1000,\"output_tokens\":200}",
                "{\"id\":\"m1\",\"model\":\"claude-opus-5-5\",\"input_tokens\":1000,\"output_tokens\":200}"
            };
            string mode;
            var stat = TokenCore.ParseJsonlLines("TestAI", sample, DateTime.Now, out mode);
            if (mode != "ultra") throw new Exception("Expected mode ultra, got " + mode);
            if (stat.InputTokens != 2200) throw new Exception("Expected 2200 input tokens, got " + stat.InputTokens);
            if (stat.CacheTokens != 800) throw new Exception("Expected 800 cache tokens, got " + stat.CacheTokens);
            if (stat.OutputTokens != 700) throw new Exception("Expected 700 output tokens, got " + stat.OutputTokens);
            if (stat.Turns != 2) throw new Exception("Expected 2 deduplicated turns, got " + stat.Turns);
            if (TokenCore.FormatTokens(3700) != "3.7k") throw new Exception("FormatTokens failed");
            Console.WriteLine("SELF-TEST PASSED: 6/6 assertions ok (total=" + TokenCore.FormatTokens(stat.TotalTokens) + ", mode=" + mode + ")");
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--test")
            {
                RunSelfTest();
                return 0;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            var monitor = new MultiAiMonitor(appDir);
            Application.Run(new TaskbarWidgetForm(monitor));
            return 0;
        }
    }
}
