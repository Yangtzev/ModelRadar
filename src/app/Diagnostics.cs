using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace RadarTray
{
    internal static class Diagnostics
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 1) return 2;
            string path = Path.Combine(Path.GetFullPath(args[0]), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                Checks(path);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void Checks(string path)
        {
            var data = new BenchmarkStore(path);
            var gpt = data.Load(Family.Gpt);
            var gemini = data.Load(Family.Gemini);
            Require(gpt.IsBundled && gemini.IsBundled && gpt.Models.Count > 4 && gemini.Models.Count >= 3, "bundled data");
            Require(gpt.Models[0].Cells["ultra"].CostUsd.HasValue && gemini.Models[0].Cells["high"].Minutes.HasValue, "bundled metrics");

            string prefix = @"Local\ModelRadar.Integration." + Guid.NewGuid().ToString("N");
            using (var context = new RadarApplication(path, prefix))
            {
                var tray = Get<TrayIcon>(context, "tray");
                Rectangle icon;
                bool shellBounds = tray.TryGetBounds(out icon);
                Console.WriteLine("Tray registered: {0}; Win32 tray rectangle available: {1}", Get<bool>(tray, "registered"), shellBounds);
                if (!shellBounds) icon = new Rectangle(1750, 1040, 24, 24);
                context.GetType().GetField("lastIconBounds", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(context, icon);

                Application.DoEvents();
                PrintMemory("before popup");
                Point hover = new Point(icon.Left + icon.Width / 2, icon.Top + icon.Height / 2);
                Call(context, "CheckPointer", hover);
                Thread.Sleep(390);
                Call(context, "CheckPointer", hover);
                var popup = Get<RadarPopup>(context, "popup");
                Require(popup != null && popup.Visible, "hover presents the popup");
                Rectangle workArea = Screen.FromRectangle(icon).WorkingArea;
                RequireCorner(popup, workArea);
                RequireCompact(popup, Family.Gemini, 645, 333);
                SavePopup(popup, Path.Combine(path, "gemini.png"));
                var inside = new Point(popup.Left + 20, popup.Top + 20);
                Call(context, "CheckPointer", inside);
                Require(popup.Visible, "movement into the popup keeps it visible");

                Get<Button>(popup, "gpt").PerformClick();
                Require(new RadarSettings(path).Family == Family.Gpt, "mode change is persisted");
                Require(Get<Button>(popup, "models").Text.Contains("4/"), "GPT opens with four visible models");
                RequireCorner(popup, workArea);
                RequireCompact(popup, Family.Gpt, 770, 380);
                SavePopup(popup, Path.Combine(path, "gpt.png"));

                Call(popup, "OpenModels");
                var dropdown = Get<ToolStripDropDown>(popup, "dropdown");
                Require(popup.InteractionOpen, "hover popup can open the model dropdown");
                Require(workArea.Contains(dropdown.Bounds), "GPT dropdown fits the working area");
                var list = dropdown.Items.OfType<ToolStripControlHost>().SelectMany(item => Descendants(item.Control))
                    .OfType<CheckedListBox>().Single();
                Require(list.Items.Count == gpt.Models.Count && list.Items.Cast<string>().All(item => !item.StartsWith("Gemini", StringComparison.Ordinal)), "GPT dropdown is scoped");
                list.SetItemChecked(0, false);
                dropdown.Close();
                RequireCorner(popup, workArea);
                Require(new RadarSettings(path).GetSelection(Family.Gpt).Length == 3, "model choice persisted");

                Get<Button>(popup, "gemini").PerformClick();
                Call(popup, "OpenModels");
                dropdown = Get<ToolStripDropDown>(popup, "dropdown");
                list = dropdown.Items.OfType<ToolStripControlHost>().SelectMany(item => Descendants(item.Control)).OfType<CheckedListBox>().Single();
                Require(list.Items.Count == gemini.Models.Count && list.Items.Cast<string>().All(item => !item.StartsWith("GPT", StringComparison.Ordinal)), "Gemini dropdown is scoped");
                list.SetItemChecked(0, false);
                dropdown.Close();
                RequireCorner(popup, workArea);
                var saved = new RadarSettings(path);
                Require(saved.GetSelection(Family.Gemini).Length == gemini.Models.Count - 1 && saved.GetSelection(Family.Gpt).Length == 3,
                    "selections remain independent");

                var outside = new Point(0, 0);
                Call(context, "CheckPointer", outside);
                Thread.Sleep(340);
                Call(context, "CheckPointer", outside);
                Require(!popup.Visible, "leaving hides the hovered popup");

                using (var show = EventWaitHandle.OpenExisting(prefix + ".Show")) show.Set();
                PumpUntil(() => popup.Visible, "show command activates the existing instance");
                PrintMemory("after popup");

                bool exited = false;
                context.ThreadExit += (sender, evt) => exited = true;
                using (var quit = EventWaitHandle.OpenExisting(prefix + ".Quit")) quit.Set();
                PumpUntil(() => exited, "quit command exits the tray context");
            }
            Console.WriteLine("Integrated checks passed. " + path);
        }

        private static void RequireCorner(RadarPopup popup, Rectangle workArea)
        {
            Require(workArea.Contains(popup.Bounds) && popup.Right == workArea.Right && popup.Bottom == workArea.Bottom,
                "popup is flush with the bottom-right edges of the working area");
        }

        private static void RequireCompact(RadarPopup popup, Family family, int maxWidth, int maxHeight)
        {
            double scale = Get<int>(popup, "dpi") / 96.0;
            Require(popup.Width <= Math.Ceiling(maxWidth * scale) && popup.Height <= Math.Ceiling(maxHeight * scale),
                "default " + family + " view is more compact than the original");
            Console.WriteLine("{0} bounds: {1}; {2} DPI", family, popup.Bounds, scale * 96.0);
        }

        private static System.Collections.Generic.IEnumerable<Control> Descendants(Control root)
        {
            yield return root;
            foreach (Control item in root.Controls)
                foreach (Control descendant in Descendants(item)) yield return descendant;
        }

        private static void SavePopup(Form popup, string path)
        {
            using (var bitmap = new Bitmap(popup.ClientSize.Width, popup.ClientSize.Height))
            {
                popup.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                bitmap.Save(path, ImageFormat.Png);
            }
        }

        private static void PrintMemory(string state)
        {
            using (var process = Process.GetCurrentProcess())
                Console.WriteLine("{0}: {1:F1} MiB working set; {2:F1} MiB private bytes", state,
                    process.WorkingSet64 / 1048576.0, process.PrivateMemorySize64 / 1048576.0);
        }

        private static T Get<T>(object target, string field)
        {
            return (T)target.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(target);
        }

        private static void Call(object target, string method, params object[] args)
        {
            target.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(target, args);
        }

        private static void PumpUntil(Func<bool> condition, string description)
        {
            for (int attempt = 0; attempt < 40 && !condition(); attempt++)
            {
                Application.DoEvents();
                Thread.Sleep(25);
            }
            Require(condition(), description);
        }

        private static void Require(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Failed: " + description);
        }
    }
}
