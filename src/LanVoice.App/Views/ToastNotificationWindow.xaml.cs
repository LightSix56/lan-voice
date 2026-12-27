using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace LanVoice.App.Views;

/// <summary>
/// Discord-style non-activating toast popup in the bottom-right corner of the work area.
/// Does not steal focus from games or other active windows.
/// </summary>
public partial class ToastNotificationWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly Action? _onClicked;
    private readonly DispatcherTimer _closeTimer;

    public ToastNotificationWindow(
        string senderName,
        string initials,
        Brush avatarBg,
        ImageSource? avatarImage,
        string body,
        Action? onClicked)
    {
        InitializeComponent();
        _onClicked = onClicked;

        SenderName.Text = senderName;
        AvatarInitials.Text = initials;
        AvatarBg.Fill = avatarBg;
        if (avatarImage != null)
        {
            AvatarBrush.ImageSource = avatarImage;
            AvatarImageEllipse.Visibility = Visibility.Visible;
        }
        MessageBody.Text = body;

        SourceInitialized += (_, _) => ApplyNoActivateStyle();

        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer.Stop();
            Close();
        };
        Loaded += (_, _) => _closeTimer.Start();
        MouseEnter += (_, _) => _closeTimer.Stop();
        MouseLeave += (_, _) => _closeTimer.Start();
    }

    private void ApplyNoActivateStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    private void Toast_Click(object sender, MouseButtonEventArgs e)
    {
        _closeTimer.Stop();
        Close();
        _onClicked?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _closeTimer.Stop();
        Close();
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
}

public sealed class ToastNotificationManager
{
    private readonly List<ToastNotificationWindow> _active = [];

    public void Show(string senderName, string initials, Brush avatarBg, ImageSource? avatarImage, string body, Action? onClicked)
    {
        try
        {
            if (_active.Count >= 3)
                _active[0].Close();

            var toast = new ToastNotificationWindow(senderName, initials, avatarBg, avatarImage, body, onClicked);
            _active.Add(toast);
            toast.Closed += (_, _) =>
            {
                _active.Remove(toast);
                RepositionAll();
            };
            toast.Loaded += (_, _) => RepositionAll();
            toast.Show();
            RepositionAll();
        }
        catch
        {
            // Never crash on toast display in headless/test environments.
        }
    }

    public void CloseAll()
    {
        foreach (var t in _active.ToList())
        {
            try { t.Close(); } catch { }
        }
        _active.Clear();
    }

    private void RepositionAll()
    {
        var wa = SystemParameters.WorkArea;
        double bottom = wa.Bottom - 10;
        for (int i = _active.Count - 1; i >= 0; i--)
        {
            var t = _active[i];
            double h = t.ActualHeight > 0 ? t.ActualHeight : 82;
            t.Left = wa.Right - t.Width - 10;
            t.Top = bottom - h;
            bottom -= h + 4;
        }
    }
}
