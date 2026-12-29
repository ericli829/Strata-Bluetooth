using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Text.RegularExpressions;

internal static class StrataLauncher
{
    // Pass a credential-free local Windows proxy only to the desktop and its children.
    internal static ProcessStartInfo Desktop(string path)
    {
        var start = new ProcessStartInfo(path) {
            WorkingDirectory = Path.GetDirectoryName(path), UseShellExecute = false
        };
        var env = start.EnvironmentVariables;
        string workspace = Environment.GetEnvironmentVariable("STRATA_WORKSPACE", EnvironmentVariableTarget.User);
        if (Directory.Exists(workspace)) env["STRATA_WORKSPACE"] = workspace;
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
        {
            if (key == null || !Object.Equals(key.GetValue("ProxyEnable"), 1)) return start;
            var match = Regex.Match(Convert.ToString(key.GetValue("ProxyServer")),
                @"^(?:http://)?(?:127\.0\.0\.1|localhost):(\d{1,5})/?$", RegexOptions.IgnoreCase);
            if (!match.Success) return start;
            int port = Int32.Parse(match.Groups[1].Value);
            if (port < 1 || port > 65535) return start;
            env["HTTP_PROXY"] = env["HTTPS_PROXY"] = "http://127.0.0.1:" + port;
            env["NO_PROXY"] = "localhost,127.0.0.1,::1,[::1]" +
                (String.IsNullOrEmpty(env["NO_PROXY"]) ? "" : "," + env["NO_PROXY"]);
        }
        return start;
    }

    [STAThread]
    static int Main(string[] args)
    {
        string root = AppDomain.CurrentDomain.BaseDirectory;
        try
        {
            string[] paths = File.ReadAllLines(Path.Combine(root, "launch-paths.txt"));
            bool check = args.Length == 1 && args[0] == "--check";
            if (!File.Exists(paths[0])) throw new FileNotFoundException(paths[0]);
            if (!check)
                using (Process.Start(Desktop(paths[0]))) { }

            if (!File.Exists(paths[1])) throw new FileNotFoundException(paths[1]);
            bool first;
            using (var gate = new Mutex(true, @"Local\StrataBluetooth-Launcher", out first))
            {
                if (!first) return 0;
                Mutex running;
                if (Mutex.TryOpenExisting(@"Local\StrataBluetooth-bcca0ff8", out running))
                {
                    running.Dispose();
                    return check ? 10 : 0;
                }
                if (check) return 0;
                using (var bridge = Process.Start(new ProcessStartInfo(paths[1]) {
                    WorkingDirectory = Path.GetDirectoryName(paths[1]), UseShellExecute = false
                }))
                {
                    File.WriteAllText(Path.Combine(root, "bridge.pid"), bridge.Id.ToString());
                    bridge.WaitForInputIdle(3000);
                }
            }
            return 0;
        }
        catch (Exception e)
        {
            if (args.Length == 0) MessageBox.Show(e.Message, "Strata + Bridge");
            return 1;
        }
    }
}
