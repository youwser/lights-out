// Lights Out - schedule a Windows shutdown.
// One file, no dependencies. Build it with build.cmd (uses the C# compiler that ships with Windows).
//
//   Program           starts the main window, the one-minute warning (--countdown) or the Claude connection (--mcp)
//   Schedule/Tasks    saves, reads and removes the schedule in Windows Task Scheduler
//   TimeText          formats times
//   Wheel             the scrolling number picker
//   Dial              the clock face shown while a shutdown is scheduled
//   MainUi            the main window
//   WarningUi         the one-minute warning
//   ClaudeServer      lets Claude schedule a shutdown when it has finished a job (Model Context Protocol)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Xml.Linq;

[assembly: AssemblyTitle("Lights Out")]
[assembly: AssemblyProduct("Lights Out")]
[assembly: AssemblyDescription("Schedule a Windows shutdown")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyVersion("1.2.0.0")]

namespace LightsOut
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Contains("--mcp")) { ClaudeServer.Run(); return; }

            var app = new Application();
            app.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e)
            {
                MessageBox.Show(e.Exception.Message, "Lights Out", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };

            if (args.Contains("--countdown"))
            {
                Schedule due = Schedule.FromArguments(string.Join(" ", args));
                if (due == null || due.IsStale(DateTime.Now)) return;
                app.Run(new WarningUi(due).Window);
                return;
            }

            bool first;
            using (var mutex = new Mutex(true, "LightsOut.MainWindow", out first))
            {
                if (!first)
                {
                    Native.Broadcast(Native.ShowMain);
                    return;
                }
                app.Run(new MainUi().Window);
            }
        }
    }

    // ---------------------------------------------------------------- schedule

    class Schedule
    {
        public const int WarningSeconds = 60;

        public DateTime At;      // for a daily schedule only the time of day matters
        public bool Daily;
        public bool Force;       // close apps even if they have unsaved work
        public bool Postponed;   // a one-time shutdown that sits next to a daily one, which stays in place
        public bool ByClaude;    // Claude finished and asked for this
        public bool WaitForClaude;   // this is only the latest time; Claude may bring it forward

        public string TaskName { get { return Postponed ? "Lights Out (postponed)" : "Lights Out"; } }

        public DateTime Next(DateTime now)
        {
            if (!Daily) return At;
            DateTime next = now.Date + At.TimeOfDay;
            // the warning opens a minute early, so by then today's run is already under way
            return next.AddSeconds(-WarningSeconds) > now ? next : next.AddDays(1);
        }

        // True when the warning starts far from its planned time, e.g. the PC was asleep.
        public bool IsStale(DateTime now)
        {
            if (!Daily) return now > At.AddMinutes(2);
            double off = Math.Abs((now.TimeOfDay - At.TimeOfDay).TotalMinutes);
            return Math.Min(off, 1440 - off) > 5;
        }

        public string ToArguments()
        {
            return "--countdown --at " + At.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
                + (Daily ? " --daily" : "") + (Force ? " --force" : "") + (Postponed ? " --postponed" : "") + (ByClaude ? " --claude" : "")
                + (WaitForClaude ? " --wait" : "");
        }

        public static Schedule FromArguments(string text)
        {
            Match m = Regex.Match(text ?? "", @"--at (\S+)");
            DateTime at;
            if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-ddTHH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out at)) return null;
            return new Schedule
            {
                At = at, Daily = text.Contains("--daily"), Force = text.Contains("--force"), Postponed = text.Contains("--postponed"),
                ByClaude = text.Contains("--claude"), WaitForClaude = text.Contains("--wait")
            };
        }
    }

    static class Tasks
    {
        public static Schedule Load()
        {
            return Read(new Schedule { Postponed = true }.TaskName) ?? Read(new Schedule().TaskName);
        }

        static Schedule Read(string name)
        {
            string output;
            if (Run("schtasks.exe", "/Query /XML /TN \"" + name + "\"", out output) != 0) return null;
            int start = output.IndexOf("<Task", StringComparison.Ordinal);
            if (start < 0) return null;
            try
            {
                XElement args = XElement.Parse(output.Substring(start).Trim()).Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "Arguments");
                Schedule s = args == null ? null : Schedule.FromArguments(args.Value);
                if (s == null) return null;
                if (!s.Daily && s.At < DateTime.Now)
                {
                    if (s.IsStale(DateTime.Now)) Delete(s);
                    return null;
                }
                return s;
            }
            catch (System.Xml.XmlException) { return null; }
        }

        public static void Save(Schedule s)
        {
            string file = Path.Combine(HomeFolder(), "task-" + Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllText(file, ToXml(s, InstallCopy()), Encoding.Unicode);
            try
            {
                string output;
                if (Run("schtasks.exe", "/Create /F /TN \"" + s.TaskName + "\" /XML \"" + file + "\"", out output) != 0)
                    throw new InvalidOperationException("Windows Task Scheduler refused the schedule. " + output.Trim());
            }
            finally { File.Delete(file); }
        }

        public static void Delete(Schedule s)
        {
            string output;
            if (Run("schtasks.exe", "/Delete /F /TN \"" + s.TaskName + "\"", out output) != 0
                && Run("schtasks.exe", "/Query /TN \"" + s.TaskName + "\"", out output) == 0)
                throw new InvalidOperationException("Windows Task Scheduler could not remove the schedule.");
        }

        public static void ShutDownNow(bool force)
        {
            string output;
            if (Run("shutdown.exe", "/s /t 0" + (force ? " /f" : ""), out output) != 0)
                throw new InvalidOperationException("Windows refused to shut down. " + output.Trim());
        }

        // Not in AppData: when Claude starts this program, Windows may give it a private
        // version of AppData that Task Scheduler cannot see.
        static string HomeFolder()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lightsout");
            Directory.CreateDirectory(dir);
            return dir;
        }

        // The task needs a copy that stays put even if the downloaded .exe is moved or deleted.
        static string InstallCopy()
        {
            string self = Assembly.GetExecutingAssembly().Location;
            string copy = Path.Combine(HomeFolder(), "LightsOut.exe");
            if (string.Equals(self, copy, StringComparison.OrdinalIgnoreCase)) return copy;
            try { File.Copy(self, copy, true); }
            catch (IOException) { if (!File.Exists(copy)) throw; }   // in use by a running warning
            return copy;
        }

        static string ToXml(Schedule s, string exe)
        {
            DateTime now = DateTime.Now;
            DateTime start = s.Next(now).AddSeconds(-Schedule.WarningSeconds);
            if (!s.Daily && start < now.AddSeconds(3)) start = now.AddSeconds(3);
            Func<DateTime, string> iso = d => d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

            string trigger = s.Daily
                ? "<CalendarTrigger><StartBoundary>" + iso(start) + "</StartBoundary><Enabled>true</Enabled>"
                    + "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger>"
                : "<TimeTrigger><StartBoundary>" + iso(start) + "</StartBoundary><EndBoundary>"
                    + iso(s.At.AddMinutes(10)) + "</EndBoundary><Enabled>true</Enabled></TimeTrigger>";

            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n"
                + "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
                + "<RegistrationInfo><Description>Shuts down this PC. Created by Lights Out.</Description></RegistrationInfo>"
                + "<Triggers>" + trigger + "</Triggers>"
                + "<Principals><Principal id=\"Author\"><UserId>" + WindowsIdentity.GetCurrent().User.Value + "</UserId>"
                + "<LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>"
                + "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>"
                + "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"
                + "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>"
                + "<StartWhenAvailable>false</StartWhenAvailable>"     // never shut down late, after waking up
                + "<Enabled>true</Enabled><WakeToRun>false</WakeToRun>"
                + "<ExecutionTimeLimit>PT1H</ExecutionTimeLimit>"
                + (s.Daily ? "" : "<DeleteExpiredTaskAfter>PT1H</DeleteExpiredTaskAfter>")
                + "</Settings>"
                + "<Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(exe) + "</Command>"
                + "<Arguments>" + s.ToArguments() + "</Arguments></Exec></Actions></Task>";
        }

        static int Run(string exe, string arguments, out string output)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (Process p = Process.Start(info))
            {
                Task<string> error = p.StandardError.ReadToEndAsync();
                output = p.StandardOutput.ReadToEnd() + error.Result;
                p.WaitForExit();
                return p.ExitCode;
            }
        }
    }

    // ---------------------------------------------------------------- time text

    static class TimeText
    {
        public static readonly bool Is24Hour = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("H");

        public static string Clock(DateTime t)
        {
            return t.ToString(Is24Hour ? "HH:mm" : "h:mm tt", CultureInfo.InvariantCulture);
        }

        public static string Duration(TimeSpan span)
        {
            int total = Math.Max(1, (int)Math.Round(span.TotalMinutes));
            int h = total / 60, m = total % 60;
            string hours = h == 1 ? "1 hour" : h + " hours";
            return h == 0 ? m + " min" : m == 0 ? hours : hours + " " + m + " min";
        }

        public static string Countdown(TimeSpan span)
        {
            int s = Math.Max(0, (int)Math.Ceiling(span.TotalSeconds));
            return s >= 3600
                ? string.Format("{0}:{1:00}:{2:00}", s / 3600, s / 60 % 60, s % 60)
                : string.Format("{0}:{1:00}", s / 60, s % 60);
        }

        public static DateTime NextAt(DateTime now, int hour, int minute)
        {
            DateTime t = now.Date.AddHours(hour).AddMinutes(minute);
            return t > now ? t : t.AddDays(1);
        }
    }

    // ---------------------------------------------------------------- look

    static class Look
    {
        public static readonly Color Dusk = Hex("#262A52");
        public static readonly Color Raised = Hex("#363B6B");
        public static readonly Color Moon = Hex("#F1F0FA");
        public static readonly Color Haze = Hex("#B3B7DC");
        public static readonly Color Lamp = Hex("#FFC56E");
        public static readonly Color LampLow = Hex("#A97F63");

        public static Color Hex(string s) { return (Color)ColorConverter.ConvertFromString(s); }

        public static Color Mix(Color a, Color b, double t)
        {
            return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }

        public static Brush Brush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public static Pen Pen(Color c, double width)
        {
            var p = new Pen(Brush(c), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            p.Freeze();
            return p;
        }

        public static T Load<T>(string body)
        {
            const string ns = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" "
                + "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";
            return (T)XamlReader.Parse(body.Replace("@NS", ns));
        }

        public static void Fade(UIElement e, bool show)
        {
            e.IsHitTestVisible = show;
            e.IsEnabled = show;
            if (show) e.Visibility = Visibility.Visible;
            var a = new DoubleAnimation(show ? 1 : 0, Speed(220));
            if (!show) a.Completed += delegate { if (!e.IsEnabled) e.Visibility = Visibility.Hidden; };
            e.BeginAnimation(UIElement.OpacityProperty, a);
        }

        // Follows the Windows "Animation effects" setting.
        public static Duration Speed(int ms)
        {
            return TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? ms : 0);
        }

        public const string Styles = @"
<ResourceDictionary @NS>
  <Style x:Key='Focus'>
    <Setter Property='Control.Template'><Setter.Value><ControlTemplate>
      <Border Margin='-4' CornerRadius='14' BorderThickness='2' BorderBrush='#F1F0FA'/>
    </ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style TargetType='Button'>
    <Setter Property='Foreground' Value='#F1F0FA'/>
    <Setter Property='Background' Value='#363B6B'/>
    <Setter Property='FontSize' Value='14'/>
    <Setter Property='Padding' Value='0,9,0,10'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{StaticResource Focus}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
      <Border x:Name='B' Background='{TemplateBinding Background}' CornerRadius='10' Padding='{TemplateBinding Padding}' RenderTransformOrigin='.5,.5'>
        <Border.RenderTransform><ScaleTransform x:Name='S'/></Border.RenderTransform>
        <Grid>
          <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
        </Grid>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Opacity' Value='.86'/></Trigger>
        <Trigger Property='IsEnabled' Value='False'><Setter TargetName='B' Property='Opacity' Value='.4'/></Trigger>
        <Trigger Property='IsPressed' Value='True'>
          <Trigger.EnterActions><BeginStoryboard><Storyboard>
            <DoubleAnimation Storyboard.TargetName='S' Storyboard.TargetProperty='ScaleX' To='.97' Duration='0:0:0.07'/>
            <DoubleAnimation Storyboard.TargetName='S' Storyboard.TargetProperty='ScaleY' To='.97' Duration='0:0:0.07'/>
          </Storyboard></BeginStoryboard></Trigger.EnterActions>
          <Trigger.ExitActions><BeginStoryboard><Storyboard>
            <DoubleAnimation Storyboard.TargetName='S' Storyboard.TargetProperty='ScaleX' To='1' Duration='0:0:0.12'/>
            <DoubleAnimation Storyboard.TargetName='S' Storyboard.TargetProperty='ScaleY' To='1' Duration='0:0:0.12'/>
          </Storyboard></BeginStoryboard></Trigger.ExitActions>
        </Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style x:Key='Primary' TargetType='Button' BasedOn='{StaticResource {x:Type Button}}'>
    <Setter Property='Background' Value='#FFC56E'/>
    <Setter Property='Foreground' Value='#262A52'/>
    <Setter Property='FontWeight' Value='SemiBold'/>
    <Setter Property='FontSize' Value='16'/>
    <Setter Property='Padding' Value='0,13,0,14'/>
  </Style>

  <Style TargetType='RadioButton'>
    <Setter Property='Foreground' Value='#F1F0FA'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{StaticResource Focus}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RadioButton'>
      <Border Background='Transparent' Padding='0,8,0,9'>
        <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsChecked' Value='True'><Setter Property='Foreground' Value='#262A52'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style TargetType='CheckBox'>
    <Setter Property='Foreground' Value='#F1F0FA'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{StaticResource Focus}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='CheckBox'>
      <Grid Background='Transparent'>
        <Grid.ColumnDefinitions><ColumnDefinition/><ColumnDefinition Width='Auto'/></Grid.ColumnDefinitions>
        <ContentPresenter VerticalAlignment='Center' Margin='0,0,16,0'/>
        <Border Grid.Column='1' Width='42' Height='24' CornerRadius='12' Background='#4A5088' VerticalAlignment='Center'>
          <Grid>
            <Border x:Name='On' CornerRadius='12' Background='#FFC56E' Opacity='0'/>
            <Ellipse x:Name='K' Width='18' Height='18' Fill='#F1F0FA' HorizontalAlignment='Left' Margin='3,0,0,0'>
              <Ellipse.RenderTransform><TranslateTransform x:Name='T'/></Ellipse.RenderTransform>
            </Ellipse>
          </Grid>
        </Border>
      </Grid>
      <ControlTemplate.Triggers>
        <Trigger Property='IsChecked' Value='True'>
          <Setter TargetName='K' Property='Fill' Value='#262A52'/>
          <Trigger.EnterActions><BeginStoryboard><Storyboard>
            <DoubleAnimation Storyboard.TargetName='T' Storyboard.TargetProperty='X' To='18' Duration='0:0:0.14'/>
            <DoubleAnimation Storyboard.TargetName='On' Storyboard.TargetProperty='Opacity' To='1' Duration='0:0:0.14'/>
          </Storyboard></BeginStoryboard></Trigger.EnterActions>
          <Trigger.ExitActions><BeginStoryboard><Storyboard>
            <DoubleAnimation Storyboard.TargetName='T' Storyboard.TargetProperty='X' To='0' Duration='0:0:0.14'/>
            <DoubleAnimation Storyboard.TargetName='On' Storyboard.TargetProperty='Opacity' To='0' Duration='0:0:0.14'/>
          </Storyboard></BeginStoryboard></Trigger.ExitActions>
        </Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
</ResourceDictionary>";
    }

    // A column of values that scrolls and settles on one, like a drum.
    // Drag it, flick it, use the mouse wheel, click a value, press the arrow keys or type a number.
    class Wheel : FrameworkElement
    {
        public const double Row = 44, RowAngle = 23;
        static readonly double Radius = Row / Math.Sin(RowAngle * Math.PI / 180);
        static readonly Typeface Face = new Typeface(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        static readonly DependencyProperty OffsetProperty = DependencyProperty.Register("Offset", typeof(double),
            typeof(Wheel), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        double Offset { get { return (double)GetValue(OffsetProperty); } set { SetValue(OffsetProperty, value); } }

        public event Action Changed;

        readonly string label;
        readonly string[] items;
        readonly bool loops;
        int target;             // may run past the ends when the wheel loops
        bool dragging, moved, byKeyboard;
        double lastY, startY, speed;
        DateTime lastMove, lastDigit;
        string typed = "";

        public Wheel(string label, string[] items, bool loops, double width)
        {
            this.label = label; this.items = items; this.loops = loops;
            Width = width; Height = Row * 5;
            Focusable = true; FocusVisualStyle = null; ClipToBounds = true; Cursor = Cursors.Hand;
            GotKeyboardFocus += delegate
            {
                byKeyboard = InputManager.Current.MostRecentInputDevice is KeyboardDevice;
                InvalidateVisual();
            };
            LostKeyboardFocus += delegate { typed = ""; InvalidateVisual(); };
            Announce();
        }

        public int Index { get { return Wrap(target); } }

        public void Set(int index, bool animate)
        {
            // take the short way round
            int step = index - Index;
            if (loops && step > items.Length / 2) step -= items.Length;
            if (loops && step < -items.Length / 2) step += items.Length;
            Glide(target + step, animate ? 380 : 0);
        }

        int Wrap(int i) { return ((i % items.Length) + items.Length) % items.Length; }
        double Limit(double i) { return loops ? i : Math.Max(0, Math.Min(items.Length - 1, i)); }

        void Glide(double to, int ms)
        {
            int before = Index;
            target = (int)Math.Round(Limit(to));
            Duration time = Look.Speed(ms);
            if (time.TimeSpan == TimeSpan.Zero) { BeginAnimation(OffsetProperty, null); Offset = target; }
            else BeginAnimation(OffsetProperty, new DoubleAnimation(target, time)
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            if (Index != before) Tell();
        }

        void Tell() { Announce(); if (Changed != null) Changed(); }
        void Announce() { AutomationProperties.SetName(this, label + ", " + items[Index]); }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Focus();
            double at = Offset;
            BeginAnimation(OffsetProperty, null);
            Offset = at;
            startY = lastY = e.GetPosition(this).Y;
            lastMove = DateTime.UtcNow;
            speed = 0; moved = false;
            dragging = CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging) return;
            double y = e.GetPosition(this).Y;
            if (!moved && Math.Abs(y - startY) < 4) return;
            moved = true;
            DateTime now = DateTime.UtcNow;
            double rows = (lastY - y) / Row, seconds = Math.Max(0.004, (now - lastMove).TotalSeconds);
            speed = speed * 0.6 + rows / seconds * 0.4;
            lastY = y; lastMove = now;
            Offset = Limit(Offset + rows);
            int near = (int)Math.Round(Offset);
            if (near != target) { target = near; Tell(); }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (!dragging) return;
            dragging = false;
            ReleaseMouseCapture();
            if (!moved)
            {
                double reach = Math.Max(-1, Math.Min(1, (startY - Height / 2) / Radius));
                Glide(Math.Round(Offset) + Math.Round(Math.Asin(reach) * 180 / Math.PI / RowAngle), 260);
                return;
            }
            if ((DateTime.UtcNow - lastMove).TotalMilliseconds > 90) speed = 0;   // held still before letting go
            double carry = Math.Max(-20, Math.Min(20, speed * 0.28));
            Glide(Offset + carry, 260 + (int)Math.Min(640, Math.Abs(carry) * 60));
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            if (!dragging) return;
            dragging = false;
            Glide(Offset, 200);
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            Glide(target + (e.Delta > 0 ? -1 : 1), 200);
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int step = e.Key == Key.Down ? 1 : e.Key == Key.Up ? -1 : e.Key == Key.PageDown ? 5 : e.Key == Key.PageUp ? -5 : 0;
            if (step != 0) { Glide(target + step, 160); e.Handled = true; }
            if (e.Key == Key.Left || e.Key == Key.Right)
            {
                MoveFocus(new TraversalRequest(e.Key == Key.Left ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
                e.Handled = true;
            }
        }

        protected override void OnTextInput(TextCompositionEventArgs e)
        {
            string key = e.Text.ToUpperInvariant();
            if (key.Trim() == "") return;
            if ((DateTime.UtcNow - lastDigit).TotalSeconds > 1.2) typed = "";
            lastDigit = DateTime.UtcNow;
            int found = Find(typed + key);
            if (found < 0) { typed = ""; found = Find(key); }
            if (found < 0) return;
            typed += key;
            Set(found, true);
            e.Handled = true;
        }

        int Find(string text)
        {
            int number;
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number))
                return Array.FindIndex(items, i => { int n; return int.TryParse(i, out n) && n == number; });
            return Array.FindIndex(items, i => i.StartsWith(text, StringComparison.Ordinal));
        }

        protected override void OnRender(DrawingContext g)
        {
            g.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Width, Height));   // makes all of it clickable
            if (IsKeyboardFocused && byKeyboard)
                g.DrawRoundedRectangle(null, Look.Pen(Look.Moon, 2), new Rect(2, Height / 2 - Row / 2 + 2, Width - 4, Row - 4), 9, 9);

            int middle = (int)Math.Round(Offset);
            for (int i = middle - 3; i <= middle + 3; i++)
            {
                if (!loops && (i < 0 || i >= items.Length)) continue;
                double angle = (i - Offset) * RowAngle;
                if (Math.Abs(angle) > 80) continue;
                double away = Math.Min(1, Math.Abs(i - Offset));
                double rad = angle * Math.PI / 180, tilt = Math.Cos(rad);
#pragma warning disable 618
                var text = new FormattedText(items[Wrap(i)], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    Face, 30, Look.Brush(Look.Mix(Look.Moon, Look.Haze, away)));
#pragma warning restore 618
                double y = Height / 2 + Math.Sin(rad) * Radius;
                g.PushTransform(new ScaleTransform(1 - away * 0.14 * (1 + Math.Abs(angle) / 90), tilt, Width / 2, y));
                g.PushOpacity(away < 1 ? 1 - away * 0.45 : Math.Max(0, 0.55 * (tilt - 0.35) / 0.57));
                g.DrawText(text, new Point((Width - text.Width) / 2, y - text.Height / 2));
                g.Pop();
                g.Pop();
            }
        }
    }

    // A real 12-hour clock face. The lit arc runs from now to the shutdown time;
    // past 12 hours it goes round a second time.
    class Dial : FrameworkElement
    {
        public const double Size = 336;
        const double R = 146, Track = 24;
        static readonly Point C = new Point(Size / 2, Size / 2);

        public static readonly DependencyProperty MinutesProperty = DependencyProperty.Register("Minutes", typeof(double),
            typeof(Dial), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public double Minutes { get { return (double)GetValue(MinutesProperty); } set { SetValue(MinutesProperty, value); } }

        DateTime now = DateTime.Now;

        public Dial()
        {
            Width = Height = Size;
            IsHitTestVisible = false;
        }

        public void Show(DateTime current, double minutes, bool animate)
        {
            now = current;
            if (animate)
            {
                BeginAnimation(MinutesProperty, new DoubleAnimation(minutes, Look.Speed(420))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            else
            {
                BeginAnimation(MinutesProperty, null);
                Minutes = minutes;
            }
            InvalidateVisual();
        }

        double NowAngle { get { return now.TimeOfDay.TotalMinutes % 720 / 2; } }

        static Point At(double angle, double radius)
        {
            double a = (angle - 90) * Math.PI / 180;
            return new Point(C.X + Math.Cos(a) * radius, C.Y + Math.Sin(a) * radius);
        }

        protected override void OnRender(DrawingContext g)
        {
            g.DrawEllipse(null, Look.Pen(Look.Raised, Track), C, R, R);

            var font = new Typeface(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            for (int i = 0; i < 60; i++)
            {
                if (i % 5 != 0) { g.DrawLine(Look.Pen(Hex4A, 1.5), At(i * 6, 126), At(i * 6, 123)); continue; }
#pragma warning disable 618
                var number = new FormattedText((i == 0 ? 12 : i / 5).ToString(), CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, font, 13, Look.Brush(Look.Haze));
#pragma warning restore 618
                Point p = At(i * 6, 118);
                g.DrawText(number, new Point(p.X - number.Width / 2, p.Y - number.Height / 2));
            }

            double start = NowAngle, sweep = Math.Max(0, Minutes / 2);
            if (sweep >= 360)
            {
                g.DrawEllipse(null, Look.Pen(Look.LampLow, Track), C, R, R);
                sweep -= 360;
            }
            if (sweep > 0.05) DrawArc(g, start, sweep);

            // now
            g.DrawEllipse(Look.Brush(Look.Dusk), null, At(start, R), 4, 4);
        }

        static readonly Color Hex4A = Look.Hex("#5B619C");

        static void DrawArc(DrawingContext g, double start, double sweep)
        {
            var path = new StreamGeometry();
            using (StreamGeometryContext s = path.Open())
            {
                s.BeginFigure(At(start, R), false, false);
                s.ArcTo(At(start + sweep, R), new Size(R, R), 0, sweep > 180, SweepDirection.Clockwise, true, false);
            }
            g.DrawGeometry(null, Look.Pen(Look.Lamp, Track), path);
        }
    }

    // ---------------------------------------------------------------- main window

    class MainUi
    {
        const string Xaml = @"
<Window @NS Title='Lights Out' SizeToContent='WidthAndHeight' ResizeMode='CanMinimize' WindowStartupLocation='CenterScreen'
        Background='#262A52' Foreground='#F1F0FA' FontFamily='Segoe UI' FontSize='14' UseLayoutRounding='True'>
  <StackPanel Width='336' Margin='28,20,28,22'>
    <Grid Height='474'>

      <StackPanel x:Name='PickPanel'>
        <Border Background='#363B6B' CornerRadius='12' Padding='4'>
          <Grid>
            <Border x:Name='Thumb' Background='#FFC56E' CornerRadius='9' Width='109' HorizontalAlignment='Left'>
              <Border.RenderTransform><TranslateTransform x:Name='ThumbX'/></Border.RenderTransform>
            </Border>
            <UniformGrid Rows='1'>
              <RadioButton x:Name='ModeIn' GroupName='M' IsChecked='True'>Timer</RadioButton>
              <RadioButton x:Name='ModeAt' GroupName='M'>Exact time</RadioButton>
              <RadioButton x:Name='ModeClaude' GroupName='M'>After Claude</RadioButton>
            </UniformGrid>
          </Grid>
        </Border>

        <TextBlock x:Name='Lead' HorizontalAlignment='Center' FontSize='17' FontWeight='SemiBold' Margin='0,20,0,2'/>
        <Grid Height='220'>
          <Border Background='#363B6B' CornerRadius='12' Height='44' VerticalAlignment='Center'/>
          <StackPanel x:Name='InWheels' Orientation='Horizontal' HorizontalAlignment='Center'/>
          <StackPanel x:Name='AtWheels' Orientation='Horizontal' HorizontalAlignment='Center' Opacity='0' Visibility='Hidden'/>
        </Grid>
        <TextBlock x:Name='Summary' HorizontalAlignment='Center' Foreground='#FFC56E' FontSize='15' Margin='0,4,0,18'/>

        <Grid Height='44'>
          <UniformGrid x:Name='Presets' Rows='1' Margin='-4,0' VerticalAlignment='Center'>
            <Button Tag='30' Margin='4,0'>30 min</Button>
            <Button Tag='60' Margin='4,0'>1 hour</Button>
            <Button Tag='120' Margin='4,0'>2 hours</Button>
            <Button Tag='300' Margin='4,0'>5 hours</Button>
          </UniformGrid>
          <CheckBox x:Name='DailyBox' VerticalAlignment='Center' Opacity='0' Visibility='Hidden' AutomationProperties.Name='Repeat every day'>Repeat every day</CheckBox>
          <DockPanel x:Name='ClaudeRow' VerticalAlignment='Center' Opacity='0' Visibility='Hidden'>
            <Button x:Name='Copy' DockPanel.Dock='Right' Padding='14,9,14,10' ToolTip='Copies a sentence to paste at the end of your request'>Copy message</Button>
            <TextBlock x:Name='Link' Foreground='#B3B7DC' FontSize='12.5' TextWrapping='Wrap' VerticalAlignment='Center' Margin='0,0,12,0'/>
          </DockPanel>
        </Grid>

        <CheckBox x:Name='ForceBox' Margin='0,18,0,0' AutomationProperties.Name='Close apps with unsaved work'>
          <StackPanel>
            <TextBlock>Close apps with unsaved work</TextBlock>
            <TextBlock x:Name='ForceHint' Foreground='#B3B7DC' FontSize='12.5' TextWrapping='Wrap' Margin='0,2,0,0' MinHeight='34'/>
          </StackPanel>
        </CheckBox>
      </StackPanel>

      <StackPanel x:Name='RunPanel' Opacity='0' Visibility='Hidden'>
        <Grid x:Name='DialHost'>
          <StackPanel Width='204' VerticalAlignment='Center' HorizontalAlignment='Center'>
            <TextBlock x:Name='Left' FontFamily='Bahnschrift, Segoe UI' FontSize='48' HorizontalAlignment='Center' Foreground='#FFC56E'/>
            <TextBlock x:Name='AtText' HorizontalAlignment='Center' Foreground='#B3B7DC' FontSize='15' Margin='0,2,0,0'/>
          </StackPanel>
        </Grid>
        <UniformGrid x:Name='Extras' Rows='1' Margin='-4,14,-4,0'>
          <Button Tag='10' Margin='4,0'>Add 10 min</Button>
          <Button Tag='30' Margin='4,0'>Add 30 min</Button>
          <Button Tag='60' Margin='4,0'>Add 1 hour</Button>
        </UniformGrid>
        <TextBlock x:Name='RunHint' Foreground='#B3B7DC' FontSize='13' TextWrapping='Wrap' LineHeight='19' Margin='0,12,0,0'/>
      </StackPanel>
    </Grid>

    <Button x:Name='Go' Style='{DynamicResource Primary}' Margin='0,14,0,0'>Schedule shutdown</Button>
    <TextBlock x:Name='Message' Foreground='#FFB3A1' TextWrapping='Wrap' TextAlignment='Center' Margin='0,12,0,0' Visibility='Collapsed'
               AutomationProperties.LiveSetting='Assertive'/>
  </StackPanel>
</Window>";

        const string ForClaude = "When everything is done, shut down my PC with Lights Out.";

        enum Mode { In, At, Claude }

        public readonly Window Window;
        readonly Dial dial = new Dial();
        readonly Wheel hours, minutes, atHour, atMinute, atHalf;   // atHalf is null on a 24-hour clock
        readonly TextBlock hoursLabel, lead, summary, link, left, atText, forceHint, runHint, message;
        readonly CheckBox dailyBox, forceBox;
        readonly Button go, copy;
        readonly UIElement inWheels, atWheels, presets, claudeRow, pickPanel, runPanel, extras;
        readonly TranslateTransform thumbX;
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };

        Mode mode = Mode.In;
        Schedule active;                                      // null while picking
        readonly SemaphoreSlim gate = new SemaphoreSlim(1);   // one Task Scheduler call at a time
        bool acting;                                          // a button's work is waiting or running
        DateTime switchedAt, gliding, copiedAt, checkedAt;

        public MainUi()
        {
            Window = Look.Load<Window>(Xaml);
            Window.Resources = Look.Load<ResourceDictionary>(Look.Styles);
            lead = Find<TextBlock>("Lead"); summary = Find<TextBlock>("Summary"); link = Find<TextBlock>("Link");
            left = Find<TextBlock>("Left"); atText = Find<TextBlock>("AtText"); forceHint = Find<TextBlock>("ForceHint");
            runHint = Find<TextBlock>("RunHint"); message = Find<TextBlock>("Message");
            dailyBox = Find<CheckBox>("DailyBox"); forceBox = Find<CheckBox>("ForceBox");
            go = Find<Button>("Go"); copy = Find<Button>("Copy"); thumbX = Find<TranslateTransform>("ThumbX");
            inWheels = Find<UIElement>("InWheels"); atWheels = Find<UIElement>("AtWheels"); presets = Find<UIElement>("Presets");
            claudeRow = Find<UIElement>("ClaudeRow"); pickPanel = Find<UIElement>("PickPanel"); runPanel = Find<UIElement>("RunPanel");
            extras = Find<UIElement>("Extras");
            Find<Grid>("DialHost").Children.Insert(0, dial);

            // "in" wheels
            hours = AddWheel(inWheels, "Hours", Numbers(0, 23, "0"), true, 64);
            hoursLabel = AddLabel(inWheels, "hours", 62);
            minutes = AddWheel(inWheels, "Minutes", Numbers(0, 59, "0"), true, 64);
            AddLabel(inWheels, "min", 40);
            hours.Set(1, false);

            // "at" wheels, used for an exact time and for the latest time with Claude
            bool h24 = TimeText.Is24Hour;
            atHour = AddWheel(atWheels, "Hour", h24 ? Numbers(0, 23, "00") : new[] { "12" }.Concat(Numbers(1, 11, "0")).ToArray(), true, 76);
            AddLabel(atWheels, ":", 10);
            atMinute = AddWheel(atWheels, "Minute", Numbers(0, 59, "00"), true, 76);
            if (!h24) atHalf = AddWheel(atWheels, "AM or PM", new[] { "AM", "PM" }, false, 76);
            SetAt(DateTime.Now.AddHours(1), false);

            Find<RadioButton>("ModeIn").Checked += delegate { SetMode(Mode.In); };
            Find<RadioButton>("ModeAt").Checked += delegate { SetMode(Mode.At); };
            Find<RadioButton>("ModeClaude").Checked += delegate { SetMode(Mode.Claude); };

            foreach (Button b in Find<Panel>("Presets").Children)
            {
                int length = int.Parse((string)b.Tag);
                b.Click += delegate { hours.Set(length / 60, true); minutes.Set(length % 60, true); };
            }
            foreach (Button b in Find<Panel>("Extras").Children)
            {
                int more = int.Parse((string)b.Tag);
                b.Click += delegate { AddTime(more); };
            }
            copy.Click += delegate
            {
                try { Clipboard.SetText(ForClaude); copiedAt = DateTime.Now; Say(null); }
                catch (ExternalException) { Say("The clipboard is busy. Try again."); }   // another app is using it
                Refresh();
            };
            dailyBox.Click += delegate { Refresh(); };
            forceBox.Click += delegate { Refresh(); };
            go.Click += delegate
            {
                // the second half of a double-click must not undo the first
                if (DateTime.Now - switchedAt < TimeSpan.FromMilliseconds(600)) return;
                if (active == null) Start(); else Cancel();
            };

            Window.SourceInitialized += delegate
            {
                Native.TintTitleBar(Window, Look.Dusk, Look.Moon);
                Native.Listen(Window, OnBroadcast);
            };
            Window.Loaded += delegate { go.Focus(); Reload(); };
            Window.Activated += delegate { Reload(); };
            timer.Tick += delegate
            {
                if (active != null && !active.Daily && DateTime.Now > active.At.AddSeconds(5)) Reload();
                else Refresh();
            };
            timer.Start();
            Refresh();
        }

        T Find<T>(string name) where T : class { return (T)Window.FindName(name); }

        static string[] Numbers(int first, int last, string format)
        {
            return Enumerable.Range(first, last - first + 1).Select(n => n.ToString(format, CultureInfo.InvariantCulture)).ToArray();
        }

        Wheel AddWheel(UIElement panel, string label, string[] items, bool loops, double width)
        {
            var w = new Wheel(label, items, loops, width);
            w.Changed += delegate { Say(null); Refresh(); };
            ((Panel)panel).Children.Add(w);
            return w;
        }

        static TextBlock AddLabel(UIElement panel, string text, double width)
        {
            var t = new TextBlock
            {
                Text = text, Width = width, FontSize = 17, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
            };
            ((Panel)panel).Children.Add(t);
            return t;
        }

        // ---- picking

        void SetMode(Mode m)
        {
            Mode old = mode;
            mode = m;
            Say(null);
            thumbX.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation((int)m * 109.333, Look.Speed(220))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            Look.Fade(inWheels, m == Mode.In); Look.Fade(presets, m == Mode.In);
            Look.Fade(atWheels, m != Mode.In);
            Look.Fade(dailyBox, m == Mode.At); Look.Fade(claudeRow, m == Mode.Claude);
            // a sensible starting point: the time already picked, or a generous limit for Claude
            if (m == Mode.At && old == Mode.In) SetAt(DateTime.Now + Length, false);
            if (m == Mode.Claude) { DateTime t = DateTime.Now.AddHours(6); SetAt(t.Date.AddHours(t.Hour), old != Mode.In); }
            Refresh();
        }

        TimeSpan Length { get { return new TimeSpan(hours.Index, minutes.Index, 0); } }

        void SetAt(DateTime t, bool animate)
        {
            atHour.Set(atHalf == null ? t.Hour : t.Hour % 12, animate);
            atMinute.Set(t.Minute, animate);
            if (atHalf != null) atHalf.Set(t.Hour / 12, animate);
        }

        DateTime Target(DateTime now)
        {
            if (mode == Mode.In) return now + Length;
            return TimeText.NextAt(now, atHour.Index + (atHalf == null ? 0 : atHalf.Index * 12), atMinute.Index);
        }

        static string Day(DateTime at, DateTime now) { return at.Date > now.Date ? " tomorrow" : " today"; }

        void Refresh()
        {
            DateTime now = DateTime.Now;
            if (active != null) { RefreshRunning(now, false); return; }

            DateTime at = Target(now);
            bool nothing = mode == Mode.In && Length == TimeSpan.Zero;
            go.IsEnabled = !nothing;
            hoursLabel.Text = hours.Index == 1 ? "hour" : "hours";
            go.Content = mode == Mode.Claude ? "Wait for Claude" : "Schedule shutdown";
            lead.Text = mode == Mode.In ? "Shut down in" : mode == Mode.At ? "Shut down at" : "When Claude is done, or at the latest";
            summary.Text = nothing ? "Pick at least 1 minute"
                : mode == Mode.In ? "at " + TimeText.Clock(at) + Day(at, now)
                : mode == Mode.At && dailyBox.IsChecked == true ? "every day, first in " + TimeText.Duration(at - now)
                : "in " + TimeText.Duration(at - now);
            forceHint.Text = forceBox.IsChecked == true
                ? "Shuts down no matter what. Unsaved work is lost."
                : "Off: Windows waits for you if something isn't saved.";

            if (mode != Mode.Claude) return;
            copy.Content = now - copiedAt < TimeSpan.FromSeconds(2) ? "Copied" : "Copy message";
            if (now - checkedAt < TimeSpan.FromSeconds(1)) return;
            checkedAt = now;
            link.Text = ClaudeServer.IsConnected()
                ? "Connected. Add the message to your request."
                : "Not connected. Open LightsOut.mcpb in Claude.";
        }

        void RefreshRunning(DateTime now, bool animate)
        {
            DateTime at = active.Next(now);
            if (animate) gliding = now.AddMilliseconds(450);
            if (animate || now >= gliding) dial.Show(now, Math.Max(0, (at - now).TotalMinutes), animate);
            left.Text = TimeText.Countdown(at - now);
            atText.Text = (active.Daily ? "to daily shutdown at " : active.WaitForClaude ? "at the latest, " : "to shutdown at ") + TimeText.Clock(at);
        }

        // ---- scheduling

        async void Start()
        {
            DateTime at = Target(DateTime.Now);
            var s = new Schedule
            {
                At = at, Force = forceBox.IsChecked == true,
                Daily = mode == Mode.At && dailyBox.IsChecked == true, WaitForClaude = mode == Mode.Claude
            };
            await Work(() => Tasks.Save(s), s);
        }

        async void AddTime(int more)
        {
            Schedule old = active;
            if (old == null || old.Daily) return;
            var s = new Schedule
            {
                At = old.At.AddMinutes(more), Force = old.Force, Postponed = old.Postponed, WaitForClaude = old.WaitForClaude
            };
            if (await Work(() => Tasks.Save(s), s)) Native.Broadcast(Native.StopWarning);
        }

        async void Cancel()
        {
            Schedule old = active;
            if (!await Work(() => Tasks.Delete(old), null)) return;
            Native.Broadcast(Native.StopWarning);
            Reload();   // a daily schedule may remain after cancelling a postponed one
        }

        // Task Scheduler takes a moment, so it runs off the UI thread.
        async Task<bool> Work(Action action, Schedule result)
        {
            if (acting) return false;
            acting = true;
            await gate.WaitAsync();
            try
            {
                Say(null);
                await Task.Run(action);
                SetActive(result);
                return true;
            }
            catch (Exception e) { Say(e.Message); return false; }
            finally { gate.Release(); acting = false; }
        }

        async void Reload()
        {
            if (gate.CurrentCount == 0) return;
            await gate.WaitAsync();
            try { SetActive(await Task.Run(() => Tasks.Load())); }
            catch (Exception e) { Say(e.Message); }
            finally { gate.Release(); }
        }

        void SetActive(Schedule s)
        {
            bool same = (s == null && active == null)
                || (s != null && active != null && s.ToArguments() == active.ToArguments());
            bool switching = (s == null) != (active == null);
            active = s;
            if (same) return;

            bool on = s != null;
            if (switching)
            {
                switchedAt = DateTime.Now;
                Look.Fade(pickPanel, !on);
                Look.Fade(runPanel, on);
                go.Background = Look.Brush(on ? Look.Raised : Look.Lamp);
                go.Foreground = Look.Brush(on ? Look.Moon : Look.Dusk);
            }
            if (!on) { Refresh(); return; }

            go.IsEnabled = true;
            go.Content = s.Daily ? "Turn off daily shutdown" : "Cancel shutdown";
            extras.Visibility = s.Daily ? Visibility.Collapsed : Visibility.Visible;
            runHint.Text =
                (s.WaitForClaude ? "Waiting for Claude. The PC shuts down about 3 minutes after it finishes. Keep the PC awake until then."
                : (s.ByClaude ? "Claude has finished. " : "") + "You can close this window. If the PC is asleep at that time, the shutdown is skipped.")
                + " A warning appears one minute before.";
            RefreshRunning(DateTime.Now, true);
        }

        void Say(string text)
        {
            message.Text = text ?? "";
            message.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        void OnBroadcast(int what)
        {
            if (what == Native.Changed) Reload();
            if (what == Native.ShowMain)
            {
                if (Window.WindowState == WindowState.Minimized) Window.WindowState = WindowState.Normal;
                Window.Activate();
            }
        }
    }

    // ---------------------------------------------------------------- one-minute warning

    class WarningUi
    {
        const string Xaml = @"
<Window @NS Title='Lights Out: shutting down soon' WindowStyle='None' Background='#262A52' ResizeMode='NoResize'
        SizeToContent='Height' Width='420' Topmost='True' ShowActivated='False' Foreground='#F1F0FA' FontFamily='Segoe UI' FontSize='14'>
  <Border BorderBrush='#5B619C' BorderThickness='1' Padding='22,20,22,22'>
    <StackPanel>
      <DockPanel>
        <TextBlock x:Name='Seconds' DockPanel.Dock='Left' FontFamily='Bahnschrift, Segoe UI' FontSize='52' Foreground='#FFC56E' Width='78' VerticalAlignment='Center'/>
        <StackPanel VerticalAlignment='Center'>
          <TextBlock FontSize='17' FontWeight='SemiBold'>seconds until shutdown</TextBlock>
          <TextBlock x:Name='Hint' Foreground='#B3B7DC' TextWrapping='Wrap' Margin='0,2,0,0'/>
        </StackPanel>
      </DockPanel>
      <Border Background='#363B6B' Height='6' CornerRadius='3' Margin='0,14,0,18'>
        <Border x:Name='Bar' Background='#FFC56E' CornerRadius='3' HorizontalAlignment='Left' Width='374'/>
      </Border>
      <UniformGrid Rows='1' Margin='-4,0'>
        <Button x:Name='Stop' Margin='4,0' Background='#FFC56E' Foreground='#262A52' FontWeight='SemiBold'>Cancel</Button>
        <Button x:Name='Wait' Margin='4,0'>Wait 10 min</Button>
        <Button x:Name='Now' Margin='4,0'>Shut down now</Button>
      </UniformGrid>
    </StackPanel>
  </Border>
</Window>";

        public readonly Window Window;
        readonly Schedule schedule;
        readonly DateTime deadline = DateTime.Now.AddSeconds(Schedule.WarningSeconds);
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        readonly TextBlock seconds, hint;
        readonly Border bar;
        bool done;

        public WarningUi(Schedule s)
        {
            schedule = s;
            Window = Look.Load<Window>(Xaml);
            Window.Resources = Look.Load<ResourceDictionary>(Look.Styles);
            seconds = (TextBlock)Window.FindName("Seconds");
            hint = (TextBlock)Window.FindName("Hint");
            bar = (Border)Window.FindName("Bar");
            hint.Text = (s.ByClaude ? "Claude has finished. " : "") + (s.Force ? "Save your work now. Anything unsaved is lost." : "Save your work now.");

            var stop = (Button)Window.FindName("Stop");
            if (s.Daily) stop.Content = "Skip today";
            stop.Click += delegate { Finish(Skip); };
            ((Button)Window.FindName("Wait")).Click += delegate { Finish(Postpone); };
            ((Button)Window.FindName("Now")).Click += delegate { Finish(ShutDown); };

            Window.SourceInitialized += delegate
            {
                Native.RoundCorners(Window);
                Native.Listen(Window, what => { if (what == Native.StopWarning) Close(); });
            };
            Window.Loaded += delegate
            {
                Rect area = SystemParameters.WorkArea;
                Window.Left = area.Right - Window.ActualWidth - 20;
                Window.Top = area.Bottom - Window.ActualHeight - 20;
                System.Media.SystemSounds.Exclamation.Play();
            };
            // Alt+F4 means "don't shut down".
            Window.Closing += delegate { if (!done) { done = true; timer.Stop(); Skip(); } };
            timer.Tick += delegate { Tick(); };
            timer.Start();
            Tick();
        }

        void Tick()
        {
            double leftSeconds = (deadline - DateTime.Now).TotalSeconds;
            // A big jump means the PC slept through the countdown: don't switch it off as it wakes.
            if (leftSeconds < -15) { Finish(Skip); return; }
            if (leftSeconds <= 0) { Finish(ShutDown); return; }
            seconds.Text = Math.Ceiling(leftSeconds).ToString(CultureInfo.InvariantCulture);
            bar.Width = Math.Max(6, 374 * leftSeconds / Schedule.WarningSeconds);
        }

        void Finish(Action action)
        {
            if (done) return;
            done = true;
            timer.Stop();
            try { action(); }
            catch (Exception e) { MessageBox.Show(e.Message, "Lights Out", MessageBoxButton.OK, MessageBoxImage.Error); }
            Window.Close();
        }

        void Close()
        {
            done = true;
            timer.Stop();
            Window.Close();
        }

        void Skip() { RemoveOneOff(); Native.Broadcast(Native.Changed); }

        void Postpone()
        {
            Tasks.Save(new Schedule
            {
                At = DateTime.Now.AddMinutes(10), Force = schedule.Force, Postponed = schedule.Daily || schedule.Postponed
            });
            Native.Broadcast(Native.Changed);
        }

        void ShutDown()
        {
            try { RemoveOneOff(); }
            catch (InvalidOperationException) { }   // a leftover task is ignored later; still shut down
            Tasks.ShutDownNow(schedule.Force);
        }

        // A daily task stays in place for tomorrow.
        void RemoveOneOff()
        {
            if (!schedule.Daily) Tasks.Delete(schedule);
        }
    }

    // ---------------------------------------------------------------- Claude

    // Claude's desktop app starts "LightsOut.exe --mcp" and talks to it over standard input and
    // output, one JSON message per line. Everything goes through the same schedule as the window,
    // so the one-minute warning and Cancel work the same way.
    static class ClaudeServer
    {
        const int DefaultMinutes = 3;
        const string MutexName = "LightsOut.Claude";
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static void Run()
        {
            // The main window looks for this to show that Claude is connected.
            using (new Mutex(false, MutexName)) Serve();
        }

        public static bool IsConnected()
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(MutexName, out m)) return false;
            m.Dispose();
            return true;
        }

        static void Serve()
        {
            var utf8 = new UTF8Encoding(false);
            var input = new StreamReader(Console.OpenStandardInput(), utf8);
            var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (line.Trim() == "") continue;
                object reply = Handle(line);
                if (reply != null) output.WriteLine(Json.Serialize(reply));
            }
        }

        static object Handle(string line)
        {
            Dictionary<string, object> message;
            try { message = Json.DeserializeObject(line) as Dictionary<string, object>; }
            catch (ArgumentException) { return Error(null, -32700, "Not valid JSON"); }
            if (message == null) return Error(null, -32600, "Not a request");

            object id = Get(message, "id");
            string method = Get(message, "method") as string;
            var given = Get(message, "params") as Dictionary<string, object> ?? new Dictionary<string, object>();
            if (id == null) return null;   // a notification needs no answer

            switch (method)
            {
                case "initialize":
                    string version = Get(given, "protocolVersion") as string;
                    if (!new[] { "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25" }.Contains(version)) version = "2025-06-18";
                    return Result(id, Map("protocolVersion", version, "capabilities", Map("tools", Map()),
                        "serverInfo", Map("name", "lights-out", "title", "Lights Out", "version", "1.2.0")));
                case "ping": return Result(id, Map());
                case "tools/list": return Result(id, Map("tools", ToolList()));
                case "tools/call":
                    var args = Get(given, "arguments") as Dictionary<string, object> ?? new Dictionary<string, object>();
                    try { return Result(id, Text(Call(Get(given, "name") as string, args), false)); }
                    catch (Exception e) { return Result(id, Text(e.Message, true)); }
                default: return Error(id, -32601, "Unknown method");
            }
        }

        static object[] ToolList()
        {
            return new object[]
            {
                Map("name", "shut_down_when_done", "title", "Shut down this PC when done",
                    "description", "Schedules a shutdown of the user's Windows PC a few minutes from now. Use it only when the user "
                        + "asked for the PC to shut down after a job, and only as the very last step: first finish the work, save "
                        + "everything and send the final message. Don't use it if other work still needs this PC, such as a follow-up "
                        + "task. The user sees a one-minute warning and can cancel. An earlier shutdown that is already scheduled is "
                        + "kept, a later one is brought forward, and a daily one stays in place.",
                    "inputSchema", Map("type", "object", "properties", Map(
                        "minutes", Map("type", "integer", "minimum", 1, "maximum", 1439, "default", DefaultMinutes,
                            "description", "Minutes from now until the shutdown."),
                        "close_apps_with_unsaved_work", Map("type", "boolean",
                            "description", "True closes every app and loses unsaved work. Set it only if the user said so. "
                                + "Otherwise Windows waits when an app has unsaved work, and the PC may stay on."))),
                    "annotations", Map("readOnlyHint", false, "destructiveHint", true, "idempotentHint", true, "openWorldHint", false)),
                Map("name", "shutdown_status", "title", "Check the scheduled shutdown",
                    "description", "Tells whether a shutdown of the user's PC is scheduled in Lights Out, and when.",
                    "inputSchema", Map("type", "object", "properties", Map()),
                    "annotations", Map("readOnlyHint", true, "openWorldHint", false)),
                Map("name", "cancel_shutdown", "title", "Cancel the scheduled shutdown",
                    "description", "Cancels a one-time shutdown scheduled in Lights Out. A daily shutdown can only be turned off by the user in the app.",
                    "inputSchema", Map("type", "object", "properties", Map()),
                    "annotations", Map("readOnlyHint", false, "destructiveHint", false, "idempotentHint", true, "openWorldHint", false))
            };
        }

        static string Call(string tool, Dictionary<string, object> args)
        {
            Schedule current = Tasks.Load();
            switch (tool)
            {
                case "shutdown_status":
                    return current == null ? "No shutdown is scheduled." : Describe(current);

                case "cancel_shutdown":
                    if (current == null) return "No shutdown is scheduled.";
                    if (current.Daily) return "Only the daily shutdown is scheduled. The user can turn it off in Lights Out.";
                    Tasks.Delete(current);
                    Native.Broadcast(Native.StopWarning);
                    Native.Broadcast(Native.Changed);
                    return "Cancelled. The PC will stay on.";

                case "shut_down_when_done":
                    object m = Get(args, "minutes"), force = Get(args, "close_apps_with_unsaved_work");
                    if (m != null && !(m is int)) throw new ArgumentException("minutes must be a whole number.");
                    if (force != null && !(force is bool)) throw new ArgumentException("close_apps_with_unsaved_work must be true or false.");
                    int minutes = m == null ? DefaultMinutes : (int)m;
                    if (minutes < 1 || minutes > 1439) throw new ArgumentException("minutes must be between 1 and 1439.");

                    DateTime now = DateTime.Now, at = now.AddMinutes(minutes);
                    if (current != null && current.Next(now) <= at) return "Already scheduled earlier than that. " + Describe(current);
                    var s = new Schedule
                    {
                        At = at, ByClaude = true, Postponed = current != null && (current.Daily || current.Postponed),
                        Force = force != null ? (bool)force : current != null && current.Force
                    };
                    Tasks.Save(s);
                    Schedule saved = Tasks.Load();
                    if (saved == null || saved.Daily) throw new InvalidOperationException("The shutdown was not saved. The PC will stay on.");
                    Native.Broadcast(Native.Changed);
                    return Describe(saved);

                default: throw new ArgumentException("Unknown tool.");
            }
        }

        static string Describe(Schedule s)
        {
            DateTime now = DateTime.Now, at = s.Next(now);
            return "The PC will shut down " + (s.Daily ? "every day at " : "at ") + TimeText.Clock(at) + " (in " + TimeText.Duration(at - now) + "). "
                + (s.Force ? "Apps are closed even if they have unsaved work." : "If an app has unsaved work, Windows waits and the PC may stay on.")
                + " A warning with a cancel button appears one minute before."
                + (s.WaitForClaude ? " That is only the latest time: the user is waiting for you to finish, so call shut_down_when_done once the work is done." : "");
        }

        static object Get(Dictionary<string, object> d, string key) { object v; return d.TryGetValue(key, out v) ? v : null; }

        static Dictionary<string, object> Map(params object[] pairs)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i < pairs.Length; i += 2) d[(string)pairs[i]] = pairs[i + 1];
            return d;
        }

        static object Text(string text, bool failed)
        {
            return Map("content", new object[] { Map("type", "text", "text", text) }, "isError", failed);
        }

        static object Result(object id, object result) { return Map("jsonrpc", "2.0", "id", id, "result", result); }

        static object Error(object id, int code, string text)
        {
            return Map("jsonrpc", "2.0", "id", id, "error", Map("code", code, "message", text));
        }
    }

    // ---------------------------------------------------------------- Windows calls

    static class Native
    {
        // Messages between the main window and the warning, which are separate processes.
        public const int Changed = 1, StopWarning = 2, ShowMain = 3;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        static readonly uint Message = RegisterWindowMessage("LightsOut.Message");

        public static void Broadcast(int what) { PostMessage(new IntPtr(0xFFFF), Message, new IntPtr(what), IntPtr.Zero); }

        public static void Listen(Window window, Action<int> handler)
        {
            HwndSource.FromHwnd(new WindowInteropHelper(window).Handle).AddHook(
                delegate(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
                {
                    if ((uint)msg == Message) handler(w.ToInt32());
                    return IntPtr.Zero;
                });
        }

        // Windows 11 rounds the corners; Windows 10 keeps them square.
        public static void RoundCorners(Window window)
        {
            int round = 2, edge = 0x9C615B;
            try
            {
                IntPtr h = new WindowInteropHelper(window).Handle;
                if (DwmSetWindowAttribute(h, 33, ref round, 4) != 0) return;
                DwmSetWindowAttribute(h, 34, ref edge, 4);
                ((System.Windows.Controls.Border)window.Content).BorderThickness = new Thickness(0);   // Windows draws the edge
            }
            catch (Exception) { }   // only cosmetic
        }

        // Colours the title bar on Windows 11; Windows 10 gets its normal dark one.
        public static void TintTitleBar(Window window, Color back, Color text)
        {
            IntPtr h = new WindowInteropHelper(window).Handle;
            int on = 1, b = back.R | back.G << 8 | back.B << 16, t = text.R | text.G << 8 | text.B << 16;
            try
            {
                DwmSetWindowAttribute(h, 20, ref on, 4);
                DwmSetWindowAttribute(h, 35, ref b, 4);
                DwmSetWindowAttribute(h, 36, ref t, 4);
            }
            catch (Exception) { }   // only cosmetic
        }
    }
}
