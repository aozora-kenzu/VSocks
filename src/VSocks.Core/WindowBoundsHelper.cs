namespace VSocks.Core;

// Representasi persegi layar monitor (pixel) tanpa ketergantungan UI agar mudah diuji unit.
public readonly record struct ScreenBounds(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

// Validasi posisi & ukuran jendela terhadap daftar monitor aktif agar tidak muncul di luar layar.
public static class WindowBoundsHelper
{
    private const int MinVisibleWidth = 140;
    private const int MinVisibleHeight = 60;
    private const int MinTitleBarMargin = 40;

    public static (int X, int Y, double Width, double Height) ClampToScreens(
        WindowState state,
        double minWidth,
        double minHeight,
        IReadOnlyList<ScreenBounds> screens,
        ScreenBounds? primary = null)
    {
        var width = IsFinite(state.Width) ? Math.Max(minWidth, state.Width) : Math.Max(minWidth, 1180);
        var height = IsFinite(state.Height) ? Math.Max(minHeight, state.Height) : Math.Max(minHeight, 760);

        if (screens.Count == 0)
        {
            var fallbackX = IsFinite(state.X) ? (int)Math.Round(state.X) : 120;
            var fallbackY = IsFinite(state.Y) ? (int)Math.Round(state.Y) : 80;
            return (fallbackX, fallbackY, width, height);
        }

        var target = primary ?? screens[0];

        // Cek apakah posisi tersimpan masih terlihat cukup memadai di salah satu monitor aktif.
        if (IsFinite(state.X) && IsFinite(state.Y))
        {
            var x = (int)Math.Round(state.X);
            var y = (int)Math.Round(state.Y);
            var w = (int)Math.Round(width);
            var h = (int)Math.Round(height);

            foreach (var screen in screens)
            {
                if (IsVisibleOnScreen(x, y, w, h, screen))
                {
                    var clampedW = Math.Min(width, Math.Max(minWidth, screen.Width));
                    var clampedH = Math.Min(height, Math.Max(minHeight, screen.Height));
                    return (x, y, clampedW, clampedH);
                }
            }
        }

        // Di luar semua monitor aktif: pusatkan dan sesuaikan ukuran terhadap monitor utama.
        var safeW = Math.Min(width, Math.Max(minWidth, target.Width));
        var safeH = Math.Min(height, Math.Max(minHeight, target.Height));
        var centeredX = target.X + Math.Max(0, (int)Math.Round((target.Width - safeW) / 2.0));
        var centeredY = target.Y + Math.Max(0, (int)Math.Round((target.Height - safeH) / 2.0));
        return (centeredX, centeredY, safeW, safeH);
    }

    private static bool IsVisibleOnScreen(int x, int y, int width, int height, ScreenBounds screen)
    {
        var overlapW = Math.Min(x + width, screen.Right) - Math.Max(x, screen.X);
        var overlapH = Math.Min(y + height, screen.Bottom) - Math.Max(y, screen.Y);
        var titleBarAccessible = y >= screen.Y - 8 && y <= screen.Bottom - MinTitleBarMargin;
        return overlapW >= MinVisibleWidth && overlapH >= MinVisibleHeight && titleBarAccessible;
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
}
