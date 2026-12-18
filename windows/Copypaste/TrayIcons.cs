using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Copypaste
{
    internal enum TrayIconKind
    {
        Normal,
        Copied,
        Received,
        Paused,
        Problem
    }

    internal static class TrayIcons
    {
        public static bool IsLightTaskbar()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        var val = key.GetValue("SystemUsesLightTheme");
                        if (val is int) return (int)val != 0;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        public static Icon Create(TrayIconKind kind)
        {
            var size = 32;
            var fg = IsLightTaskbar() ? Color.FromArgb(24, 24, 27) : Color.FromArgb(248, 250, 252);

            using (var bmp = new Bitmap(size, size))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                switch (kind)
                {
                    case TrayIconKind.Normal:
                        DrawLink(g, fg);
                        break;
                    case TrayIconKind.Copied:
                        DrawCopied(g);
                        break;
                    case TrayIconKind.Received:
                        DrawReceived(g);
                        break;
                    case TrayIconKind.Paused:
                        DrawPaused(g, fg);
                        break;
                    case TrayIconKind.Problem:
                        DrawWarning(g);
                        break;
                }

                var hIcon = bmp.GetHicon();
                try
                {
                    using (var temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private static void DrawLink(Graphics g, Color color)
        {
            g.TranslateTransform(16f, 16f);
            g.RotateTransform(-45f);
            using (var pen = new Pen(color, 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                // 왼쪽 고리
                DrawCapsule(g, pen, -12.5f, -5f, 14f, 10f);
                // 오른쪽 고리
                DrawCapsule(g, pen, -1.5f, -5f, 14f, 10f);
            }
            g.ResetTransform();
        }

        private static void DrawCapsule(Graphics g, Pen pen, float x, float y, float w, float h)
        {
            using (var path = new GraphicsPath())
            {
                path.AddArc(x, y, h, h, 90, 180);
                path.AddArc(x + w - h, y, h, h, 270, 180);
                path.CloseFigure();
                g.DrawPath(pen, path);
            }
        }

        private static void DrawCopied(Graphics g)
        {
            using (var fill = new SolidBrush(Color.FromArgb(34, 197, 94)))
            {
                g.FillEllipse(fill, 3, 3, 26, 26);
            }
            using (var pen = new Pen(Color.White, 3.4f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                g.DrawLines(pen, new[]
                {
                    new PointF(9.5f, 16.5f),
                    new PointF(14.2f, 21.2f),
                    new PointF(22.8f, 11.4f)
                });
            }
        }

        private static void DrawReceived(Graphics g)
        {
            using (var fill = new SolidBrush(Color.FromArgb(14, 165, 233)))
            {
                g.FillEllipse(fill, 3, 3, 26, 26);
            }
            using (var pen = new Pen(Color.White, 3.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                g.DrawLine(pen, 16f, 9.5f, 16f, 21.5f);
                g.DrawLines(pen, new[]
                {
                    new PointF(11f, 17f),
                    new PointF(16f, 22f),
                    new PointF(21f, 17f)
                });
            }
        }

        private static void DrawPaused(Graphics g, Color color)
        {
            using (var pen = new Pen(color, 2.8f))
            {
                g.DrawEllipse(pen, 4, 4, 24, 24);
            }
            using (var fill = new SolidBrush(color))
            {
                g.FillRectangle(fill, 11.5f, 10.5f, 3.2f, 11f);
                g.FillRectangle(fill, 17.3f, 10.5f, 3.2f, 11f);
            }
        }

        private static void DrawWarning(Graphics g)
        {
            var tri = new[]
            {
                new PointF(16f, 4f),
                new PointF(29f, 27f),
                new PointF(3f, 27f)
            };
            using (var fill = new SolidBrush(Color.FromArgb(245, 158, 11)))
            using (var border = new Pen(Color.FromArgb(217, 119, 6), 1.5f) { LineJoin = LineJoin.Round })
            {
                g.FillPolygon(fill, tri);
                g.DrawPolygon(border, tri);
            }
            using (var pen = new Pen(Color.FromArgb(24, 24, 27), 3.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, 16f, 12f, 16f, 19f);
            }
            using (var dot = new SolidBrush(Color.FromArgb(24, 24, 27)))
            {
                g.FillEllipse(dot, 14.3f, 21.8f, 3.4f, 3.4f);
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);
    }
}
