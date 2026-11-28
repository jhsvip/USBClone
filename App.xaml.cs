using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace UsbClone
{
    public partial class App : Application
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            if (e.Args != null && e.Args.Length > 0)
            {
                AttachConsole(0xFFFFFFFF);
                try
                {
                    var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                    var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
                    Console.SetOut(stdout);
                    Console.SetError(stderr);
                }
                catch { }
                int code = Cli.Cli.Run(e.Args);
                Shutdown(code);
                return;
            }
            var win = new MainWindow();
            win.Show();
        }
    }
}
