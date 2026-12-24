using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Unlocker
{
    public class Failure { public string Path; public int Code; }
    public class Locker { public int Pid; public string Name; public bool Critical; }
    public class ScanResult
    {
        public long Files, Folders, Bytes;
        public List<string> Locked = new List<string>();
    }

    // Works through file handles opened with backup/restore privileges, so NTFS permissions are
    // bypassed without rewriting any ACL. Links and junctions are removed, never followed.
    public static class Core
    {
        const uint DELETE = 0x10000, SYNC = 0x100000, READ_ATTR = 0x80, LIST = 1, WRITE_DATA = 2;
        const uint ATTR_READONLY = 1, ATTR_DIR = 0x10, ATTR_REPARSE = 0x400;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, IntPtr buf, uint len);
        [DllImport("kernel32", SetLastError = true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle h, int cls, ref uint info, uint len);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder sb, uint len, uint flags);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetFileAttributesW(string name, uint attrs);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileExW(string from, string to, uint flags);
        [DllImport("ntdll")]
        static extern uint NtQueryInformationFile(SafeFileHandle h, IntPtr[] iosb, IntPtr buf, uint len, int cls);
        [DllImport("kernel32", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32", SetLastError = true)]
        static extern bool IsProcessCritical(IntPtr h, out bool critical);
        [DllImport("kernel32")]
        static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32")]
        static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr p, uint access, out IntPtr token);
        [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool LookupPrivilegeValueW(string sys, string name, out long luid);
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct TokenPriv { public uint Count; public long Luid; public uint Attr; }
        [DllImport("advapi32", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr t, bool off, ref TokenPriv n, uint len, IntPtr old, IntPtr ret);

        /// Returns true only when every privilege was granted (needs administrator).
        public static bool EnablePrivileges()
        {
            IntPtr t;
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out t)) return false;
            bool all = true;
            foreach (string n in new[] { "SeBackupPrivilege", "SeRestorePrivilege", "SeDebugPrivilege" })
            {
                var p = new TokenPriv { Count = 1, Attr = 2 };
                bool ok = LookupPrivilegeValueW(null, n, out p.Luid) && AdjustTokenPrivileges(t, false, ref p, 0, IntPtr.Zero, IntPtr.Zero);
                if (!ok || Marshal.GetLastWin32Error() != 0) all = false;
            }
            CloseHandle(t);
            return all;
        }

        static SafeFileHandle Open(string path, uint access)
        {
            // share all | OPEN_EXISTING | BACKUP_SEMANTICS + OPEN_REPARSE_POINT
            return CreateFileW(@"\\?\" + path, access, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        }

        /// Real local path (short names, SUBST drives and parent junctions resolved).
        public static string Resolve(string path)
        {
            path = path.Trim('"').Replace('/', '\\');
            if (path.StartsWith(@"\\?\")) path = path.Substring(4);
            if (path.Length > 3) path = path.TrimEnd('\\');
            if (path.Length < 3 || path[1] != ':' || path[2] != '\\')
                throw new ArgumentException("รองรับเฉพาะพาธเต็มบนไดรฟ์ในเครื่อง");
            using (var h = Open(path, READ_ATTR))
            {
                if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var sb = new StringBuilder(32768);
                uint n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                if (n == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                string r = sb.ToString();
                if (!r.StartsWith(@"\\?\") || r.Length < 7 || r[5] != ':')
                    throw new ArgumentException("ไม่รองรับไดรฟ์เครือข่าย");
                r = r.Substring(4);
                return r.Length > 3 ? r.TrimEnd('\\') : r;
            }
        }

        static bool Under(string child, string parent)
        {
            parent = parent.TrimEnd('\\');
            return child.Equals(parent, StringComparison.OrdinalIgnoreCase)
                || child.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// Reason a resolved path must not be deleted, or null when it is allowed.
        public static string BlockReason(string p)
        {
            if (p.Length <= 3) return "เป็นทั้งไดรฟ์";
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sys = win.Substring(0, 3);
            string users = System.IO.Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            if (Under(p, win))
            {
                foreach (string ok in new[] { @"\Temp", @"\SoftwareDistribution\Download" })
                    if (p.StartsWith(win + ok + "\\", StringComparison.OrdinalIgnoreCase)) return null;
                return "อยู่ในโฟลเดอร์ระบบ Windows";
            }
            foreach (string n in new[] { "Boot", "EFI", "Recovery", "System Volume Information", "bootmgr", "BOOTNXT", "pagefile.sys", "swapfile.sys", "hiberfil.sys" })
                if (Under(p, sys + n)) return "เป็นไฟล์ที่ Windows ใช้บูตหรือทำงาน";

            // These folders themselves, or any parent of them. Their contents are allowed.
            var keep = new List<string> { win, users, sys + "Users", sys + "Program Files", sys + "Program Files (x86)", sys + "ProgramData",
                sys + @"Program Files\WindowsApps", sys + @"ProgramData\Microsoft", AppDomain.CurrentDomain.BaseDirectory };
            foreach (string k in keep)
                if (Under(k, p)) return "เป็นโฟลเดอร์หลักของระบบหรือของโปรแกรมนี้";
            string parent = System.IO.Path.GetDirectoryName(@"\\?\" + p);
            if (parent != null && (parent.EndsWith("\\Users", StringComparison.OrdinalIgnoreCase)
                || parent.Equals(@"\\?\" + users, StringComparison.OrdinalIgnoreCase)))
                return "เป็นโฟลเดอร์ของผู้ใช้ทั้งบัญชี";
            return null;
        }

        static int Info(string p, out uint attrs, out bool realDir)
        {
            attrs = 0; realDir = false;
            IntPtr b = Marshal.AllocHGlobal(8);
            try
            {
                using (var h = Open(p, READ_ATTR))
                {
                    if (h.IsInvalid) return Marshal.GetLastWin32Error();
                    if (!GetFileInformationByHandleEx(h, 9, b, 8)) return Marshal.GetLastWin32Error();
                    attrs = (uint)Marshal.ReadInt32(b);
                    uint tag = (uint)Marshal.ReadInt32(b, 4);
                    // Name-surrogate tags are links/junctions; OneDrive folders carry other tags.
                    bool link = (attrs & ATTR_REPARSE) != 0 && (tag & 0x20000000) != 0;
                    realDir = (attrs & ATTR_DIR) != 0 && !link;
                    return 0;
                }
            }
            finally { Marshal.FreeHGlobal(b); }
        }

        static int Children(string dir, List<string> names, ref long bytes)
        {
            const int size = 65536;
            IntPtr b = Marshal.AllocHGlobal(size);
            try
            {
                using (var h = Open(dir, LIST | SYNC))
                {
                    if (h.IsInvalid) return Marshal.GetLastWin32Error();
                    while (GetFileInformationByHandleEx(h, 14, b, size))   // FileFullDirectoryInfo
                    {
                        int o = 0, next;
                        do
                        {
                            next = Marshal.ReadInt32(b, o);
                            string n = Marshal.PtrToStringUni(IntPtr.Add(b, o + 68), Marshal.ReadInt32(b, o + 60) / 2);
                            if (n != "." && n != "..") { names.Add(n); bytes += Marshal.ReadInt64(b, o + 40); }
                            o += next;
                        } while (next != 0);
                    }
                    int e = Marshal.GetLastWin32Error();
                    return e == 18 ? 0 : e;                                // ERROR_NO_MORE_FILES
                }
            }
            finally { Marshal.FreeHGlobal(b); }
        }

        static int TryOpen(string p, uint access)
        {
            using (var h = Open(p, access)) return h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        }

        /// Counts contents and finds items another program is holding. Changes nothing.
        public static void Scan(string p, ScanResult r)
        {
            uint a; bool dir;
            if (Info(p, out a, out dir) != 0) return;
            bool locked = TryOpen(p, DELETE) == 32;
            if ((a & ATTR_DIR) == 0) locked = locked || TryOpen(p, WRITE_DATA) == 32; // running exe / loaded dll
            if (locked) r.Locked.Add(p);
            if (!dir) { r.Files++; return; }
            r.Folders++;
            var names = new List<string>();
            Children(p, names, ref r.Bytes);
            foreach (string n in names) Scan(p + "\\" + n, r);
        }

        static int DeleteOne(string p, uint attrs)
        {
            using (var h = Open(p, DELETE | READ_ATTR | SYNC))
            {
                if (h.IsInvalid) return Marshal.GetLastWin32Error();
                uint f = 0x13;                                             // DELETE | POSIX | IGNORE_READONLY
                if (SetFileInformationByHandle(h, 21, ref f, 4)) return 0;
                int e = Marshal.GetLastWin32Error();
                if (e != 1 && e != 50 && e != 87) return e;                // only fall back where unsupported (FAT/exFAT)
                if ((attrs & ATTR_READONLY) != 0) SetFileAttributesW(@"\\?\" + p, 0x80);
                f = 1;
                return SetFileInformationByHandle(h, 4, ref f, 4) ? 0 : Marshal.GetLastWin32Error();
            }
        }

        /// Permanently deletes p and its contents. Returns false if anything was left.
        public static bool Delete(string p, List<Failure> fails)
        {
            uint a; bool dir;
            int e = Info(p, out a, out dir);
            if (e == 2 || e == 3) return true;
            if (e == 0 && dir)
            {
                var names = new List<string>(); long ignore = 0;
                e = Children(p, names, ref ignore);
                bool ok = true;
                foreach (string n in names) ok &= Delete(p + "\\" + n, fails);
                if (e == 0 && !ok) return false;
            }
            if (e == 0) e = DeleteOne(p, a);
            if (e == 0) return true;
            fails.Add(new Failure { Path = p, Code = e });
            return false;
        }

        /// Processes holding any of these files or folders.
        public static List<Locker> Lockers(IEnumerable<string> paths)
        {
            var ids = new HashSet<int>();
            foreach (string p in paths)
            {
                using (var h = Open(p, READ_ATTR))
                {
                    if (h.IsInvalid) continue;
                    for (int size = 4096; size <= 1 << 20; size *= 4)
                    {
                        IntPtr b = Marshal.AllocHGlobal(size);
                        try
                        {
                            uint st = NtQueryInformationFile(h, new IntPtr[2], b, (uint)size, 47); // FileProcessIdsUsingFile
                            if (st == 0xC0000004) continue;
                            if (st == 0)
                                for (int i = 0, n = Marshal.ReadInt32(b); i < n; i++)
                                    ids.Add((int)(long)Marshal.ReadIntPtr(b, IntPtr.Size * (i + 1)));
                            break;
                        }
                        finally { Marshal.FreeHGlobal(b); }
                    }
                }
            }
            var list = new List<Locker>();
            int self = Process.GetCurrentProcess().Id;
            foreach (int id in ids)
            {
                if (id == self) continue;
                try
                {
                    using (var pr = Process.GetProcessById(id))
                        list.Add(new Locker { Pid = id, Name = pr.ProcessName, Critical = IsCritical(id) });
                }
                catch (ArgumentException) { }
            }
            return list;
        }

        static bool IsCritical(int pid)
        {
            if (pid <= 4) return true;
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return true;                             // cannot tell, so leave it alone
            bool c;
            bool ok = IsProcessCritical(h, out c);
            CloseHandle(h);
            return !ok || c;
        }

        /// Force-closes a process, only if it is still the one that was listed.
        public static bool Kill(Locker l)
        {
            if (l.Critical || IsCritical(l.Pid)) return false;
            try
            {
                using (var p = Process.GetProcessById(l.Pid))
                {
                    if (p.ProcessName != l.Name) return false;
                    p.Kill();
                    return p.WaitForExit(5000);
                }
            }
            catch (ArgumentException) { return true; }
            catch (Exception) { return false; }
        }

        /// Asks Windows to delete what is left of p at next boot, children first.
        public static bool DeleteAtReboot(string p)
        {
            uint a; bool dir;
            int e = Info(p, out a, out dir);
            if (e == 2 || e == 3) return true;
            bool ok = e == 0;
            if (dir)
            {
                var names = new List<string>(); long ignore = 0;
                ok &= Children(p, names, ref ignore) == 0;
                foreach (string n in names) ok &= DeleteAtReboot(p + "\\" + n);
            }
            return MoveFileExW(@"\\?\" + p, null, 4) && ok;
        }
    }
}
