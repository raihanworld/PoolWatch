// Number formatting rules from spec 5.6. The window passes the current culture; --dump uses
// invariant culture directly; the self-test pins en-US so its expectations are fixed.
using System;
using System.Globalization;

namespace PoolWatch
{
    internal static class Fmt
    {
        // Built from code points so the source stays ASCII.
        public static readonly string Minus = ((char)0x2212).ToString();
        public static readonly string Dash = ((char)0x2013).ToString();
        public static readonly string Arrow = ((char)0x2192).ToString();
        public static readonly string Ellipsis = ((char)0x2026).ToString();
        static readonly string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };

        public static string Bytes(double b)
        {
            return Bytes(b, CultureInfo.CurrentCulture, false);
        }

        // Three significant digits with binary units ("874 MB", "2.31 GB", "11.1 GB"). The unit
        // switches before the rounded number could reach 1000, so "1000 MB" never appears.
        public static string Bytes(double b, IFormatProvider c, bool trimZeros)
        {
            if (double.IsNaN(b) || double.IsInfinity(b)) return Dash;
            bool negative = b < 0;
            double v = Math.Abs(b);
            int u = 0;
            while (u < units.Length - 1 && v >= 999.5)
            {
                v /= 1024;
                u++;
            }
            string s;
            if (u == 0) s = Math.Round(v).ToString("0", c);
            else if (v >= 99.95) s = v.ToString("0", c);
            else if (v >= 9.995) s = v.ToString("0.0", c);
            else s = v.ToString("0.00", c);
            if (trimZeros) s = TrimZeros(s, c);
            return (negative ? Minus : "") + s + " " + units[u];
        }

        // Scale labels: "20 GB" rather than "20.0 GB".
        public static string ScaleBytes(double b)
        {
            return Bytes(b, CultureInfo.CurrentCulture, true);
        }

        static string TrimZeros(string s, IFormatProvider c)
        {
            NumberFormatInfo nfi = NumberFormatInfo.GetInstance(c);
            string sep = nfi.NumberDecimalSeparator;
            int at = s.IndexOf(sep, StringComparison.Ordinal);
            if (at < 0) return s;
            int end = s.Length;
            while (end > at + sep.Length && s[end - 1] == '0') end--;
            if (end == at + sep.Length) end = at;
            return s.Substring(0, end);
        }

        public static string Count(double n)
        {
            return Count(n, CultureInfo.CurrentCulture);
        }

        public static string Count(double n, IFormatProvider c)
        {
            if (double.IsNaN(n)) return Dash;
            double r = Math.Round(n);
            string s = Math.Abs(r).ToString("N0", c);
            return (r < 0 ? Minus : "") + s;
        }

        // One decimal below 10, whole numbers from 10 ("2.4", "21").
        public static string Rate(double v)
        {
            return Rate(v, CultureInfo.CurrentCulture);
        }

        public static string Rate(double v, IFormatProvider c)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return Dash;
            double a = Math.Abs(v);
            string s;
            bool zero;
            if (Math.Round(a, 1) < 10)
            {
                double r = Math.Round(a, 1);
                s = r.ToString("0.0", c);
                zero = r == 0;
            }
            else
            {
                double r = Math.Round(a);
                s = r.ToString("N0", c);
                zero = false;
            }
            return (v < 0 && !zero ? Minus : "") + s;
        }

        public static string Percent(double v)
        {
            return Percent(v, CultureInfo.CurrentCulture);
        }

        public static string Percent(double v, IFormatProvider c)
        {
            if (double.IsNaN(v)) return Dash;
            return Math.Round(v).ToString("0", c) + "%";
        }

        // Signed with a real minus sign: "+120", "−38", "0".
        public static string Change(double v)
        {
            return Change(v, CultureInfo.CurrentCulture);
        }

        public static string Change(double v, IFormatProvider c)
        {
            if (double.IsNaN(v)) return Dash;
            double r = Math.Round(v);
            if (r == 0) return "0";
            string s = Math.Abs(r).ToString("N0", c);
            return (r > 0 ? "+" : Minus) + s;
        }

        public static string Ago(double seconds)
        {
            int s = (int)Math.Round(seconds);
            if (s < 1) return "now";
            if (s < 60) return s.ToString(CultureInfo.CurrentCulture) + " s ago";
            if (s < 3600) return (s / 60).ToString(CultureInfo.CurrentCulture) + " min " + (s % 60).ToString(CultureInfo.CurrentCulture) + " s ago";
            return (s / 3600).ToString(CultureInfo.CurrentCulture) + " h " + ((s % 3600) / 60).ToString(CultureInfo.CurrentCulture) + " min ago";
        }

        // --dump: invariant culture, no grouping.
        public static string Inv(double v, string format)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "";
            return v.ToString(format, CultureInfo.InvariantCulture);
        }
    }
}
