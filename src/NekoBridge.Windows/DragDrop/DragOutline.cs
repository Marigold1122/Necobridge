using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace NekoBridge.Windows.DragDrop;

// Owned by one native hover, on its OLE STA. Visual only: no focus, capture,
// input injection or drop handling. Kept away from the native hit-test point.
internal sealed class DragOutline : Form
{
    internal DragOutline()
    {
        FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;TopMost=true;
        BackColor=TransparencyKey=Color.Magenta;
        ClientSize=new Size(42,42);DoubleBuffered=true;
    }
    protected override bool ShowWithoutActivation=>true;
    protected override CreateParams CreateParams
    {
        get{var value=base.CreateParams;value.ExStyle|=0x08000000|0x00000080|0x00000020;return value;}
    }
    internal void Follow(int x,int y)
    {
        Location=new Point(x+16,y+18);
        if(!Visible)Show();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var border=new Pen(Color.White,3);
        e.Graphics.DrawRectangle(border,3,3,34,34);
        using var outline=new Pen(Color.FromArgb(45,90,160),1){DashStyle=DashStyle.Dash};
        e.Graphics.DrawRectangle(outline,3,3,34,34);
    }
}
