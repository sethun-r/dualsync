using System;
using System.Threading;
using System.Windows.Forms;

namespace DualSync.Gui
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            bool created;
            using (var mutex = new Mutex(true, @"Local\DualSync.SingleInstance", out created))
            {
                if (!created)
                {
                    // already running (maybe hidden in the tray): ask that instance to show its window
                    try { using (var ev = EventWaitHandle.OpenExisting(@"Local\DualSync.Show")) ev.Set(); } catch { }
                    return 0;
                }

                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) =>
                {
                    AppLog.Write("unexpected error: " + e.Exception);
                    MessageBox.Show("DualSync hit an unexpected error:\r\n\r\n" + e.Exception.Message + "\r\n\r\nDetails were written to the log (Settings > Open log folder).",
                        "DualSync", MessageBoxButtons.OK, MessageBoxIcon.Error);
                };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => AppLog.Write("fatal error: " + e.ExceptionObject);

                bool checkUi = Array.IndexOf(args, "--check-ui") >= 0;
                AppSettings settings = checkUi ? new AppSettings { AutoConnectCable = false, CloseToTray = false } : SettingsStore.Load();
                bool minimized = Array.IndexOf(args, "--minimized") >= 0 || settings.StartMinimized;
                var engine = new Engine();
                var form = new MainForm(engine, settings, minimized, checkUi);

                var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DualSync.Show");
                var waiter = new Thread(() => { while (true) { showEvent.WaitOne(); form.RequestShow(); } });
                waiter.IsBackground = true;
                waiter.Start();

                Application.Run(form);
                if (checkUi) return form.CheckPassed ? 0 : 1;
            }
            return 0;
        }
    }
}
