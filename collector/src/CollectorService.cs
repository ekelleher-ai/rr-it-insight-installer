using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace RRIT.Insight
{
    /// <summary>
    /// LocalSystem service. Keeps one helper running in the active user's session
    /// (restarting it if it is closed) and writes finished events to
    /// ProgramData\RR-IT Insight\collector, which only SYSTEM and administrators can open.
    /// aw_pusher.exe reads them from there and uploads as before.
    /// </summary>
    sealed class CollectorService : ServiceBase
    {
        public const string Name = "RR-IT Insight Collector";
        static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"RR-IT Insight\collector");
        const int KeepDays = 7;

        readonly ManualResetEvent _stop = new ManualResetEvent(false);
        readonly object _lock = new object();
        Thread _thread; Segmenter _seg;
        IntPtr _job, _proc; uint _session = uint.MaxValue;
        DateTime _started, _lastSample; int _failures;
        string _app; bool _idle; DateTime _since;

        public CollectorService() { ServiceName = Name; CanShutdown = true; }

        protected override void OnStart(string[] args)
        {
            _thread = new Thread(Loop) { IsBackground = true };
            _thread.Start();
        }
        protected override void OnStop() { _stop.Set(); if (_thread != null) _thread.Join(8000); }
        protected override void OnShutdown() { OnStop(); }

        void Loop()
        {
            try
            {
                Prepare();
                _seg = new Segmenter(WriteEvent);
                DateTime tidied = DateTime.MinValue, status = DateTime.MinValue, retryAt = DateTime.MinValue;
                Log("Collector started, version " + typeof(CollectorService).Assembly.GetName().Version);
                do
                {
                    try
                    {
                        DateTime now = DateTime.UtcNow;
                        uint want = ActiveSession();
                        bool running = _proc != IntPtr.Zero && Native.WaitForSingleObject(_proc, 0) != 0;
                        bool silent = running && (now - (_lastSample > _started ? _lastSample : _started)).TotalSeconds > 60;
                        if (_proc != IntPtr.Zero && (!running || silent || want != _session))
                        {
                            bool failed = !running || silent;
                            if (failed) Log("Session helper " + (silent ? "stopped responding" : "ended") + "; restarting it");
                            _failures = failed && (now - _started).TotalSeconds < 60 ? _failures + 1 : 0;
                            StopHelper();
                            retryAt = now.AddSeconds(_failures == 0 ? 0 : Math.Min(60, 2 << Math.Min(_failures, 5)));
                        }
                        if (_proc == IntPtr.Zero && want != uint.MaxValue && now >= retryAt)
                        {
                            try { StartHelper(want); }
                            catch (Win32Exception e)
                            {
                                Log("Could not start session helper in session " + want + ": " + e.Message + " (" + e.NativeErrorCode + ")");
                                retryAt = now.AddSeconds(30);
                            }
                        }
                        if ((now - status).TotalSeconds >= 5) { WriteStatus(now); status = now; }
                        if ((now - tidied).TotalHours >= 6) { Tidy(now); tidied = now; }
                    }
                    catch (Exception e) { Log("Error: " + e); }
                }
                while (!_stop.WaitOne(2000));
                StopHelper();
            }
            catch (Exception e)
            {
                try { Log("Fatal: " + e); } catch { }
                Environment.Exit(1);        // service recovery settings restart it
            }
        }

        static void Prepare()
        {
            // The parent folder is writable by users (the USB watcher needs it), so this one is
            // created with, or reset to, its own permissions. A planted link is refused.
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            foreach (WellKnownSidType sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            var d = new DirectoryInfo(Dir);
            if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0) d.Delete();
            d.Refresh();
            if (!d.Exists) Directory.CreateDirectory(Dir, acl);
            Directory.SetAccessControl(Dir, acl);
            // The installer grants users access to everything under the parent folder; undo that here.
            foreach (string f in Directory.GetFiles(Dir))
            {
                if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) { File.Delete(f); continue; }
                var fa = new FileSecurity();
                fa.SetAccessRuleProtection(false, false);
                File.SetAccessControl(f, fa);
            }
        }

        static uint ActiveSession()
        {
            IntPtr info; uint n, found = uint.MaxValue, console = Native.WTSGetActiveConsoleSessionId();
            if (!Native.WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out info, out n)) return uint.MaxValue;
            try
            {
                int size = Marshal.SizeOf(typeof(Native.WTS_SESSION_INFO));
                for (int i = 0; i < n; i++)
                {
                    var s = (Native.WTS_SESSION_INFO)Marshal.PtrToStructure(IntPtr.Add(info, i * size), typeof(Native.WTS_SESSION_INFO));
                    if (s.State != 0 || s.SessionId == 0) continue;     // 0 = WTSActive
                    IntPtr token;
                    if (!Native.WTSQueryUserToken(s.SessionId, out token)) continue;   // nobody signed in
                    Native.CloseHandle(token);
                    if (s.SessionId == console || found == uint.MaxValue) found = s.SessionId;
                }
            }
            finally { Native.WTSFreeMemory(info); }
            return found;
        }

        void StartHelper(uint session)
        {
            if (_job == IntPtr.Zero)
            {
                _job = Native.CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
                var li = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION { LimitFlags = 0x2000 };   // KILL_ON_JOB_CLOSE
                Native.SetInformationJobObject(_job, 9, ref li, Marshal.SizeOf(li));
            }
            IntPtr token, env = IntPtr.Zero;
            if (!Native.WTSQueryUserToken(session, out token)) throw new Win32Exception();
            SafeFileHandle read = null, write = null;
            try
            {
                var sa = new Native.SECURITY_ATTRIBUTES { inherit = 1 }; sa.nLength = Marshal.SizeOf(sa);
                if (!Native.CreatePipe(out read, out write, ref sa, 65536)) throw new Win32Exception();
                Native.SetHandleInformation(read, 1, 0);
                if (!Native.CreateEnvironmentBlock(out env, token, false)) env = IntPtr.Zero;
                string exe = typeof(CollectorService).Assembly.Location;
                var si = new Native.STARTUPINFO { lpDesktop = @"winsta0\default", dwFlags = 0x100, hStdOutput = write.DangerousGetHandle() };
                si.cb = Marshal.SizeOf(si);
                Native.PROCESS_INFORMATION pi;
                if (!Native.CreateProcessAsUserW(token, exe, new StringBuilder("\"" + exe + "\" --session"), IntPtr.Zero, IntPtr.Zero,
                        true, 0x08000000 | 0x400, env, Path.GetDirectoryName(exe), ref si, out pi)) throw new Win32Exception();
                Native.CloseHandle(pi.hThread);
                Native.AssignProcessToJobObject(_job, pi.hProcess);
                _proc = pi.hProcess; _session = session; _started = DateTime.UtcNow;
                SafeFileHandle r = read; read = null;
                new Thread(() => ReadSamples(r)) { IsBackground = true }.Start();
            }
            finally
            {
                if (read != null) read.Dispose();
                if (write != null) write.Dispose();
                if (env != IntPtr.Zero) Native.DestroyEnvironmentBlock(env);
                Native.CloseHandle(token);
            }
        }

        void StopHelper()
        {
            if (_proc != IntPtr.Zero)
            {
                Native.TerminateProcess(_proc, 0);
                Native.WaitForSingleObject(_proc, 3000);
                Native.CloseHandle(_proc);
                _proc = IntPtr.Zero;
            }
            _session = uint.MaxValue;
            lock (_lock) { if (_seg != null) _seg.Stop(); _app = null; }
        }

        void ReadSamples(SafeFileHandle h)
        {
            try
            {
                using (var r = new StreamReader(new FileStream(h, FileAccess.Read, 4096, false), Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        DateTime now = DateTime.UtcNow;
                        Sample s = Text.Unpack(line, now);
                        if (s == null) continue;
                        lock (_lock)
                        {
                            _lastSample = now;
                            _seg.Add(s);
                            string what = s.Url ?? s.App;
                            if (what != _app || _seg.IsIdle != _idle) { _app = what; _idle = _seg.IsIdle; _since = now; }
                        }
                    }
                }
            }
            catch (Exception e) { Log("Reading from helper: " + e.Message); }
        }

        static void WriteEvent(Segment s)
        {
            File.AppendAllText(Path.Combine(Dir, "events-" + s.Start.ToString("yyyyMMdd") + ".jsonl"), Text.EventLine(s) + "\n", new UTF8Encoding(false));
        }

        void WriteStatus(DateTime now)
        {
            string json;
            lock (_lock)
                json = "{\"at\":\"" + Text.Iso(now) + "\",\"current\":" + Text.Json(_app) + ",\"idle\":" + (_idle ? "true" : "false")
                    + ",\"since\":" + (_app == null ? "null" : "\"" + Text.Iso(_since) + "\"") + "}";
            string path = Path.Combine(Dir, "status.json"), tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }

        static void Tidy(DateTime now)
        {
            foreach (string f in Directory.GetFiles(Dir, "events-*.jsonl"))
                if ((now - File.GetLastWriteTimeUtc(f)).TotalDays > KeepDays) File.Delete(f);
        }

        static void Log(string m)
        {
            string p = Path.Combine(Dir, "collector.log");
            try
            {
                if (File.Exists(p) && new FileInfo(p).Length > 1000000) { File.Delete(p + ".old"); File.Move(p, p + ".old"); }
                File.AppendAllText(p, Text.Iso(DateTime.UtcNow) + " " + m + Environment.NewLine);
            }
            catch (IOException) { }
        }
    }

    static class Program
    {
        static int Main(string[] a)
        {
            if (a.Length > 0 && a[0] == "--session") return SessionHelper.Run();
            if (a.Length > 1 && a[0] == "--selftest")
            {
                int n; if (a.Length < 3 || !int.TryParse(a[2], out n)) n = 60;
                return SessionHelper.SelfTest(a[1], n);
            }
            ServiceBase.Run(new CollectorService());
            return 0;
        }
    }
}
