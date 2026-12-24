using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Unlocker
{
    public class MainForm : Form
    {
        [DllImport("shell32")] static extern void DragAcceptFiles(IntPtr h, bool on);
        [DllImport("shell32", CharSet = CharSet.Unicode)] static extern uint DragQueryFileW(IntPtr d, uint i, StringBuilder sb, uint n);
        [DllImport("shell32")] static extern void DragFinish(IntPtr d);
        [DllImport("user32")] static extern bool ChangeWindowMessageFilterEx(IntPtr h, uint msg, uint act, IntPtr p);

        readonly ListBox items = new ListBox { Dock = DockStyle.Fill, SelectionMode = SelectionMode.MultiExtended, HorizontalScrollbar = true, IntegralHeight = false };
        readonly TextBox log = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.White };
        readonly FlowLayoutPanel bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        bool busy;

        public MainForm(string[] args)
        {
            Text = "Unlocker – ลบไฟล์ที่ลบไม่ได้";
            Font = new Font("Segoe UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(760, 520);
            MinimumSize = new Size(620, 420);
            StartPosition = FormStartPosition.CenterScreen;

            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 4 };
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.Controls.Add(new Label { Text = "ลากไฟล์หรือโฟลเดอร์มาวางในหน้าต่างนี้ หรือกดปุ่มเพิ่ม", AutoSize = true, Margin = new Padding(3, 0, 3, 8) });
            grid.Controls.Add(items);
            grid.Controls.Add(bar);
            grid.Controls.Add(log);
            Controls.Add(grid);

            AddButton("เพิ่มไฟล์", AddFiles);
            AddButton("เพิ่มโฟลเดอร์", AddFolder);
            AddButton("เอาออกจากรายการ", RemoveItems);
            AddButton("ดูว่าใครล็อก", delegate { Run(CheckOnly); });
            var del = AddButton("ลบถาวร", delegate { Run(DeleteAll); });
            del.BackColor = Color.FromArgb(190, 40, 40);
            del.ForeColor = Color.White;
            del.FlatStyle = FlatStyle.Flat;

            if (!Core.EnablePrivileges()) Log("คำเตือน: ไม่ได้รันแบบผู้ดูแลระบบ จึงข้ามสิทธิ์ของไฟล์ไม่ได้");
            foreach (string a in args) AddPath(a);
        }

        Button AddButton(string text, EventHandler click)
        {
            var b = new Button { Text = text, AutoSize = true, Padding = new Padding(8, 3, 8, 3), Margin = new Padding(3, 8, 5, 8) };
            b.Click += click;
            bar.Controls.Add(b);
            return b;
        }

        // Explorer is not elevated, so its drops are filtered unless these messages are allowed.
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            foreach (uint m in new uint[] { 0x233, 0x4A, 0x49 }) ChangeWindowMessageFilterEx(Handle, m, 1, IntPtr.Zero);
            DragAcceptFiles(Handle, true);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x233)
            {
                uint n = DragQueryFileW(m.WParam, 0xFFFFFFFF, null, 0);
                for (uint i = 0; i < n; i++)
                {
                    var sb = new StringBuilder(32768);
                    DragQueryFileW(m.WParam, i, sb, (uint)sb.Capacity);
                    AddPath(sb.ToString());
                }
                DragFinish(m.WParam);
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }

        void AddFiles(object s, EventArgs e)
        {
            using (var d = new OpenFileDialog { Multiselect = true, CheckFileExists = false, DereferenceLinks = false, ValidateNames = false })
                if (d.ShowDialog(this) == DialogResult.OK) foreach (string f in d.FileNames) AddPath(f);
        }

        void AddFolder(object s, EventArgs e)
        {
            using (var d = new FolderBrowserDialog { ShowNewFolderButton = false })
                if (d.ShowDialog(this) == DialogResult.OK) AddPath(d.SelectedPath);
        }

        void RemoveItems(object s, EventArgs e)
        {
            foreach (object o in items.SelectedItems.Cast<object>().ToList()) items.Items.Remove(o);
        }

        void AddPath(string p)
        {
            if (busy) return;
            try
            {
                string r = Core.Resolve(p);
                string why = Core.BlockReason(r);
                if (why != null) Log("ไม่รับ " + r + " เพราะ" + why);
                else if (!items.Items.Contains(r)) items.Items.Add(r);
            }
            catch (Exception x) { Log("เพิ่มไม่ได้: " + p + " – " + x.Message); }
        }

        void Log(string s)
        {
            if (InvokeRequired) Invoke((Action)(() => Log(s)));
            else log.AppendText(s + Environment.NewLine);
        }

        bool Ask(string text)
        {
            return (bool)Invoke((Func<bool>)(() => MessageBox.Show(this, text, "ยืนยัน", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes));
        }

        void Run(Action<List<string>> work)
        {
            var paths = items.Items.Cast<string>().ToList();
            if (paths.Count == 0) { Log("ยังไม่มีไฟล์หรือโฟลเดอร์ในรายการ"); return; }
            busy = true; bar.Enabled = false; UseWaitCursor = true;
            var t = new Thread(() =>
            {
                try { work(paths); }
                catch (Exception x) { Log("เกิดข้อผิดพลาด: " + x.Message); }
                finally { Invoke((Action)(() => { busy = false; bar.Enabled = true; UseWaitCursor = false; })); }
            }, 64 * 1024 * 1024);                                           // deep folder trees recurse
            t.IsBackground = true;
            t.Start();
        }

        static string Names(IEnumerable<Locker> l)
        {
            return string.Join("\n", l.Take(15).Select(x => "  • " + x.Name + " (PID " + x.Pid + ")")) + (l.Count() > 15 ? "\n  …" : "");
        }

        static string Short(IEnumerable<string> p)
        {
            return string.Join("\n", p.Take(8).Select(x => "  " + x)) + (p.Count() > 8 ? "\n  … รวม " + p.Count() + " รายการ" : "");
        }

        void CheckOnly(List<string> paths)
        {
            Log("กำลังตรวจ…");
            var r = new ScanResult();
            foreach (string p in paths) Core.Scan(p, r);
            var l = Core.Lockers(r.Locked);
            if (r.Locked.Count == 0) Log("ไม่พบโปรแกรมที่ล็อกอยู่");
            else
            {
                Log("ถูกล็อก " + r.Locked.Count + " รายการ:\n".Replace("\n", Environment.NewLine) + Short(r.Locked).Replace("\n", Environment.NewLine));
                Log(l.Count == 0 ? "ระบุโปรแกรมที่ล็อกไม่ได้" : "โดยโปรแกรม:" + Environment.NewLine + Names(l).Replace("\n", Environment.NewLine));
            }
        }

        // Returns true if at least one locking program was closed.
        bool OfferKill(IEnumerable<string> locked)
        {
            var l = Core.Lockers(locked);
            foreach (var c in l.Where(x => x.Critical)) Log("ไม่ปิด " + c.Name + " เพราะเป็นโปรเซสสำคัญหรือตรวจสอบไม่ได้");
            var can = l.Where(x => !x.Critical).ToList();
            if (can.Count == 0) return false;
            if (!Ask("โปรแกรมเหล่านี้กำลังใช้ไฟล์อยู่:\n\n" + Names(can) + "\n\nบังคับปิดทั้งหมดไหม? งานที่ยังไม่บันทึกจะหาย")) return false;
            bool any = false;
            foreach (var x in can)
            {
                bool ok = Core.Kill(x);
                any |= ok;
                Log((ok ? "ปิดแล้ว: " : "ปิดไม่ได้: ") + x.Name + " (PID " + x.Pid + ")");
            }
            return any;
        }

        void DeleteAll(List<string> paths)
        {
            Log("กำลังตรวจ…");
            var r = new ScanResult();
            foreach (string p in paths) Core.Scan(p, r);
            if (!Ask("ลบถาวร " + r.Files.ToString("N0") + " ไฟล์ และ " + r.Folders.ToString("N0") + " โฟลเดอร์?\n\n" + Short(paths)
                + "\n\nไม่ผ่านถังขยะ และกู้คืนไม่ได้")) { Log("ยกเลิก ยังไม่ได้ลบอะไร"); return; }
            if (r.Locked.Count > 0 && !OfferKill(r.Locked)
                && !Ask("ยังมีไฟล์ถูกล็อก " + r.Locked.Count + " รายการ\n\nลบส่วนที่เหลือต่อไหม?")) { Log("ยกเลิก ยังไม่ได้ลบอะไร"); return; }

            var fails = new List<Failure>();
            foreach (string p in paths)
            {
                // The path may have changed since it was added; check it again.
                string now;
                try { now = Core.Resolve(p); } catch (Win32Exception) { continue; }
                if (!now.Equals(p, StringComparison.OrdinalIgnoreCase) || Core.BlockReason(now) != null) { Log("ข้าม " + p + " เพราะพาธเปลี่ยนไป"); continue; }
                Core.Delete(p, fails);
            }
            if (fails.Count > 0 && OfferKill(fails.Select(f => f.Path).ToList()))
            {
                var again = fails; fails = new List<Failure>();
                foreach (var f in again) Core.Delete(f.Path, fails);
                if (fails.Count == 0) foreach (string p in paths) Core.Delete(p, fails);
            }

            foreach (var f in fails.Take(50)) Log("ลบไม่ได้: " + f.Path + " – " + new Win32Exception(f.Code).Message);
            var left = paths.Where(Exists).ToList();
            Log("ลบแล้ว " + (paths.Count - left.Count) + " จาก " + paths.Count + " รายการ");
            Invoke((Action)(() => { foreach (string p in paths.Except(left)) items.Items.Remove(p); }));

            if (left.Count > 0 && Ask("ยังเหลือ:\n\n" + Short(left) + "\n\nให้ Windows ลบตอนรีสตาร์ตครั้งถัดไปไหม?"))
                foreach (string p in left)
                    Log((Core.DeleteAtReboot(p) ? "ตั้งให้ลบตอนรีสตาร์ตแล้ว: " : "ตั้งลบตอนรีสตาร์ตได้ไม่ครบ: ") + p);
        }

        static bool Exists(string p)
        {
            try { Core.Resolve(p); return true; }
            catch (Win32Exception x) { return x.NativeErrorCode != 2 && x.NativeErrorCode != 3; }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(args));
        }
    }
}
