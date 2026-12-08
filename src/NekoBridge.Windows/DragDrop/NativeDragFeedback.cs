using System.Drawing;
using System.Windows.Forms;

namespace NekoBridge.Windows.DragDrop;

// Reuse the OLE cursor from this STA, rather than designing another drag image.
// A hidden OLE source does not own the foreground window's visible cursor.
internal sealed class NativeDragFeedback : Form
{
    internal const string WindowTitle="NekoBridge native drag feedback";
    private Cursor? image;
    internal NativeDragFeedback()
    {
        Text=WindowTitle;
        FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;TopMost=true;
        BackColor=TransparencyKey=Color.Magenta;DoubleBuffered=true;
    }
    protected override bool ShowWithoutActivation=>true;
    protected override CreateParams CreateParams
    {
        get{var value=base.CreateParams;value.ExStyle|=0x08000000|0x00000080|0x00000020;return value;}
    }
    internal void Follow(int x,int y)
    {
        image=Cursor.Current;
        if(image==null)return;
        Bounds=new Rectangle(new Point(x-image.HotSpot.X,y-image.HotSpot.Y),image.Size);
        if(!Visible)Show();
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        image?.Draw(e.Graphics,ClientRectangle);
    }
}
