using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace NekoBridge.Windows.DragDrop;

// Display a native focus outline only. Windows keeps the user's actual pointer.
internal sealed class NativeDragFeedback : Form
{
    internal const string WindowTitle="NekoBridge native drag feedback";
    private readonly int pointerExtent;
    internal NativeDragFeedback()
    {
        Text=WindowTitle;
        FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;TopMost=true;
        BackColor=TransparencyKey=Color.Magenta;DoubleBuffered=true;
        using var preferences=Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
        pointerExtent=preferences?.GetValue("CursorBaseSize") is int size&&size is >=16 and <=256
            ?size:SystemInformation.CursorSize.Height;
    }
    protected override bool ShowWithoutActivation=>true;
    protected override CreateParams CreateParams
    {
        get{var value=base.CreateParams;value.ExStyle|=0x08000000|0x00000080|0x00000020;return value;}
    }
    internal void Follow(int x,int y)
    {
        int extent=System.Math.Max(64,pointerExtent)*DeviceDpi/96;
        int gap=16*DeviceDpi/96;
        var screen=Screen.FromPoint(new Point(x,y)).Bounds;
        int left=System.Math.Clamp(x+gap,screen.Left,System.Math.Max(screen.Left,screen.Right-extent));
        int top=y+pointerExtent*DeviceDpi/96+gap;
        if(top+extent>screen.Bottom)top=y-gap-extent;
        top=System.Math.Clamp(top,screen.Top,System.Math.Max(screen.Top,screen.Bottom-extent));
        Bounds=new Rectangle(left,top,extent,extent);
        if(!Visible)Show();
        if(!SetWindowPos(Handle,new System.IntPtr(-1),0,0,0,0,0x0013))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        ControlPaint.DrawFocusRectangle(e.Graphics,new Rectangle(1,1,ClientSize.Width-2,ClientSize.Height-2),Color.Black,Color.White);
    }
    [DllImport("user32.dll",SetLastError=true)] private static extern bool SetWindowPos(System.IntPtr window,System.IntPtr after,int x,int y,int width,int height,uint flags);
}
