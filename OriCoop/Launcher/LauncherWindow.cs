using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace OriCoop.Launcher
{
    internal sealed class LauncherWindow
    {
        private sealed class LiveSession
        {
            public readonly int Pid;
            public readonly string Log;
            public readonly DateTime Started;
            public LiveSession(int pid, string log, DateTime started) { Pid = pid; Log = log; Started = started; }
        }

        private sealed class BindingCell
        {
            public readonly CoopControl Action;
            public readonly bool Controller;
            public readonly Button Button = new Button { Margin = new Thickness(4, 3, 0, 3) };
            public BindingCell(CoopControl action, bool controller) { Action = action; Controller = controller; }
            public string Section { get { return Controller ? "Controller" : "Keyboard"; } }
            public string Fallback { get { return Controller ? "None" : Action.DefaultKey; } }
        }

        private readonly LauncherBackend backend;
        private readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        private readonly Dictionary<string, LiveSession> running = new Dictionary<string, LiveSession>();
        private readonly List<BindingCell> cells = new List<BindingCell>();
        private readonly DispatcherTimer ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        private readonly Window window;
        private string mode = "Host";
        private bool busy;
        private string installAction;
        private bool installReady;
        private int ticks;
        private BindingCell capture;
        private ushort padBefore;

        [STAThread]
        private static void Main()
        {
            try
            {
                var app = new Application();
                app.Run(new LauncherWindow().window);
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "Ori Co-op", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        internal LauncherWindow(LauncherBackend launchBackend = null)
        {
            backend = launchBackend ?? new LauncherBackend();
            var assembly = Assembly.GetExecutingAssembly();
            using (Stream source = assembly.GetManifestResourceStream("Launcher.xaml")) window = (Window)XamlReader.Load(source);
            using (Stream source = assembly.GetManifestResourceStream("OriCoop.ico"))
            {
                if (source != null) window.Icon = new IconBitmapDecoder(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            }
            window.SourceInitialized += (sender, e) => UseDarkTitleBar(window);
            using (Stream source = assembly.GetManifestResourceStream("Forest.png"))
            {
                var artwork = new BitmapImage();
                artwork.BeginInit();
                artwork.CacheOption = BitmapCacheOption.OnLoad;
                artwork.StreamSource = source;
                artwork.EndInit();
                artwork.Freeze();
                Get<Rectangle>("Artwork").Fill = new ImageBrush(artwork) { Stretch = Stretch.UniformToFill };
            }
            sessions.Add("Host", backend.ReadSession("Host"));
            sessions.Add("Join", backend.ReadSession("Join"));
            sessions["Host"].Key = Session.NewKey();
            LoadForm();
            BuildBindings();
            Get<RadioButton>("HostTab").Checked += (sender, e) => SwitchRole("Host");
            Get<RadioButton>("JoinTab").Checked += (sender, e) => SwitchRole("Join");
            Get<RadioButton>("PlayTab").Checked += (sender, e) => SwitchPage(false);
            Get<RadioButton>("ControlsTab").Checked += (sender, e) => SwitchPage(true);
            Get<ToggleButton>("Options").Checked += (sender, e) => Get<StackPanel>("SettingsPane").Visibility = Visibility.Visible;
            Get<ToggleButton>("Options").Unchecked += (sender, e) => Get<StackPanel>("SettingsPane").Visibility = Visibility.Collapsed;
            Get<Button>("CopyKey").Click += CopyKey;
            Get<Button>("NewKey").Click += (sender, e) =>
            {
                Get<PasswordBox>("SessionKey").Password = Session.NewKey();
                Status("New key ready to copy. Share it before connecting.");
            };
            Get<Button>("Connect").Click += Connect;
            Get<Button>("Install").Click += Install;
            Get<Button>("VpnHelp").Click += (sender, e) =>
            {
                try { Process.Start(new ProcessStartInfo("https://www.radmin-vpn.com/help/") { UseShellExecute = true }); }
                catch (Exception error) { Status(error.Message, true); }
            };
            window.PreviewKeyDown += CaptureKey;
            window.Deactivated += (sender, e) => EndCapture("Key capture canceled.");
            window.Closed += (sender, e) => ticker.Stop();
            ticker.Tick += Tick;
            ticker.Start();
            RefreshInstall();
        }

        internal Window View { get { return window; } }
        private T Get<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private static void UseDarkTitleBar(Window window)
        {
            if (SystemParameters.HighContrast) return;
            IntPtr handle = new WindowInteropHelper(window).Handle;
            int enabled = 1;
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
        }

        private Session ReadForm()
        {
            var session = sessions[mode];
            session.Address = Get<TextBox>("Address").Text.Trim();
            session.Profile = Get<TextBox>("Profile").Text.Trim();
            session.Key = Get<PasswordBox>("SessionKey").Password;
            session.Windowed = Get<CheckBox>("Windowed").IsChecked == true;
            int.TryParse(Get<TextBox>("Port").Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out session.Port);
            return session;
        }

        private void LoadForm()
        {
            var session = sessions[mode];
            bool host = mode == "Host";
            Get<TextBox>("Address").Text = session.Address;
            Get<TextBox>("Profile").Text = session.Profile;
            Get<TextBox>("Port").Text = session.Port.ToString(CultureInfo.InvariantCulture);
            Get<PasswordBox>("SessionKey").Password = session.Key;
            Get<CheckBox>("Windowed").IsChecked = session.Windowed;
            Get<TextBlock>("RoleTitle").Text = host ? "Host a world" : "Join a world";
            Get<TextBlock>("RoleHelp").Text = host ? "Launch Ori and wait for your teammate." : "Enter the host's details to join their game.";
            Get<Label>("AddressLabel").Content = host ? "Your Radmin VPN _IP" : "Host's Radmin VPN _IP";
            Get<TextBlock>("KeyHelp").Text = host ? "Share the key and the address with your teammate." : "Paste the session key your host shared.";
            Get<Button>("CopyKey").Visibility = host ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("NewKey").Visibility = host ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SwitchRole(string next)
        {
            if (mode == next) return;
            ReadForm();
            mode = next;
            LoadForm();
            if (installReady) Status("");
            RefreshSession();
        }

        private void SwitchPage(bool controls)
        {
            if (controls)
            {
                ReadForm();
                PopulateBindings();
            }
            else EndCapture("");
            Get<ScrollViewer>("ContentScroll").ScrollToTop();
            Get<StackPanel>("ControlsPane").Visibility = controls ? Visibility.Visible : Visibility.Collapsed;
            Get<StackPanel>("PlayPane").Visibility = controls ? Visibility.Collapsed : Visibility.Visible;
            Get<StackPanel>("PlayCommands").Visibility = controls ? Visibility.Collapsed : Visibility.Visible;
            Get<Button>("Connect").IsDefault = !controls;
        }

        private void Status(string message, bool error = false)
        {
            var view = Get<TextBlock>("PlayStatus");
            if (view.Text != message)
            {
                view.Text = message;
                var peer = UIElementAutomationPeer.FromElement(view);
                if (peer != null) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            view.Foreground = error ? new SolidColorBrush(Color.FromRgb(255, 191, 164)) : (Brush)window.FindResource("Muted");
        }

        private void CopyKey(object sender, RoutedEventArgs e)
        {
            string key = Get<PasswordBox>("SessionKey").Password;
            if (key.Length < 16) { Status("Enter or generate a session key first.", true); return; }
            try { Clipboard.SetText(key); Status("Session key copied."); }
            catch (System.Runtime.InteropServices.ExternalException) { Status("Couldn't open the clipboard. Try again.", true); }
        }

        private void RefreshInstall()
        {
            var button = Get<Button>("Install");
            installReady = false;
            button.Visibility = Visibility.Collapsed;
            try
            {
                if (!backend.InGameFolder) throw new InvalidOperationException("Move the complete OriCoop folder beside oriDE.exe and reopen this app.");
                installAction = backend.InstallAction();
                installReady = installAction == null;
                button.Visibility = installAction == null ? Visibility.Collapsed : Visibility.Visible;
                button.Content = installAction;
                if (installAction != null) Status("Install the matching co-op build before connecting.");
            }
            catch (Exception error)
            {
                Status(error.Message, true);
                button.Visibility = Visibility.Collapsed;
            }
            RefreshSession();
        }

        private async void Install(object sender, RoutedEventArgs e)
        {
            bool update = installAction == "Update co-op support";
            BeginOperation(update ? "Updating co-op support…" : "Installing co-op support…");
            try
            {
                await Task.Run(() => backend.Install(update));
                Status("Co-op support is ready.");
            }
            catch (Exception error) { Status(error.Message, true); }
            finally { EndOperation(); RefreshInstall(); }
        }

        private async void Connect(object sender, RoutedEventArgs e)
        {
            string role = mode;
            var session = ReadForm();
            try { session.Validate(role); }
            catch (Exception error) { Status(error.Message, true); return; }
            BeginOperation("Launching Ori…");
            var began = DateTime.UtcNow;
            try
            {
                int pid = await Task.Run(() =>
                {
                    backend.SaveSession(role, session);
                    return backend.Connect(role, session);
                });
                running[role] = new LiveSession(pid, backend.LogPath(role, session.Profile), began);
                Status("Game launched. Select Slot 1 in Ori.");
            }
            catch (Exception error) { Status(error.Message, true); }
            finally { EndOperation(); }
        }

        private void BeginOperation(string message)
        {
            busy = true;
            Get<RadioButton>("HostTab").IsEnabled = false;
            Get<RadioButton>("JoinTab").IsEnabled = false;
            Get<RadioButton>("ControlsTab").IsEnabled = false;
            Get<Button>("Install").IsEnabled = false;
            Get<Button>("Connect").IsEnabled = false;
            Status(message);
        }

        private void EndOperation()
        {
            busy = false;
            Get<RadioButton>("HostTab").IsEnabled = true;
            Get<RadioButton>("JoinTab").IsEnabled = true;
            Get<RadioButton>("ControlsTab").IsEnabled = true;
            Get<Button>("Install").IsEnabled = true;
            RefreshSession();
        }

        private void RefreshSession()
        {
            if (busy) return;
            LiveSession live;
            if (!running.TryGetValue(mode, out live))
            {
                Get<Button>("Connect").IsEnabled = installReady;
                return;
            }
            bool alive;
            try { using (var process = Process.GetProcessById(live.Pid)) alive = !process.HasExited && process.ProcessName == "oriDE"; }
            catch (ArgumentException) { alive = false; }
            catch (InvalidOperationException) { alive = false; }
            Get<Button>("Connect").IsEnabled = !alive && installReady;
            string current = ReadStatus(live, mode);
            if (alive) Status(current);
            else
            {
                running.Remove(mode);
                Status(current.StartsWith("Game startup failed", StringComparison.Ordinal) ? current : "Game closed.");
            }
        }

        private static string ReadStatus(LiveSession live, string mode)
        {
            string waiting = mode == "Host" ? "Waiting for your teammate to join." : "Connecting to the host…";
            try
            {
                if (!File.Exists(live.Log) || File.GetLastWriteTimeUtc(live.Log) < live.Started.AddSeconds(-1))
                    return "Starting Ori. Select Slot 1 when it opens.";
                using (var file = new FileStream(live.Log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    file.Seek(Math.Max(0, file.Length - 16384), SeekOrigin.Begin);
                    string[] lines;
                    using (var reader = new StreamReader(file)) lines = reader.ReadToEnd().Split('\n');
                    for (int index = lines.Length - 1; index >= 0; index--)
                    {
                        int marker = lines[index].IndexOf(":Ori DE LAN Co-op]", StringComparison.Ordinal);
                        if (marker < 0) continue;
                        string text = lines[index].Substring(marker + ":Ori DE LAN Co-op]".Length).Trim();
                        if (text == "Connected") return "Connected. Choose Slot 1 on both PCs.";
                        if (text == "Waiting for teammate" || text.StartsWith("Connecting", StringComparison.Ordinal))
                            return waiting;
                        if (text == "Teammate authentication failed" || text == "Host authentication failed")
                            return "Authentication failed. Check the shared key on both PCs.";
                        if (text == "Incompatible co-op protocol") return "Both PCs need the same version of Ori Co-op.";
                        if (text == "This profile belongs to another world") return "This profile belongs to a different world. Use a new join profile.";
                        if (text == "Connection interrupted") return "Connection interrupted. Reconnecting…";
                        if (lines[index].StartsWith("[Error", StringComparison.Ordinal) && !text.StartsWith("Shared world", StringComparison.Ordinal))
                            return "Game startup failed. Check the profile's game.log.";
                    }
                }
            }
            catch (IOException) { }
            return waiting;
        }

        private void BuildBindings()
        {
            var list = Get<StackPanel>("BindingRows");
            foreach (CoopControl action in CoopControl.All)
            {
                var row = new Grid { MinHeight = 40 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
                row.Children.Add(new TextBlock { Text = action.Label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                for (int column = 1; column <= 2; column++)
                {
                    var cell = new BindingCell(action, column == 2);
                    cells.Add(cell);
                    cell.Button.Style = (Style)window.FindResource("ButtonBase");
                    AutomationProperties.SetName(cell.Button, action.Label + " " + cell.Section + " binding");
                    cell.Button.Click += (sender, e) => StartCapture(cell);
                    Grid.SetColumn(cell.Button, column);
                    row.Children.Add(cell.Button);
                }
                list.Children.Add(new Border
                {
                    BorderBrush = (Brush)window.FindResource("Edge"), BorderThickness = new Thickness(0, 0, 0, 1), Child = row
                });
            }
        }

        private void PopulateBindings()
        {
            var profile = sessions[mode].Profile;
            bool valid = backend.InGameFolder && Session.ValidProfile(profile);
            Get<TextBlock>("ControlProfile").Text = (mode == "Host" ? "Host profile  ·  " : "Join profile  ·  ") + profile;
            Get<TextBlock>("BindingStatus").Text = valid ? "Changes take effect the next time this profile launches." : "Choose a valid world profile in Play.";
            var settings = valid ? backend.Controls(mode, profile) : null;
            foreach (BindingCell cell in cells)
            {
                cell.Button.IsEnabled = valid;
                string value = settings == null ? cell.Fallback : settings.Get(cell.Section, cell.Action.Id, cell.Fallback);
                SetButtonValue(cell, value);
            }
        }

        private static void SetButtonValue(BindingCell cell, string value)
        {
            string text = CoopPad.Display(value);
            if (!cell.Controller && (text.StartsWith("Alpha", StringComparison.Ordinal))) text = text.Substring(5);
            cell.Button.Content = text;
            cell.Button.Tag = null;
            AutomationProperties.SetHelpText(cell.Button, "Current binding: " + text);
        }

        private void StartCapture(BindingCell cell)
        {
            if (busy) return;
            EndCapture("");
            capture = cell;
            if (cell.Controller) padBefore = CoopPad.Read();
            cell.Button.Tag = "Capturing";
            cell.Button.Content = cell.Controller ? "Press button" : "Press key";
            Get<TextBlock>("BindingStatus").Text = "Esc cancels. Backspace clears this binding.";
        }

        private void EndCapture(string message)
        {
            if (capture == null) return;
            capture = null;
            PopulateBindings();
            Get<TextBlock>("BindingStatus").Text = message;
        }

        private void CaptureKey(object sender, KeyEventArgs e)
        {
            if (capture == null) return;
            e.Handled = true;
            if (e.IsRepeat) return;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape) { EndCapture("Key capture canceled."); return; }
            if (key == Key.Back) { ApplyBinding("None"); return; }
            if (capture.Controller) return;
            string converted = UnityKey(key);
            if (converted != null) ApplyBinding(converted);
            else Get<TextBlock>("BindingStatus").Text = "That key isn't available to Ori. Try another.";
        }

        private void ApplyBinding(string value)
        {
            var cell = capture;
            string profile = sessions[mode].Profile;
            try
            {
                using (backend.LockProfile(mode, profile))
                {
                    var settings = backend.Controls(mode, profile);
                    foreach (CoopControl action in CoopControl.All)
                        if (value != "None" && action.Id != cell.Action.Id &&
                            settings.Get(cell.Section, action.Id, cell.Controller ? "None" : action.DefaultKey) == value)
                            throw new InvalidOperationException("Already assigned to " + action.Label + ". Choose another binding.");
                    settings.Set(cell.Section, cell.Action.Id, value);
                    settings.Save();
                }
                EndCapture("Saved for " + profile + ".");
                cell.Button.Focus();
            }
            catch (Exception error) { EndCapture(error.Message); }
        }

        private void Tick(object sender, EventArgs e)
        {
            if (capture != null && capture.Controller)
            {
                ushort pad = CoopPad.Read();
                string value = CoopPad.FirstBinding((ushort)(pad & ~padBefore));
                padBefore = pad;
                if (value != null) ApplyBinding(value);
            }
            if (++ticks == 17) { ticks = 0; RefreshSession(); }
        }

        internal static string UnityKey(Key key)
        {
            if (key >= Key.A && key <= Key.Z || key >= Key.F1 && key <= Key.F15) return key.ToString();
            if (key >= Key.D0 && key <= Key.D9) return "Alpha" + (key - Key.D0);
            if (key >= Key.NumPad0 && key <= Key.NumPad9) return "Keypad" + (key - Key.NumPad0);
            switch (key)
            {
                case Key.Return: return "Return";
                case Key.Left: return "LeftArrow";
                case Key.Right: return "RightArrow";
                case Key.Up: return "UpArrow";
                case Key.Down: return "DownArrow";
                case Key.LeftCtrl: return "LeftControl";
                case Key.RightCtrl: return "RightControl";
                case Key.Prior: return "PageUp";
                case Key.Next: return "PageDown";
                case Key.Capital: return "CapsLock";
                case Key.OemMinus: return "Minus";
                case Key.OemPlus: return "Equals";
                case Key.OemComma: return "Comma";
                case Key.OemPeriod: return "Period";
                case Key.Oem1: return "Semicolon";
                case Key.Oem2: return "Slash";
                case Key.Oem3: return "BackQuote";
                case Key.Oem4: return "LeftBracket";
                case Key.Oem5: return "Backslash";
                case Key.Oem6: return "RightBracket";
                case Key.Oem7: return "Quote";
                case Key.Multiply: return "KeypadMultiply";
                case Key.Add: return "KeypadPlus";
                case Key.Subtract: return "KeypadMinus";
                case Key.Decimal: return "KeypadPeriod";
                case Key.Divide: return "KeypadDivide";
                case Key.Space: case Key.Tab: case Key.Insert: case Key.Delete: case Key.Home: case Key.End:
                case Key.LeftShift: case Key.RightShift: case Key.LeftAlt: case Key.RightAlt: case Key.Pause: return key.ToString();
                default: return null;
            }
        }
    }
}
