// Whether Windows has Microsoft's own fix for the token leak (spec 8, "Microsoft's fix"): judged
// from the build number and UBR in the registry, read once. It only informs; the workaround and
// Keep it on work the same either way.
using System;
using System.Globalization;
using Microsoft.Win32;

namespace PoolWatch
{
    internal static class WindowsFix
    {
        public const int FixedUbr = 10075;
        public const string Update = "KB5132057";

        public enum Verdict { Unknown, Fixed, NotFixed }

        // -1 for a value that cannot be read.
        public static void Read(out int build, out int ubr)
        {
            build = ubr = -1;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (k == null) return;
                    int b;
                    object cb = k.GetValue("CurrentBuild");
                    if (cb is string && int.TryParse((string)cb, NumberStyles.None, CultureInfo.InvariantCulture, out b)) build = b;
                    object u = k.GetValue("UBR");
                    if (u is int && (int)u >= 0) ubr = (int)u;
                }
            }
            catch (Exception)
            {
                build = ubr = -1;
            }
        }

        // Pure: the table of spec 8.
        public static Verdict Judge(int build, int ubr)
        {
            if (build < 0 || ubr < 0) return Verdict.Unknown;
            if (build == 26100 || build == 26200 || build == 26300) return ubr >= FixedUbr ? Verdict.Fixed : Verdict.NotFixed;
            if (build > 26300) return Verdict.Fixed;
            return Verdict.Unknown;
        }

        // The line of 5.15, or "" when the build cannot be judged.
        public static string Line(int build, int ubr)
        {
            string here = Number(build) + "." + Number(ubr);
            switch (Judge(build, ubr))
            {
                case Verdict.Fixed:
                    return "Windows has Microsoft's fix (build " + here + "). The workaround is no longer needed.";
                case Verdict.NotFixed:
                    return "Microsoft fixed this leak in Windows build " + Number(build) + "." + Number(FixedUbr) +
                           " (" + Update + "). This PC has " + here + ".";
                default:
                    return "";
            }
        }

        public static string Word(int build, int ubr)
        {
            switch (Judge(build, ubr))
            {
                case Verdict.Fixed: return "yes";
                case Verdict.NotFixed: return "no";
                default: return "unknown";
            }
        }

        static string Number(int n)
        {
            return n.ToString(CultureInfo.InvariantCulture);
        }
    }
}
