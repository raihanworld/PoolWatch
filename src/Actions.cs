// The two actions (move pageable memory out of RAM, and the token-leak workaround) plus the
// settings they share. The UI and the command-line modes both call these.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace PoolWatch
{
    // --test-mode (spec 7.7): every mode accepts it as the first argument. It moves settings and the
    // run log to their own registry key, the task to "PoolWatch test", and simulates the move.
    internal static class AppMode
    {
        public static bool Test;

        // --on-screen, straight after --test-mode. Without it a test-mode window stays outside every
        // display and never takes the focus, so a test cannot come over the owner's work (7.7).
        public static bool OnScreen;
        public static bool OffScreen { get { return Test && !OnScreen; } }

        public static string Suffix { get { return Test ? ".Test" : ""; } }
        public static string WindowMutex { get { return @"Local\PoolWatch" + Suffix + ".Window"; } }
        public static string ShowEvent { get { return @"Local\PoolWatch" + Suffix + ".Show"; } }
        public static string ShowQuietEvent { get { return @"Local\PoolWatch" + Suffix + ".ShowQuiet"; } }
        public static string QuitEvent { get { return @"Local\PoolWatch" + Suffix + ".Quit"; } }
        public static string DescribeFile
        {
            get { return Path.Combine(Path.GetTempPath(), Test ? "PoolWatch.Test.describe.txt" : "PoolWatch.describe.txt"); }
        }
        public static string Title { get { return Test ? "PoolWatch (test mode)" : "PoolWatch"; } }
    }

    internal static class Settings
    {
        public static string KeyPath { get { return AppMode.Test ? @"Software\PoolWatch\Test" : @"Software\PoolWatch"; } }

        public static string[] GetMulti(string name)
        {
            if (Stats.On) Stats.RegistryReads++;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (k == null) return new string[0];
                    string[] v = k.GetValue(name) as string[];
                    return v ?? new string[0];
                }
            }
            catch (Exception)
            {
                return new string[0];
            }
        }

        public static bool SetMulti(string name, string[] value)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    k.SetValue(name, value, RegistryValueKind.MultiString);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static int GetInt(string name, int fallback)
        {
            if (Stats.On) Stats.RegistryReads++;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (k == null) return fallback;
                    object v = k.GetValue(name);
                    if (v is int) return (int)v;
                }
            }
            catch (Exception)
            {
            }
            return fallback;
        }

        public static string GetString(string name)
        {
            if (Stats.On) Stats.RegistryReads++;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (k == null) return null;
                    return k.GetValue(name) as string;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static bool SetInt(string name, int value)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    k.SetValue(name, value, RegistryValueKind.DWord);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool SetString(string name, string value)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    k.SetValue(name, value, RegistryValueKind.String);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    // Moving memory out of RAM (spec 6). Empty() is the privileged call itself; Measured() adds the
    // readings a run log entry needs and is shared by --trim and the task (7.5, step 4); RunHelper()
    // is the --trim mode. Test mode never reaches the system call (7.7).
    internal static class Trim
    {
        public const int NotElevated = 740;
        public const int SimulatedMs = 300;
        public const int SettleMs = 1000;
        const int StatusAccessDenied = unchecked((int)0xC0000022);
        const int StatusNoSuchPrivilege = unchecked((int)0xC0000060);
        const int MemoryEmptyWorkingSets = 2;

        public static bool IsElevated()
        {
            IntPtr token;
            if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TokenQuery, out token)) return false;
            try
            {
                int elevated, ret;
                return Native.GetTokenInformation(token, Native.TokenElevationClass, out elevated, 4, out ret) && elevated != 0;
            }
            finally
            {
                Native.CloseHandle(token);
            }
        }

        // --trim: the exit code is the NTSTATUS of the request, or 740 when not elevated (nothing is
        // logged then). The entry it logs is of kind hand.
        public static int RunHelper()
        {
            const string mode = "--trim";
            if (!AppMode.Test && !IsElevated())
            {
                HelperLog.Write(mode, "not elevated; nothing done", NotElevated);
                return NotElevated;
            }
            using (HelperLock held = HelperLock.Take())
            {
                if (!held.Taken)
                {
                    HelperLog.Write(mode, "the helper lock was not free within 60 s; nothing done", HelperLock.TimedOut);
                    return HelperLock.TimedOut;
                }
                RunEntry e = Measured(false, AutoSettings.Load().SkipBelowMB);
                bool logged = RunLog.Write(e);
                int code = unchecked((int)e.Status);
                HelperLog.Write(mode, HelperLog.Describe(e) + (logged ? "" : "; the run log could not be written"), code);
                return code;
            }
        }

        // Reads paged pool in RAM and memory in use, moves, and reads them again a second later,
        // when the numbers have settled. Simulated in test mode: 300 ms, status 0, half the readings.
        public static RunEntry Measured(bool auto, int limitMB)
        {
            RunEntry e = new RunEntry();
            e.Utc = AutoHelper.Second(DateTime.UtcNow);
            e.Auto = auto;
            e.LimitMB = limitMB;
            long resident = -1, inUse = -1;
            int status;
            Sampler sampler = null;
            try
            {
                try { sampler = new Sampler(); }
                catch (Exception) { sampler = null; }
                if (sampler != null) AutoHelper.Readings(sampler, out resident, out inUse);
                e.ResBefore = Math.Max(0, resident);
                e.UseBefore = Math.Max(0, inUse);
                if (AppMode.Test)
                {
                    Thread.Sleep(SimulatedMs);
                    status = 0;
                    e.ResAfter = e.ResBefore / 2;
                    e.UseAfter = e.UseBefore / 2;
                }
                else
                {
                    status = Empty();
                    Thread.Sleep(SettleMs);
                    if (sampler != null) AutoHelper.Readings(sampler, out resident, out inUse);
                    e.ResAfter = Math.Max(0, resident);
                    e.UseAfter = Math.Max(0, inUse);
                }
            }
            finally
            {
                if (sampler != null) sampler.Dispose();
            }
            e.Status = unchecked((uint)status);
            e.Result = status == 0 ? RunResult.Moved : RunResult.Failed;
            return e;
        }

        // The privileged call: enable SeProfileSingleProcessPrivilege, then empty every working set
        // (NtSetSystemInformation class 80, command 2). Callers have checked elevation.
        static int Empty()
        {
            if (AppMode.Test) return 0;
            IntPtr token;
            if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TokenQuery | Native.TokenAdjustPrivileges, out token))
                return StatusAccessDenied;
            try
            {
                long luid;
                if (!Native.LookupPrivilegeValueW(null, "SeProfileSingleProcessPrivilege", out luid))
                    return StatusNoSuchPrivilege;
                Native.TokenPrivileges tp = new Native.TokenPrivileges();
                tp.Count = 1;
                tp.Luid = luid;
                tp.Attributes = Native.SePrivilegeEnabled;
                Native.SetLastErrorCode(0);
                bool ok = Native.AdjustTokenPrivileges(token, false, ref tp, Marshal.SizeOf(typeof(Native.TokenPrivileges)), IntPtr.Zero, IntPtr.Zero);
                // AdjustTokenPrivileges reports success even when the privilege was not assigned;
                // only GetLastError tells (ERROR_NOT_ALL_ASSIGNED).
                if (!ok || Marshal.GetLastWin32Error() != 0) return Native.StatusPrivilegeNotHeld;
            }
            finally
            {
                Native.CloseHandle(token);
            }
            int command = MemoryEmptyWorkingSets;
            return Native.NtSetSystemInformation(Native.SystemMemoryListInformation, ref command, 4);
        }
    }

    // The live ForegroundLockTimeout of this logon session. Nothing here writes Windows' own
    // registry copy of the setting (fWinIni is always 0).
    internal static class Flt
    {
        public const uint DefaultOff = 200000;
        public const int ChildTimeoutMs = 30000;        // the debugged child
        public const int PlainChildTimeoutMs = 10000;   // the plain child

        // Stand-ins for the timing harness and the self-test only (always null in PoolWatch itself),
        // so they can drive the steps without touching the live value. While HarnessLive is set, no
        // child process is ever started: HarnessChild answers for it, or the step is refused.
        internal static Func<uint> HarnessLive = null;
        internal static Action<uint> HarnessSet = null;
        internal static Func<int, uint, int> HarnessChild = null;

        // The ways of setting the value, in the order they are tried (section 8): the call in this
        // process; a freshly started plain child, which Windows lets make the call when a
        // long-running background process may not; the debugged child as the last resort.
        public const int StepDirect = 0, StepChild = 1, StepDebuggedChild = 2;

        // In the --workaround result line, and (LogMethod) in "set by PoolWatch ({method})".
        public static string MethodName(int step)
        {
            return step == StepDirect ? "direct" : step == StepChild ? "child" : "debugged-child";
        }

        public static string LogMethod(string method)
        {
            return method == "debugged-child" ? "debugged child" : method;
        }

        // --flt-child exit codes: its own call changed the value; Windows did not accept it; the value
        // was already the one asked for when it looked (somebody else set it: nothing to credit).
        public const int ChildChanged = 0, ChildRefused = 1, ChildAlreadyThere = 4;

        public static bool TryGet(out uint value)
        {
            if (Stats.On) Stats.FltReads++;
            if (HarnessLive != null)
            {
                value = HarnessLive();
                return true;
            }
            value = 0;
            return Native.SpiGetUInt(Native.SpiGetForegroundLockTimeout, 0, ref value, 0);
        }

        // Windows only accepts this from a process that may take the foreground, so it is checked
        // by reading the value back rather than by the return code.
        public static bool SetDirect(uint value)
        {
            CallDirect(value);
            uint after;
            return TryGet(out after) && after == value;
        }

        static void CallDirect(uint value)
        {
            if (Stats.On) Stats.FltSets++;
            if (HarnessSet != null) HarnessSet(value);
            else Native.SpiSetPtr(Native.SpiSetForegroundLockTimeout, 0, new IntPtr((long)value), 0);
        }

        internal enum StepVerdict { Credited, AlreadyThere, NotAccepted, Unreadable }

        // Honest attribution (section 8), from the readings immediately before and after one step:
        // credited only if the value was not the wanted one before it and is after it, and the step
        // itself says its call changed it (a child's exit code; always so for the direct call). A
        // value already the wanted one means somebody else set it: stop, credit nobody.
        public static StepVerdict Judge(uint wanted, bool beforeKnown, uint before, bool afterKnown, uint after, bool stepChangedIt)
        {
            if (!beforeKnown) return StepVerdict.Unreadable;
            if (before == wanted) return StepVerdict.AlreadyThere;
            if (!afterKnown) return StepVerdict.Unreadable;
            if (after != wanted) return StepVerdict.NotAccepted;
            return stepChangedIt ? StepVerdict.Credited : StepVerdict.AlreadyThere;
        }

        // Sets the value with the steps first..last, stopping at the first that changes it, or as soon
        // as the value is found already set. stop (may be null) is asked before each step.
        public static FltResult Apply(uint wanted, int first, int last, Func<bool> stop)
        {
            FltResult r = new FltResult();
            for (int step = first; step <= last; step++)
            {
                if (stop != null && stop()) break;
                uint before;
                bool beforeKnown = TryGet(out before);
                if (step == first) r.Before = beforeKnown ? before : uint.MaxValue;
                r.After = beforeKnown ? before : uint.MaxValue;
                if (!beforeKnown) return r;
                if (before == wanted)
                {
                    r.FoundThere = true;
                    return r;
                }
                string detail;
                bool changedIt = RunStep(step, wanted, out detail);
                r.Tried = step;
                if (detail.Length > 0) r.Detail = detail;
                uint after;
                bool afterKnown = TryGet(out after);
                r.After = afterKnown ? after : uint.MaxValue;
                switch (Judge(wanted, true, before, afterKnown, after, changedIt))
                {
                    case StepVerdict.Credited:
                        r.Method = MethodName(step);
                        return r;
                    case StepVerdict.AlreadyThere:
                        r.FoundThere = true;
                        return r;
                    case StepVerdict.Unreadable:
                        return r;
                }
            }
            if (r.After == uint.MaxValue)
            {
                uint v;
                if (TryGet(out v)) r.After = v;
            }
            return r;
        }

        // One step. True when the step says its own call changed the value (for the direct call the
        // readings around it decide alone).
        static bool RunStep(int step, uint value, out string detail)
        {
            detail = "";
            if (step == StepDirect)
            {
                CallDirect(value);
                return true;
            }
            int code;
            if (HarnessLive != null)
            {
                code = HarnessChild != null ? HarnessChild(step, value) : ChildRefused;
            }
            else
            {
                // The keeper, the window's switch and --logon all start children through here, so
                // two children never run at once.
                lock (childGate)
                {
                    code = step == StepChild ? RunPlainChild(value, PlainChildTimeoutMs, out detail)
                                             : RunDebuggedChild(value, ChildTimeoutMs, out detail);
                }
            }
            return code == ChildChanged;
        }

        public static string ChildCommand(string exe, uint value, bool test)
        {
            return "\"" + exe + "\" " + (test ? "--test-mode " : "") + "--flt-child " +
                   value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static void RememberPrevious(uint live)
        {
            if (live != 0) Settings.SetInt("PreviousTimeout", unchecked((int)live));
        }

        public static uint OffTarget()
        {
            uint prev = unchecked((uint)Settings.GetInt("PreviousTimeout", 0));
            return prev != 0 ? prev : DefaultOff;
        }

        public static string ResultLine(uint live, uint requested, bool applied, string method)
        {
            return "live=" + live.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                   " requested=" + requested.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                   " applied=" + (applied ? "True" : "False") + " method=" + method;
        }

        static void WriteLine(string file, string line)
        {
            if (string.IsNullOrEmpty(file)) return;
            try { File.WriteAllText(file, line + Environment.NewLine, new UTF8Encoding(false)); }
            catch (Exception) { }
        }

        static readonly object childGate = new object();

        // Starts "PoolWatch.exe --flt-child value" as a plain process (no debugger, no window, not
        // through the shell) and waits for it. Windows lets a process that has only just started
        // make the call when PoolWatch itself, running for a while in the background, may not
        // (measured 2026-11-29 with a full-screen game in front). Returns the child's exit code, or
        // -1. A child that takes longer than the limit is left to finish on its own.
        static int RunPlainChild(uint value, int timeoutMs, out string detail)
        {
            string exe = Program.ExePath;
            StringBuilder cmd = new StringBuilder(ChildCommand(exe, value, AppMode.Test));
            IntPtr si = Marshal.AllocHGlobal(Native.StartupInfoSize);
            IntPtr pi = Marshal.AllocHGlobal(Native.ProcessInfoSize);
            detail = "";
            try
            {
                Zero(si, Native.StartupInfoSize);
                Zero(pi, Native.ProcessInfoSize);
                Marshal.WriteInt32(si, 0, Native.StartupInfoSize);
                if (!Native.CreateProcessW(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, si, pi))
                {
                    detail = "CreateProcess failed: " + Marshal.GetLastWin32Error();
                    return -1;
                }
                IntPtr hProcess = Marshal.ReadIntPtr(pi, 0);
                Native.CloseHandle(Marshal.ReadIntPtr(pi, 8));
                try
                {
                    if (Native.WaitForSingleObject(hProcess, (uint)timeoutMs) != 0)
                    {
                        detail = "no exit within " + timeoutMs / 1000 + " s";
                        return -1;
                    }
                    int exitCode;
                    if (!Native.GetExitCodeProcess(hProcess, out exitCode)) return -1;
                    detail = "child exit code " + exitCode;
                    return exitCode;
                }
                finally
                {
                    Native.CloseHandle(hProcess);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(si);
                Marshal.FreeHGlobal(pi);
            }
        }

        // Starts "PoolWatch.exe --flt-child value" under a debugger and services its debug events
        // until it exits. This must run on one thread from CreateProcess to the last debug event.
        // Returns the child's exit code, or -1.
        static int RunDebuggedChild(uint value, int timeoutMs, out string detail)
        {
            string exe = Program.ExePath;
            StringBuilder cmd = new StringBuilder(ChildCommand(exe, value, AppMode.Test));
            IntPtr si = Marshal.AllocHGlobal(Native.StartupInfoSize);
            IntPtr pi = Marshal.AllocHGlobal(Native.ProcessInfoSize);
            IntPtr ev = Marshal.AllocHGlobal(Native.DebugEventSize);
            int exitCode = -1;
            detail = "";
            try
            {
                Zero(si, Native.StartupInfoSize);
                Zero(pi, Native.ProcessInfoSize);
                Marshal.WriteInt32(si, 0, Native.StartupInfoSize);
                if (!Native.CreateProcessW(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, Native.DebugOnlyThisProcess,
                                           IntPtr.Zero, null, si, pi))
                {
                    detail = "CreateProcess failed: " + Marshal.GetLastWin32Error();
                    return -1;
                }
                IntPtr hProcess = Marshal.ReadIntPtr(pi, 0);
                IntPtr hThread = Marshal.ReadIntPtr(pi, 8);
                int childPid = Marshal.ReadInt32(pi, 16);
                // If PoolWatch itself exits mid-way, leave the child running instead of killing it.
                Native.DebugSetProcessKillOnExit(false);
                Stopwatch sw = Stopwatch.StartNew();
                bool sawLoaderBreak = false;
                bool exited = false;
                while (true)
                {
                    long left = timeoutMs - sw.ElapsedMilliseconds;
                    if (left <= 0 || !Native.WaitForDebugEvent(ev, (uint)left))
                    {
                        Native.DebugActiveProcessStop(childPid);
                        detail = "no exit within " + timeoutMs / 1000 + " s; detached";
                        break;
                    }
                    int code = Marshal.ReadInt32(ev, 0);
                    int pid = Marshal.ReadInt32(ev, 4);
                    int tid = Marshal.ReadInt32(ev, 8);
                    uint cont = Native.DbgContinue;
                    if (code == 1)
                    {
                        // Exceptions: swallow only the loader's initial breakpoint; hand every
                        // other one back to the child exactly as if no debugger were present.
                        uint exc = (uint)Marshal.ReadInt32(ev, 16);
                        if (exc == 0x80000003 && !sawLoaderBreak) sawLoaderBreak = true;
                        else cont = Native.DbgExceptionNotHandled;
                    }
                    else if (code == 3 || code == 6)
                    {
                        // Process created / DLL loaded: the debugger owns an image file handle.
                        IntPtr hFile = Marshal.ReadIntPtr(ev, 16);
                        if (hFile != IntPtr.Zero) Native.CloseHandle(hFile);
                    }
                    Native.ContinueDebugEvent(pid, tid, cont);
                    if (code == 5 && pid == childPid) { exited = true; break; }
                }
                if (exited) Native.GetExitCodeProcess(hProcess, out exitCode);
                Native.CloseHandle(hThread);
                Native.CloseHandle(hProcess);
            }
            finally
            {
                Marshal.FreeHGlobal(si);
                Marshal.FreeHGlobal(pi);
                Marshal.FreeHGlobal(ev);
            }
            if (detail.Length == 0) detail = "child exit code " + exitCode;
            return exitCode;
        }

        static void Zero(IntPtr p, int size)
        {
            for (int i = 0; i < size; i += 8) Marshal.WriteInt64(p, i, 0);
        }

        // --workaround on|off|status [file]
        public static int RunCommand(string mode, string file)
        {
            mode = (mode ?? "").ToLowerInvariant();
            uint live;
            bool known = TryGet(out live);
            if (mode == "status")
            {
                WriteLine(file, ResultLine(live, live, known, "none"));
                return 0;
            }
            if (mode != "on" && mode != "off") return 2;
            bool on = mode == "on";
            if (on && known) RememberPrevious(live);
            uint target = on ? 0 : OffTarget();
            // The method that changed the value, or none (already as requested, set by somebody
            // else meanwhile, or not accepted).
            string method = "none";
            if (!known || live != target)
            {
                FltResult r = Apply(target, StepDirect, StepDebuggedChild, null);
                if (r.Method.Length > 0) method = r.Method;
            }
            uint after;
            bool applied = TryGet(out after) && after == target;
            WriteLine(file, ResultLine(after, target, applied, method));
            return applied ? 0 : 1;
        }

        // --flt-child value [file]: the child itself (plain or debugged). Its exit code says whether
        // its own call changed the value (ChildChanged), was refused, or found it already set.
        public static int RunChild(string valueText, string file)
        {
            uint value;
            if (!uint.TryParse(valueText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value))
                return ChildRefused;
            uint before;
            if (TryGet(out before) && before == value)
            {
                WriteLine(file, ResultLine(before, value, true, "none"));
                return ChildAlreadyThere;
            }
            Native.SetLastErrorCode(0);
            Native.SpiSetPtr(Native.SpiSetForegroundLockTimeout, 0, new IntPtr((long)value), 0);
            uint after;
            bool applied = TryGet(out after) && after == value;
            WriteLine(file, ResultLine(after, value, applied, Native.IsDebuggerPresent() ? "debugged-child" : "child"));
            return applied ? ChildChanged : ChildRefused;
        }

        // --logon: apply 0 at sign-in, then check again at 30, 90, 180 and 300 s because Windows (or
        // an app) may set its own value shortly after sign-in. Each checkpoint retries (see
        // ApplyZeroWithRetries), so the helper ends a little over five minutes after its start.
        public static int RunLogon()
        {
            if (Settings.GetInt("ApplyAtSignIn", 0) != 1) return 0;
            Stopwatch sw = Stopwatch.StartNew();
            ApplyZeroWithRetries();
            int[] checkpoints = { 30000, 90000, 180000, 300000 };
            foreach (int at in checkpoints)
            {
                long wait = at - sw.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep((int)wait);
                ApplyZeroWithRetries();
            }
            return 0;
        }

        // Windows refuses a foreground-related change, even from a debugged process, while a menu is
        // open or the foreground program has locked foreground changes (seen while a game ran in a
        // browser). So each checkpoint tries up to five times, 2 s apart, until the live value is 0.
        public const int LogonAttempts = 5, LogonRetryMs = 2000;

        static void ApplyZeroWithRetries()
        {
            uint live;
            if (TryGet(out live) && live != 0) WorkaroundLog.Write("found off", live, live);
            for (int attempt = 1; attempt <= LogonAttempts; attempt++)
            {
                if (ApplyZero()) return;
                if (attempt < LogonAttempts) Thread.Sleep(LogonRetryMs);
            }
        }

        // True when nothing more is to be done: the live value is 0 now, or it cannot be read. The
        // same order as everywhere (this process is fresh at its start, so the direct call usually
        // does it there; later checkpoints need the child).
        static bool ApplyZero()
        {
            uint live;
            if (!TryGet(out live) || live == 0) return true;
            RememberPrevious(live);
            FltResult r = Apply(0, StepDirect, StepDebuggedChild, null);
            if (r.Method.Length > 0) WorkaroundLog.Write("set by PoolWatch (" + LogMethod(r.Method) + ")", live, r.After);
            else if (r.FoundThere) WorkaroundLog.Write("found on", live, r.After);
            else WorkaroundLog.Write("not accepted", live, r.After);
            return r.Done || r.After == uint.MaxValue;
        }
    }

    // What setting the value came to (Flt.Apply).
    internal sealed class FltResult
    {
        public string Method = "";              // the step that changed it ("direct", "child", "debugged-child"); "" if none did
        public bool FoundThere;                 // the value was already the wanted one before a step: somebody else set it
        public uint Before = uint.MaxValue;     // live value before the first step (MaxValue: unknown)
        public uint After = uint.MaxValue;      // live value after the last step
        public int Tried = -1;                  // the last step made
        public string Detail = "";

        public bool Done { get { return Method.Length > 0 || FoundThere; } }
    }

    internal static class RunKey
    {
        const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "PoolWatch";

        // One Run value, two possible commands (section 8): --tray when "Start with Windows" is on,
        // otherwise --logon when "Turn it on at every sign-in" is on, otherwise no value at all.
        public static string Command(string exe, bool tray)
        {
            return "\"" + exe + "\" " + (tray ? "--tray" : "--logon");
        }

        public static string Desired(bool startWithWindows, bool applyAtSignIn, string exe)
        {
            if (startWithWindows) return Command(exe, true);
            if (applyAtSignIn) return Command(exe, false);
            return null;
        }

        // Writes or removes the Run value to match both switches. Test mode never touches it.
        public static bool Apply(string exe)
        {
            if (AppMode.Test) return false;
            string want = Desired(Settings.GetInt("StartWithWindows", 0) == 1, Settings.GetInt("ApplyAtSignIn", 0) == 1, exe);
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunPath))
                {
                    if (want != null) k.SetValue(ValueName, want, RegistryValueKind.String);
                    else k.DeleteValue(ValueName, false);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static string Current()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunPath))
                    return k == null ? null : k.GetValue(ValueName) as string;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static bool SetStartWithWindows(bool on, string exe)
        {
            if (AppMode.Test) return false;
            Settings.SetInt("StartWithWindows", on ? 1 : 0);
            return Apply(exe);
        }

        public static bool PointsHere(string exe)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunPath))
                {
                    if (k == null) return false;
                    string v = k.GetValue(ValueName) as string;
                    if (string.IsNullOrEmpty(v)) return false;
                    string path;
                    v = v.Trim();
                    if (v.StartsWith("\""))
                    {
                        int end = v.IndexOf('"', 1);
                        if (end < 0) return false;
                        path = v.Substring(1, end - 1);
                    }
                    else
                    {
                        int sp = v.IndexOf(' ');
                        path = sp < 0 ? v : v.Substring(0, sp);
                    }
                    return string.Equals(Path.GetFullPath(path), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool SetSignIn(bool on, string exe)
        {
            bool saved = Settings.SetInt("ApplyAtSignIn", on ? 1 : 0);
            if (AppMode.Test) return saved;
            return Apply(exe) && saved;
        }
    }
}
