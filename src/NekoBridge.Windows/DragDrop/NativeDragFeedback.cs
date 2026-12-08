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
    private readonly Point pointerHotSpot;
    private readonly Size nativePointerSize;
    internal NativeDragFeedback()
    {
        Text=WindowTitle;
        FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;TopMost=true;
        BackColor=TransparencyKey=Color.Magenta;DoubleBuffered=true;
        using var preferences=Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
        pointerExtent=preferences?.GetValue("CursorBaseSize") is int size&&size is >=16 and <=256
            ?size:SystemInformation.CursorSize.Height;
        pointerHotSpot=Cursors.Arrow.HotSpot;
        nativePointerSize=Cursors.Arrow.Size;
    }
    protected override bool ShowWithoutActivation=>true;
    protected override CreateParams CreateParams
    {
        get{var value=base.CreateParams;value.ExStyle|=0x08000000|0x00000080|0x00000020;return value;}
    }
    internal void Follow(int x,int y)
    {
        int pointerPixels=pointerExtent*DeviceDpi/96;
        var pointer=new Rectangle(x-pointerHotSpot.X*pointerPixels/nativePointerSize.Width,
            y-pointerHotSpot.Y*pointerPixels/nativePointerSize.Height,pointerPixels,pointerPixels);
        var screen=Screen.FromPoint(new Point(x,y)).Bounds;
        Bounds=Place(pointer,screen,DeviceDpi);
        if(!Visible)Show();
        if(!SetWindowPos(Handle,new System.IntPtr(-1),0,0,0,0,0x0013))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        Invalidate();
    }
    internal static Rectangle Place(Rectangle pointer,Rectangle screen,int dpi)
    {
        int extent=64*dpi/96,gap=12*dpi/96;
        int left=pointer.Right+gap;
        if(left+extent>screen.Right)left=pointer.Left-gap-extent;
        int top=pointer.Top+gap;
        if(top+extent>screen.Bottom)top=pointer.Top-gap-extent;
        left=System.Math.Clamp(left,screen.Left,System.Math.Max(screen.Left,screen.Right-extent));
        top=System.Math.Clamp(top,screen.Top,System.Math.Max(screen.Top,screen.Bottom-extent));
        return new Rectangle(left,top,extent,extent);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        ControlPaint.DrawFocusRectangle(e.Graphics,new Rectangle(1,1,ClientSize.Width-2,ClientSize.Height-2),Color.Black,Color.White);
    }
    [DllImport("user32.dll",SetLastError=true)] private static extern bool SetWindowPos(System.IntPtr window,System.IntPtr after,int x,int y,int width,int height,uint flags);
}
