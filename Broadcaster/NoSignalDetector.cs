using System;
using System.Drawing;
using System.Windows.Forms;
using System.Runtime.InteropServices;

namespace Broadcaster
{
    /// <summary>
    /// Échantillonne l'écran affiché dans un Control (8x8 points) pour estimer si le
    /// contenu est globalement noir. Nécessaire car la carte de capture continue
    /// d'envoyer un flux actif rempli de noir en l'absence de signal HDMI — on ne peut
    /// pas détecter "pas de signal" côté Media Foundation sans toucher à la topologie,
    /// donc on observe le résultat final affiché à l'écran, en périphérie.
    /// </summary>
    internal static class ScreenDarknessSampler
    {
        private const int BrightnessThreshold = 14;
        private const double DarkFractionRequired = 0.95;
        private const int GridSize = 8; // 8x8 = 64 points, sur tout l'écran

        /// <summary>
        /// Deux modes distincts : grille complète (précise, capte un logo centré) quand rien
        /// ne recouvre le panel ; bordure seule (évite l'auto-observation) quand l'overlay
        /// "pas de signal" est déjà affiché par-dessus.
        /// </summary>
        public static bool IsControlDark(Control target, bool overlayCurrentlyVisible, int borderThickness = 8)
        {
            if (!target.IsHandleCreated) return false;

            return overlayCurrentlyVisible
                ? IsBorderDark(target, borderThickness)
                : IsFullGridDark(target);
        }

        private const uint SrcCopy = 0x00CC0020;
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool StretchBlt(IntPtr dest, int xDest, int yDest,
            int wDest, int hDest, IntPtr src, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

        // Read a small nearest-neighbour desktop sample instead of allocating
        // a full 1080p/4K bitmap. A failed read is ignored by CheckOnce().
        private static void SampleRegion(IntPtr desktop, Rectangle region,
            int pointsX, int pointsY, ref int darkCount, ref int totalCount)
        {
            using (var snapshot = new Bitmap(pointsX, pointsY))
            {
                using (var graphics = Graphics.FromImage(snapshot))
                {
                    IntPtr dest = graphics.GetHdc();
                    try
                    {
                        SetStretchBltMode(dest, 3); // COLORONCOLOR
                        if (!StretchBlt(dest, 0, 0, pointsX, pointsY, desktop,
                            region.X, region.Y, region.Width, region.Height, SrcCopy))
                            throw new InvalidOperationException("Desktop sample unavailable.");
                    }
                    finally { graphics.ReleaseHdc(dest); }
                }
                for (int x = 0; x < pointsX; x++)
                for (int y = 0; y < pointsY; y++)
                {
                    Color pixel = snapshot.GetPixel(x, y);
                    totalCount++;
                    if ((pixel.R + pixel.G + pixel.B) / 3 <= BrightnessThreshold)
                        darkCount++;
                }
            }
        }

        private static bool IsFullGridDark(Control target)
        {
            Size size = target.ClientSize;
            if (size.Width <= 0 || size.Height <= 0) return false;
            IntPtr desktop = GetDC(IntPtr.Zero);
            if (desktop == IntPtr.Zero) throw new InvalidOperationException("Desktop unavailable.");
            try
            {
                int dark = 0, total = 0;
                SampleRegion(desktop, new Rectangle(target.PointToScreen(Point.Empty), size),
                    GridSize, GridSize, ref dark, ref total);
                return total > 0 && (double)dark / total >= DarkFractionRequired;
            }
            finally { ReleaseDC(IntPtr.Zero, desktop); }
        }

        private static bool IsBorderDark(Control target, int borderThickness)
        {
            Size size = target.ClientSize;
            if (size.Width <= borderThickness * 2 || size.Height <= borderThickness * 2) return false;
            Point origin = target.PointToScreen(Point.Empty);
            IntPtr desktop = GetDC(IntPtr.Zero);
            if (desktop == IntPtr.Zero) throw new InvalidOperationException("Desktop unavailable.");
            try
            {
                int dark = 0, total = 0;
                SampleRegion(desktop, new Rectangle(origin.X, origin.Y, size.Width, borderThickness),
                    GridSize, 1, ref dark, ref total);
                SampleRegion(desktop, new Rectangle(origin.X, origin.Y + size.Height - borderThickness, size.Width, borderThickness),
                    GridSize, 1, ref dark, ref total);
                SampleRegion(desktop, new Rectangle(origin.X, origin.Y, borderThickness, size.Height),
                    1, GridSize, ref dark, ref total);
                SampleRegion(desktop, new Rectangle(origin.X + size.Width - borderThickness, origin.Y, borderThickness, size.Height),
                    1, GridSize, ref dark, ref total);
                return total > 0 && (double)dark / total >= DarkFractionRequired;
            }
            finally { ReleaseDC(IntPtr.Zero, desktop); }
        }

    }

    /// <summary>
    /// Machine à état : compte les vérifications sombres consécutives, et ne signale
    /// "plus de signal" qu'après le délai demandé (évite de réagir à un simple fondu noir
    /// entre deux scènes). Le vrai échantillonnage de pixels est délégué à l'extérieur
    /// (via isDarkNow) pour que ce détecteur reste indépendant de comment on capture.
    /// </summary>
    public class NoSignalDetector : IDisposable
    {
        private readonly Timer _timer;
        private readonly Func<bool> _isDarkNow;
        private readonly int _requiredDarkTicks;
        private int _consecutiveDarkTicks;
        private bool _isShowingNoSignal;

        public event Action<bool> NoSignalStateChanged; // true = plus de signal, false = signal revenu

        public NoSignalDetector(Func<bool> isDarkNow, TimeSpan checkInterval, TimeSpan delayBeforeTrigger)
        {
            _isDarkNow = isDarkNow;
            _requiredDarkTicks = Math.Max(1, (int)(delayBeforeTrigger.TotalMilliseconds / checkInterval.TotalMilliseconds));

            _timer = new Timer { Interval = (int)checkInterval.TotalMilliseconds };
            _timer.Tick += (s, e) => CheckOnce();
        }

        public void Start() => _timer.Start();

        public void Stop()
        {
            _timer.Stop();
            _consecutiveDarkTicks = 0;
            _isShowingNoSignal = false;
        }

        private void CheckOnce()
        {
            bool dark;
            try { dark = _isDarkNow(); }
            catch { return; } // capture d'écran indisponible ponctuellement (ex : minimisé) : on ignore ce tick

            if (dark)
            {
                _consecutiveDarkTicks++;
                if (_consecutiveDarkTicks == _requiredDarkTicks && !_isShowingNoSignal)
                {
                    _isShowingNoSignal = true;
                    NoSignalStateChanged?.Invoke(true);
                }
            }
            else
            {
                _consecutiveDarkTicks = 0;
                if (_isShowingNoSignal)
                {
                    _isShowingNoSignal = false;
                    NoSignalStateChanged?.Invoke(false);
                }
            }
        }

        public void Dispose()
        {
            _timer.Stop();
            _timer.Dispose();
        }
    }
}