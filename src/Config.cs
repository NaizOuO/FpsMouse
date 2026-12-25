using System;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

namespace FpsMouse
{
    // Optional settings, stored next to the exe.
    sealed class Config
    {
        static string FilePath { get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "FpsMouse2.ini"); } }
        public string Target = "DeskIn";
        public double Speed = 1;
        public int RemoteW = 1920, RemoteH = 1080, NudgeX, NudgeY;

        public static Config Load()
        {
            Config c = new Config();
            if (!File.Exists(FilePath)) return c;
            foreach (string line in File.ReadAllLines(FilePath))
            {
                int i = line.IndexOf('=');
                if (i < 0) continue;
                string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                int n; double d;
                if (k == "target" && v != "") c.Target = v;
                else if (k == "speed" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && d > 0) c.Speed = d;
                else if (int.TryParse(v, out n))
                {
                    if (k == "remotew" && n > 0) c.RemoteW = n;
                    else if (k == "remoteh" && n > 0) c.RemoteH = n;
                    else if (k == "nudgex") c.NudgeX = n;
                    else if (k == "nudgey") c.NudgeY = n;
                }
            }
            return c;
        }

        public void Save()
        {
            try
            {
                File.WriteAllLines(FilePath, new string[] { "target=" + Target, "speed=" + Speed.ToString(CultureInfo.InvariantCulture),
                    "remotew=" + RemoteW, "remoteh=" + RemoteH, "nudgex=" + NudgeX, "nudgey=" + NudgeY });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // FpsMouse2.log: window size, cursor visibility and counts. Never keys or positions.
    static class Log
    {
        static readonly object gate = new object();
        static int lines;

        public static void Write(string s)
        {
            lock (gate)
            {
                if (++lines > 3000) return;
                try { File.AppendAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "FpsMouse2.log"), DateTime.Now.ToString("MM-dd HH:mm:ss.fff ") + s + "\r\n"); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
