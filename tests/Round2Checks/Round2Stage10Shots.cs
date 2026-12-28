using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Round2Checks
{
    internal static partial class Program
    {
        /// <summary>
        /// Stage 10B deliverable screenshots. Only active when FINEDU_STAGE10_SHOTS names an output
        /// directory; the normal test behaviour is unchanged. Every shot is an OFFSCREEN
        /// RenderTargetBitmap of the real WPF window at a state the surrounding check has just
        /// asserted (synthetic data, real local backend + loopback fake model where applicable).
        /// </summary>
        /// <summary>Same as Stage10Shot, but first scrolls the CoachHome ContentScroll to the end so
        /// the lower panel (map node detail / correction preview) that the check just asserted is
        /// inside the captured viewport.</summary>
        private static void Stage10ShotScrolled(Window window, string fileName)
        {
            var sv = AllVisual<ScrollViewer>(window).FirstOrDefault(s => s.Name == "ContentScroll");
            if (sv != null)
            {
                sv.ScrollToEnd();
                sv.UpdateLayout();
                Pump(250);
            }
            Stage10Shot(window, fileName);
        }

        /// <summary>Same as Stage10Shot, but first brings the element carrying the given
        /// AutomationId into the ScrollViewer viewport (used for the correction preview panel).</summary>
        private static void Stage10ShotBring(Window window, string fileName, string automationId)
        {
            var el = AllVisual<FrameworkElement>(window).FirstOrDefault(e => AutomationProperties.GetAutomationId(e) == automationId);
            if (el != null)
            {
                el.BringIntoView();
                el.UpdateLayout();
                Pump(300);
            }
            else
            {
                Console.WriteLine("[10SHOT] bring target not found: " + automationId);
            }
            Stage10Shot(window, fileName);
        }

        private static void Stage10Shot(Window window, string fileName)
        {
            var dir = Environment.GetEnvironmentVariable("FINEDU_STAGE10_SHOTS");
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                var wasOpacity = window.Opacity;
                window.Opacity = 1;
                window.UpdateLayout();
                Pump(160);
                window.UpdateLayout();
                var w = (int)Math.Ceiling(window.ActualWidth);
                var h = (int)Math.Ceiling(window.ActualHeight);
                if (w <= 0 || h <= 0) { Console.WriteLine("[10SHOT] skipped " + fileName + " (no layout)"); return; }
                var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(window);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = File.Create(Path.Combine(dir, fileName))) enc.Save(fs);
                window.Opacity = wasOpacity;
                Console.WriteLine($"[10SHOT] {fileName} {w}x{h}");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[10SHOT] failed " + fileName + ": " + ex.Message);
            }
        }
    }
}
