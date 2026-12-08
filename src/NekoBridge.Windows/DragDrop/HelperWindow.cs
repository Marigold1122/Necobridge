using System;
using System.Drawing;
using System.Windows.Forms;

namespace NekoBridge.Windows.DragDrop;

internal class HelperWindow : Form
{
    internal const uint ReleaseMessage = 0x8001;
    private readonly Action? release;
    internal HelperWindow(Action? release = null)
    {
        this.release = release;
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual; Size = new Size(8, 8);
        TopMost = true; Opacity = 0.01;
    }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { CreateParams value = base.CreateParams; value.ExStyle |= 0x08000000 | 0x00000080; return value; }
    }
    protected override void WndProc(ref Message message)
    {
        if (message.Msg == ReleaseMessage) { release?.Invoke(); return; }
        if (message.Msg == 0x21) { message.Result = new IntPtr(3); return; } // MA_NOACTIVATE
        base.WndProc(ref message);
    }
}
