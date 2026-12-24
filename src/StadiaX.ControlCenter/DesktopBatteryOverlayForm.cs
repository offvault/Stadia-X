using System.Runtime.InteropServices;

namespace StadiaX.ControlCenter;

internal sealed class DesktopBatteryOverlayForm : Form
{
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WmDisplayChange = 0x007E;
    private const uint SwpNoActivate = 0x0010;
    private const TextFormatFlags TextFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
    private static readonly IntPtr HwndTopmost = new(-1);
    private string[] _lines = [];
    private int _lineHeight;

    internal DesktopBatteryOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Font = new Font("Segoe UI", 7, FontStyle.Bold);
        BackColor = Color.FromArgb(8, 18, 30);
        ForeColor = Color.White;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExToolWindow | WsExNoActivate;
            return parameters;
        }
    }

    internal void ShowAtDesktopTopRight(string text, bool critical)
    {
        _lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Opacity = critical ? 0.58 : 0.44;
        ForeColor = critical ? Color.FromArgb(255, 78, 78) : Color.White;
        PositionBadge();

        if (!Visible)
        {
            Show();
        }
        Invalidate();
    }

    private void PositionBadge()
    {
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens.First()).WorkingArea;
        if (!IsHandleCreated)
        {
            Location = area.Location;
        }

        using var graphics = CreateGraphics();
        var (size, lineHeight) = MeasureBadge(graphics, Font, _lines, DeviceDpi);
        _lineHeight = lineHeight;
        ClientSize = size;

        using var path = UiTheme.RoundedPath(ClientRectangle, ScalePixels(9, DeviceDpi));
        var previousRegion = Region;
        Region = new Region(path);
        previousRegion?.Dispose();

        var margin = ScalePixels(10, DeviceDpi);
        SetWindowPos(
            Handle,
            HwndTopmost,
            area.Right - Width - margin,
            area.Top + margin,
            Width,
            Height,
            SwpNoActivate);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var y = (ClientSize.Height - _lineHeight * _lines.Length) / 2;
        foreach (var line in _lines)
        {
            TextRenderer.DrawText(e.Graphics, line, Font, new Rectangle(0, y, ClientSize.Width, _lineHeight),
                ForeColor, TextFlags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            y += _lineHeight;
        }
    }

    private static (Size Size, int LineHeight) MeasureBadge(Graphics graphics, Font font, string[] lines, int dpi)
    {
        var lineHeight = TextRenderer.MeasureText(graphics, "P1 100%", font, Size.Empty, TextFlags).Height;
        var width = lines
            .Select(line => TextRenderer.MeasureText(graphics, line, font, Size.Empty, TextFlags).Width)
            .DefaultIfEmpty(0)
            .Max();
        return (new Size(
            Math.Max(ScalePixels(54, dpi), width + ScalePixels(16, dpi)),
            Math.Max(ScalePixels(22, dpi), lineHeight * lines.Length + ScalePixels(6, dpi))), lineHeight);
    }

    private static int ScalePixels(int pixels, int dpi) => (int)Math.Round(pixels * dpi / (double)DisplayLayout.BaseDpi);

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        QueueBadgePosition();
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if (message.Msg == WmDisplayChange)
        {
            QueueBadgePosition();
        }
    }

    private void QueueBadgePosition()
    {
        if (Visible && IsHandleCreated)
        {
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && Visible)
                {
                    PositionBadge();
                    Invalidate();
                }
            }));
        }
    }

    internal static void RunLayoutSelfTest()
    {
        using var bitmap = new Bitmap(1, 1);
        using var graphics = Graphics.FromImage(bitmap);
        foreach (var dpi in new[] { 96, 120, 144, 192 })
        {
            using var font = new Font("Segoe UI", 7f * dpi / 72f, FontStyle.Bold, GraphicsUnit.Pixel);
            var one = MeasureBadge(graphics, font, ["P1 100%"], dpi);
            var two = MeasureBadge(graphics, font, ["P1 100%  P2 100%"], dpi);
            var four = MeasureBadge(graphics, font, ["P1 50%  P2 11%", "P3 100%  P4 100%"], dpi);
            if (two.Size.Width <= one.Size.Width || two.Size.Height != one.Size.Height ||
                four.Size.Width < two.Size.Width || four.Size.Height <= two.Size.Height)
            {
                throw new InvalidOperationException($"Battery badge does not fit two or four controller labels at DPI {dpi}.");
            }
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);
}
