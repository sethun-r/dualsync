using System;
using System.Collections.Generic;
using System.IO;

namespace DualSync.Gui
{
    /// <summary>In-memory ring (shown in the Log page) plus a small rolling file in %APPDATA%\DualSync.</summary>
    public static class AppLog
    {
        static readonly object Gate = new object();
        static readonly Queue<string> Ring = new Queue<string>();
        public static event Action<string> Line;

        public static string Folder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DualSync"); }
        }

        public static void Write(string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
            lock (Gate)
            {
                Ring.Enqueue(line);
                while (Ring.Count > 500) Ring.Dequeue();
                try
                {
                    Directory.CreateDirectory(Folder);
                    string path = Path.Combine(Folder, "dualsync.log");
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 1000000)
                    {
                        string old = path + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine);
                }
                catch { /* logging must never break the app */ }
            }
            Action<string> h = Line;
            if (h != null) h(line);
        }

        public static string[] Recent()
        {
            lock (Gate) return Ring.ToArray();
        }
    }
}
