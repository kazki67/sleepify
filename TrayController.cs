using System.Drawing;
using System.Windows.Forms;

namespace SleepTimer;

internal sealed class TrayController : IDisposable
{
    private readonly ContextMenuStrip menu = new();
    private readonly NotifyIcon icon;
    private readonly Icon artwork;
    private readonly ToolStripItem cancelTimer;

    public TrayController(Action show, Action turnOffScreen, Action cancel, Action exit)
    {
        menu.Items.Add("Show", null, (_, _) => show());
        menu.Items.Add("Screen Off", null, (_, _) => turnOffScreen());
        cancelTimer = menu.Items.Add("Cancel Timer", null, (_, _) => cancel());
        cancelTimer.Enabled = false;
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());

        var iconUri = new Uri("/SleepTimerV2;component/Assets/bun.ico", UriKind.Relative);
        using var iconStream = System.Windows.Application.GetResourceStream(iconUri).Stream;
        using var sourceIcon = new Icon(iconStream);
        artwork = (Icon)sourceIcon.Clone();
        icon = new NotifyIcon
        {
            Text = "Sleepify",
            Icon = artwork,
            ContextMenuStrip = menu,
            Visible = true
        };
        icon.DoubleClick += (_, _) => show();
        icon.BalloonTipClicked += (_, _) => show();
    }

    public void SetTimerStatus(string text, bool canCancel)
    {
        if (icon.Text != text)
            icon.Text = text;

        cancelTimer.Enabled = canCancel;
    }

    public void Notify(string message) =>
        icon.ShowBalloonTip(5000, "Sleepify", message, ToolTipIcon.Info);

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        artwork.Dispose();
        menu.Dispose();
    }
}
