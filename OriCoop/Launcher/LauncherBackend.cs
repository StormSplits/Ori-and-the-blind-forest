using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OriCoop.Launcher
{
    internal sealed class Session
    {
        private static readonly Regex ProfilePattern = new Regex(@"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,47}\z");
        public string Address = "", Profile = "Forest02", Key = "";
        public int Port = 38729;
        public bool Windowed;

        public void Validate(string mode)
        {
            IPAddress address;
            if (!IPAddress.TryParse(Address, out address) || address.AddressFamily != AddressFamily.InterNetwork ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) || address.ToString() != Address)
                throw new InvalidOperationException("Enter the host's four-part Radmin VPN IPv4 address.");
            if (mode == "Host")
            {
                using (var local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                    try { local.Bind(new IPEndPoint(address, 0)); }
                    catch (SocketException) { throw new InvalidOperationException("This IP isn't on this PC. Copy your own address from Radmin VPN."); }
            }
            if (!ProfilePattern.IsMatch(Profile)) throw new InvalidOperationException("Use 1–48 letters, numbers, hyphens or underscores for the profile.");
            if (Port < 1 || Port > 65535) throw new InvalidOperationException("Enter a port from 1 to 65535.");
            if (Key.Length < 16) throw new InvalidOperationException("Enter the same session key on both PCs. It needs at least 16 characters.");
        }

        public static bool ValidProfile(string profile) { return ProfilePattern.IsMatch(profile); }

        public static string NewKey()
        {
            var bytes = new byte[18];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
        }
    }

    internal sealed class LauncherBackend
    {
        public readonly string Root;
        private readonly string game;
        private readonly string launcherSettings;

        public LauncherBackend(string settingsPath = null)
        {
            string path = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            Root = File.Exists(Path.Combine(path, "Start-Coop.ps1")) ? path : Path.GetDirectoryName(path);
            game = Path.GetDirectoryName(Root);
            launcherSettings = settingsPath ?? Path.Combine(Root, "profiles", "launcher.ini");
        }

        public bool InGameFolder { get { return File.Exists(Path.Combine(game, "oriDE.exe")) && File.Exists(Path.Combine(Root, "Start-Coop.ps1")); } }
        private string InstalledPlugin { get { return Path.Combine(game, "BepInEx", "plugins", "OriCoop", "OriCoop.dll"); } }

        public string InstallAction()
        {
            if (!File.Exists(InstalledPlugin)) return "Install co-op support";
            string supplied = Path.Combine(Root, "bin", "OriCoop.dll");
            if (!File.Exists(supplied)) throw new InvalidOperationException("OriCoop\\bin\\OriCoop.dll is missing. Extract the full co-op folder.");
            using (var sha = SHA256.Create())
            using (var installed = File.OpenRead(InstalledPlugin))
            using (var packaged = File.OpenRead(supplied))
                return Convert.ToBase64String(sha.ComputeHash(installed)) == Convert.ToBase64String(sha.ComputeHash(packaged))
                    ? null : "Update co-op support";
        }

        public string ProfileRoot(string mode, string profile)
        {
            if ((mode != "Host" && mode != "Join") || !Session.ValidProfile(profile))
                throw new InvalidOperationException("Use a valid role and profile name.");
            return Path.Combine(Root, "profiles", mode.ToLowerInvariant(), profile);
        }

        public ProfileIni Controls(string mode, string profile)
        {
            return new ProfileIni(Path.Combine(ProfileRoot(mode, profile), "BepInEx", "config", "ori.de.lan.coop.cfg"));
        }

        public IDisposable LockProfile(string mode, string profile)
        {
            string folder = ProfileRoot(mode, profile);
            Directory.CreateDirectory(folder);
            try { return File.Open(Path.Combine(folder, "in-use.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new InvalidOperationException("Close the game for this profile before editing its controls."); }
        }

        public string LogPath(string mode, string profile) { return Path.Combine(ProfileRoot(mode, profile), "game.log"); }

        public Session ReadSession(string mode)
        {
            var settings = new ProfileIni(launcherSettings);
            int port;
            return new Session
            {
                Address = settings.Get(mode, "Address", ""),
                Profile = settings.Get(mode, "Profile", "Forest02"),
                Port = int.TryParse(settings.Get(mode, "Port", "38729"), out port) ? port : 38729,
                Windowed = settings.Get(mode, "Windowed", "False") == "True"
            };
        }

        public void SaveSession(string mode, Session session)
        {
            if (!Session.ValidProfile(session.Profile)) return;
            var settings = new ProfileIni(launcherSettings);
            settings.Set(mode, "Address", session.Address);
            settings.Set(mode, "Profile", session.Profile);
            settings.Set(mode, "Port", session.Port.ToString(CultureInfo.InvariantCulture));
            settings.Set(mode, "Windowed", session.Windowed.ToString());
            settings.Save();
        }

        public void Install(bool update)
        {
            RequireGame();
            Run("Install.ps1", update ? "-Update" : "", null);
        }

        public int Connect(string mode, Session session)
        {
            RequireGame();
            session.Validate(mode);
            string output = Run("Start-Coop.ps1", "-Mode " + mode + " -Address " + session.Address + " -Profile " +
                session.Profile + " -Port " + session.Port.ToString(CultureInfo.InvariantCulture) +
                " -FromLauncher" + (session.Windowed ? " -Windowed" : ""), session.Key);
            var match = Regex.Match(output, @"(?m)^ORICOOP_PID=(\d+)\r?$");
            int pid;
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out pid))
                throw new InvalidOperationException("Ori did not report that it started. Check the game folder.");
            return pid;
        }

        private void RequireGame()
        {
            if (!InGameFolder) throw new InvalidOperationException("Place the complete OriCoop folder beside oriDE.exe in your Steam game folder.");
        }

        private string Run(string script, string arguments, string secret)
        {
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + Path.Combine(Root, script) + "\" " + arguments,
                WorkingDirectory = game,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (secret != null) start.EnvironmentVariables["ORICOOP_LAUNCHER_KEY"] = secret;
            using (var process = Process.Start(start))
            {
                start.EnvironmentVariables.Remove("ORICOOP_LAUNCHER_KEY");
                var errors = new StringBuilder();
                process.ErrorDataReceived += (sender, e) => { if (e.Data != null) errors.AppendLine(e.Data); };
                process.BeginErrorReadLine();
                // A game can inherit the console output pipe. Read until the script's sentinel arrives.
                string line;
                var output = new StringBuilder();
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    output.AppendLine(line);
                    if (line.StartsWith("ORICOOP_PID=", StringComparison.Ordinal)) break;
                }
                if (!process.WaitForExit(15000)) throw new InvalidOperationException("The launcher command did not finish. Check the game window.");
                if (process.ExitCode != 0)
                {
                    string message = errors.ToString().Trim();
                    int end = message.IndexOfAny(new[] { '\r', '\n' });
                    if (end > 0) message = message.Substring(0, end);
                    throw new InvalidOperationException(message.Length > 0 ? message : "The launch command failed.");
                }
                return output.ToString();
            }
        }
    }

    internal sealed class ProfileIni
    {
        private readonly string path;
        private readonly List<string> lines;

        public ProfileIni(string path)
        {
            this.path = path;
            lines = new List<string>(File.Exists(path) ? File.ReadAllLines(path) : new string[0]);
        }

        private int Section(string section) { return lines.FindIndex(line => line.Trim() == "[" + section + "]"); }

        private int End(int section)
        {
            int next = lines.FindIndex(section + 1, line => line.TrimStart().StartsWith("[", StringComparison.Ordinal));
            return next < 0 ? lines.Count : next;
        }

        private int Entry(int section, string key)
        {
            for (int index = section + 1, end = End(section); index < end; index++)
            {
                int equals = lines[index].IndexOf('=');
                if (equals > 0 && lines[index].Substring(0, equals).Trim() == key) return index;
            }
            return -1;
        }

        public string Get(string section, string key, string fallback)
        {
            int start = Section(section);
            int entry = start < 0 ? -1 : Entry(start, key);
            return entry < 0 ? fallback : lines[entry].Substring(lines[entry].IndexOf('=') + 1).Trim();
        }

        public void Set(string section, string key, string value)
        {
            int start = Section(section);
            if (start < 0)
            {
                if (lines.Count != 0) lines.Add("");
                start = lines.Count;
                lines.Add("[" + section + "]");
            }
            int entry = Entry(start, key);
            if (entry < 0) lines.Insert(End(start), key + " = " + value);
            else lines[entry] = key + " = " + value;
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temp, lines.ToArray(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
