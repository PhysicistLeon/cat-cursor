using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

/// Focused synthetic checks for the advice rating buttons and host routing. No live mouse or screenshot is used.
static class AdviceRatingTests
{
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    public static bool Run(out string note)
    {
        var failures = new List<string>();
        int passed = 0, total = 0;
        void Check(string name, bool ok) { total++; if (ok) passed++; else failures.Add(name); }
        string previewPath = "";
        try
        {
            Check("labels are Russian", AdviceRating.UsefulText == "Полезно" && AdviceRating.NotUsefulText == "Не полезно");
            Check("vote tokens are stable", AdviceRating.UsefulVote == "useful" && AdviceRating.NotUsefulVote == "not-useful");
            Check("advice survives fade-in frame before its buttons appear", Overlay.KeepAdvicePending("Сделай перерыв", 3f));
            Check("finished advice releases its rating callback", !Overlay.KeepAdvicePending("Сделай перерыв", 0.3f) && !Overlay.KeepAdvicePending(null, 3f));

            var work = new Rectangle(0, 0, 1920, 1080);
            var bubble = new Rectangle(400, 300, 420, 120);
            Size size = AdviceRating.MeasureButtons(1f, out Rectangle usefulLocal, out Rectangle notUsefulLocal);
            Check("two separate button hit areas", usefulLocal.Width > 0 && notUsefulLocal.Width > 0 && usefulLocal.Right < notUsefulLocal.Left && usefulLocal.Height == size.Height && notUsefulLocal.Right <= size.Width);
            Point at = AdviceRating.PlaceWindow(bubble, work, size, 1f);
            var placed = new Rectangle(at.X, at.Y, size.Width, size.Height);
            Check("buttons sit directly below the bubble", placed.Top >= bubble.Bottom && placed.Top <= bubble.Bottom + 6);
            Check("buttons stay inside the monitor", placed.Left >= work.Left && placed.Right <= work.Right && placed.Top >= work.Top && placed.Bottom <= work.Bottom);
            Point edge = AdviceRating.PlaceWindow(new Rectangle(1880, 1060, 400, 120), work, size, 1f);
            Check("buttons clamp to right and bottom edges", edge.X + size.Width <= work.Right && edge.Y + size.Height <= work.Bottom && edge.X >= work.Left && edge.Y >= work.Top);
            var leftWork = new Rectangle(-1920, -200, 1920, 1080);
            Point leftEdge = AdviceRating.PlaceWindow(new Rectangle(-1915, 700, 420, 120), leftWork, size, 1f);
            Check("buttons clamp to a negative-origin monitor", leftEdge.X >= leftWork.Left && leftEdge.X + size.Width <= leftWork.Right && leftEdge.Y >= leftWork.Top && leftEdge.Y + size.Height <= leftWork.Bottom);

            string id;
            var adviceSay = new Dictionary<string, object> { { "type", "say" }, { "text", "Сделай перерыв" }, { "id", "advice-1" }, { "rateable", true }, { "seconds", 10 } };
            Check("advice say exposes its rating id", AssistantHost.TryGetAdviceRating(adviceSay, out id) && id == "advice-1");
            Check("plain say is not rateable", !AssistantHost.TryGetAdviceRating(new Dictionary<string, object> { { "type", "say" }, { "text", "Просто мяу" } }, out id));
            Check("other bubbles are not rateable", !AssistantHost.TryGetAdviceRating(new Dictionary<string, object> { { "type", "reminder" }, { "text", "Отдохни" }, { "id", "r1" }, { "rateable", true } }, out id));
            Check("proposal is not rateable", !AssistantHost.TryGetAdviceRating(new Dictionary<string, object> { { "type", "proposal" }, { "text", "x" }, { "id", "p1" }, { "rateable", true } }, out id));
            Check("answer is not rateable", !AssistantHost.TryGetAdviceRating(new Dictionary<string, object> { { "type", "answer" }, { "text", "x" }, { "id", "a1" }, { "rateable", true } }, out id));
            Check("rateable say needs an id", !AssistantHost.TryGetAdviceRating(new Dictionary<string, object> { { "type", "say" }, { "text", "x" }, { "rateable", true } }, out id));
            Check("rateable false is ignored", !AssistantHost.TryGetAdviceRating(new Dictionary<string, object> { { "type", "say" }, { "text", "x" }, { "id", "i" }, { "rateable", false } }, out id));
            var cmd = AssistantHost.AdviceFeedbackCommand("advice-1", AdviceRating.UsefulVote);
            Check("vote command targets the advice id", (string)cmd["type"] == "adviceFeedback" && (string)cmd["id"] == "advice-1" && (string)cmd["vote"] == "useful");

            var offWork = new Rectangle(-3000, -3000, 1200, 800);
            var offBubble = new Rectangle(-2800, -2700, 420, 120);
            using (var rating = new AdviceRating())
            {
                int ex = GetWindowLong(rating.WindowHandle, -20);
                Check("rating window does not activate or pass clicks through", (ex & 0x08000000) != 0 && (ex & 0x20) == 0 && (ex & 0x80000) != 0);
                Check("rating starts hidden", !rating.Shown && !rating.Voted && rating.LastVote == null);

                int votes = 0; string voted = null;
                Action<string> onVote = v => { votes++; voted = v; };
                Point expected = AdviceRating.PlaceWindow(offBubble, offWork, size, 1f);
                rating.Show(offBubble, offWork, 1f, onVote);
                Check("rating shows below the bubble in the real layered window", rating.Shown && rating.ScreenBounds == new Rectangle(expected.X, expected.Y, size.Width, size.Height) && rating.ScreenBounds.Top >= offBubble.Bottom);
                Rectangle firstBounds = rating.ScreenBounds;
                for (int i = 0; i < 3; i++) rating.Show(offBubble, offWork, 1f, onVote);
                Check("repeat frames keep a stable button position", rating.Shown && rating.ScreenBounds == firstBounds && !rating.Voted);

                int gapX = (rating.UsefulBounds.Right + rating.NotUsefulBounds.Left) / 2;
                Check("click outside buttons does nothing", !rating.ClickAt(-1, -1) && !rating.ClickAt(gapX, 5) && votes == 0 && rating.Shown);
                Rectangle u = rating.UsefulBounds;
                Check("useful click fires real callback once", rating.ClickAt(u.Left + u.Width / 2, u.Top + u.Height / 2) && votes == 1 && voted == AdviceRating.UsefulVote && !rating.Shown && rating.LastVote == AdviceRating.UsefulVote);
                Check("duplicate click after vote is ignored", !rating.ClickAt(u.Left + u.Width / 2, u.Top + u.Height / 2) && votes == 1);

                string secondVote = null; int secondCount = 0;
                Action<string> second = v => { secondCount++; secondVote = v; };
                rating.Show(offBubble, offWork, 1f, second);
                Check("a new display shows fresh buttons", rating.Shown && !rating.Voted);
                Rectangle n = rating.NotUsefulBounds;
                Check("not-useful click reports a negative vote", rating.ClickAt(n.Left + n.Width / 2, n.Top + n.Height / 2) && secondCount == 1 && secondVote == AdviceRating.NotUsefulVote && votes == 1);

                int neutral = 0;
                rating.Show(offBubble, offWork, 1f, v => neutral++);
                Check("no response stays neutral while shown", rating.Shown);
                rating.Hide();
                Check("hidden on expiration or quiet and cannot be clicked", !rating.Shown && !rating.ClickAt(rating.UsefulBounds.Left + 2, 5) && neutral == 0);

                int firstCallback = 0, latestCallback = 0;
                rating.Show(offBubble, offWork, 1f, v => firstCallback++);
                rating.Hide();
                rating.Show(offBubble, offWork, 1f, v => latestCallback++);
                Check("replacement uses the newest callback only", rating.ClickAt(rating.UsefulBounds.Left + 3, 6) && firstCallback == 0 && latestCallback == 1);

                using (var bubbleLayer = new BubbleLayer())
                {
                    var bWork = new Rectangle(-3000, -3000, 1200, 800);
                    bubbleLayer.Show("Проверка", 20f, 1f, bWork, -3000, -2950, 1f);
                    Rectangle first = bubbleLayer.Bounds;
                    bubbleLayer.Show("Проверка", 20f, 1f, bWork, -3000, -2950, 1f);
                    Check("advice bubble freezes inside the monitor while buttons are active", bubbleLayer.Shown && first.Width > 0 && first.Left >= bWork.Left + 4 && first.Right <= bWork.Right - 4 && first.Top >= bWork.Top + 4 && first.Bottom <= bWork.Bottom - 4 && bubbleLayer.Bounds == first);
                    bubbleLayer.Hide();
                    Check("hidden advice bubble clears its bounds", !bubbleLayer.Shown && bubbleLayer.Bounds.IsEmpty);
                }
                using (var bubbleLayer = new BubbleLayer())
                using (var bubbleImage = bubbleLayer.Preview("Ты работаешь уже 40 минут.\nМожет, сделать короткий перерыв?", 24f, 1f, 620))
                using (var buttons = rating.Preview(1f, 0))
                {
                    previewPath = Environment.GetEnvironmentVariable("CATCURSOR_RATING_PREVIEW");
                    if (string.IsNullOrWhiteSpace(previewPath)) previewPath = Path.Combine(Path.GetTempPath(), "catcursor-advice-rating-preview.png");
                    int pad = 36;
                    int width = Math.Max(bubbleImage.Width, buttons.Width) + pad * 2;
                    int height = bubbleImage.Height + buttons.Height + pad * 3;
                    using (var canvas = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                    using (var g = Graphics.FromImage(canvas))
                    {
                        g.Clear(Color.FromArgb(232, 235, 240));
                        int bx = (width - bubbleImage.Width) / 2, by = pad;
                        g.DrawImage(bubbleImage, bx, by, bubbleImage.Width, bubbleImage.Height);
                        var bRect = new Rectangle(bx, by, bubbleImage.Width, bubbleImage.Height);
                        Point pat = AdviceRating.PlaceWindow(bRect, new Rectangle(0, 0, width, height), new Size(buttons.Width, buttons.Height), 1f);
                        g.DrawImage(buttons, pat.X, pat.Y, buttons.Width, buttons.Height);
                        Directory.CreateDirectory(Path.GetDirectoryName(previewPath));
                        canvas.Save(previewPath, ImageFormat.Png);
                    }
                }
                Check("offscreen preview image is saved", File.Exists(previewPath) && new FileInfo(previewPath).Length > 1000);
            }

            var gone = new AdviceRating();
            int disposedVotes = 0;
            gone.Show(offBubble, offWork, 1f, v => disposedVotes++);
            gone.Dispose();
            Check("disposal hides buttons and blocks clicks", !gone.Shown && !gone.ClickAt(gone.UsefulBounds.Left + 3, 6) && disposedVotes == 0);
        }
        catch (Exception e)
        {
            total++;
            failures.Add("exception: " + e.GetType().Name + ": " + e.Message);
        }
        note = passed + "/" + total + " passed" + (failures.Count > 0 ? "; failed: " + string.Join(", ", failures) : "") + (string.IsNullOrEmpty(previewPath) ? "" : "; preview: " + previewPath);
        return passed == total;
    }
}
