using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace NekoBridge.Windows.DragDrop;

// Visual only. Windows retains its real, possibly skinned/animated pointer.
internal sealed class NativeDragFeedback : Form
{
    internal const string WindowTitle="NekoBridge native drag feedback";
    internal int ItemCount { get; private set; }
    private readonly Bitmap artwork;
    private IntPtr surface,bitmap,previousBitmap,cursorHandle;
    private Rectangle cursorShape;
    private int renderedDpi;
    private Size imageSize;
    private Rectangle paintedBounds;

    internal NativeDragFeedback(int itemCount)
    {
        if(itemCount<1)throw new ArgumentOutOfRangeException(nameof(itemCount));
        ItemCount=itemCount;
        using var stream=typeof(NativeDragFeedback).Assembly.GetManifestResourceStream("NekoBridge.DragFileStack.png")
            ??throw new InvalidDataException("缺少拖放图标素材。");
        using var image=Image.FromStream(stream);
        artwork=new Bitmap(image);
        Text=WindowTitle;FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;TopMost=true;
    }
    internal void Warm(){_ = Handle;if(renderedDpi!=DeviceDpi)PrepareSurface();}
    internal void SetItemCount(int count)
    {
        if(count is < 1 or > 10000)throw new ArgumentOutOfRangeException(nameof(count));
        if(count==ItemCount)return;
        ItemCount=count;ReleaseSurface();
    }
    protected override bool ShowWithoutActivation=>true;
    protected override CreateParams CreateParams
    {
        get{var value=base.CreateParams;value.ExStyle|=0x08000000|0x00080000|0x00000080|0x00000020;return value;}
    }
    internal void Follow(int x,int y)
    {
        var info=new CursorInfo{Size=Marshal.SizeOf<CursorInfo>()};
        if(!GetCursorInfo(ref info))throw new Win32Exception();
        if(info.Cursor!=cursorHandle)
        {
            cursorShape=info.Cursor==IntPtr.Zero?new Rectangle(0,0,1,1):ReadCursorShape(info.Cursor);
            cursorHandle=info.Cursor;
        }
        var pointer=new Rectangle(x+cursorShape.X,y+cursorShape.Y,Math.Max(1,cursorShape.Width),Math.Max(1,cursorShape.Height));
        if(renderedDpi!=DeviceDpi)PrepareSurface();
        Bounds=Place(new Point(x,y),pointer,Screen.FromPoint(new Point(x,y)).Bounds,DeviceDpi,paintedBounds);
        if(!Visible)Show();
        if(renderedDpi!=DeviceDpi)
        {
            PrepareSurface();
            Bounds=Place(new Point(x,y),pointer,Screen.FromPoint(new Point(x,y)).Bounds,DeviceDpi,paintedBounds);
        }
        var destination=Location;var origin=Point.Empty;
        var blend=new Blend{Alpha=255,Format=1};
        if(!UpdateLayeredWindow(Handle,IntPtr.Zero,ref destination,ref imageSize,surface,ref origin,0,ref blend,2))
            throw new Win32Exception();
        if(!SetWindowPos(Handle,new IntPtr(-1),0,0,0,0,0x0013))throw new Win32Exception();
    }
    internal static Rectangle Place(Point tip,Rectangle pointer,Rectangle screen,int dpi,Rectangle? painted=null)
    {
        int width=(int)Math.Round(74.4*dpi/96),height=(int)Math.Round(67.2*dpi/96),gap=Math.Max(1,(int)Math.Round(2d*dpi/96));
        var visible=painted??new Rectangle(0,0,width,height);
        int left=tip.X+(int)Math.Round(8d*dpi/96)-visible.Right;
        int top=Math.Min(tip.Y,pointer.Top)-visible.Bottom-gap;
        if(left<screen.Left)left=pointer.Right+gap;
        if(top<screen.Top)top=pointer.Bottom+gap;
        left=Math.Clamp(left,screen.Left,Math.Max(screen.Left,screen.Right-width));
        top=Math.Clamp(top,screen.Top,Math.Max(screen.Top,screen.Bottom-height));
        return new Rectangle(left,top,width,height);
    }
    internal Bitmap Render(int dpi)
    {
        var size=Place(Point.Empty,Rectangle.Empty,new Rectangle(-1000,-1000,2000,2000),dpi).Size;
        var image=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppPArgb);
        using var graphics=Graphics.FromImage(image);
        graphics.InterpolationMode=InterpolationMode.HighQualityBicubic;
        graphics.SmoothingMode=SmoothingMode.AntiAlias;
        graphics.DrawImage(artwork,new Rectangle(Point.Empty,size));
        if(ItemCount>1)
        {
            graphics.ScaleTransform(size.Width/80f,size.Height/74f);
            string text=ItemCount.ToString(CultureInfo.InvariantCulture);
            using var font=new Font("Segoe UI",10.5f,FontStyle.Bold,GraphicsUnit.Pixel);
            float width=Math.Max(18,graphics.MeasureString(text,font).Width+8);
            var rect=new RectangleF(72-width,53,width,18);
            using var path=new GraphicsPath();
            path.AddArc(rect.X,rect.Y,18,18,90,180);path.AddArc(rect.Right-18,rect.Y,18,18,270,180);path.CloseFigure();
            using var fill=new SolidBrush(Color.FromArgb(175,220,60));
            using var border=new Pen(Color.FromArgb(255,253,248),1.5f);
            graphics.FillPath(fill,path);graphics.DrawPath(border,path);
            using var ink=new SolidBrush(Color.FromArgb(49,71,11));
            using var format=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center};
            graphics.DrawString(text,font,ink,rect,format);
        }
        return image;
    }
    internal static Rectangle VisibleBounds(Bitmap image)
    {
        int left=image.Width,top=image.Height,right=0,bottom=0;
        for(int y=0;y<image.Height;y++)for(int x=0;x<image.Width;x++)
        {
            if(image.GetPixel(x,y).A<32)continue;
            left=Math.Min(left,x);top=Math.Min(top,y);right=Math.Max(right,x+1);bottom=Math.Max(bottom,y+1);
        }
        return Rectangle.FromLTRB(left,top,right,bottom);
    }
    private void PrepareSurface()
    {
        ReleaseSurface();
        using var image=Render(DeviceDpi);
        imageSize=image.Size;
        paintedBounds=VisibleBounds(image);
        surface=CreateCompatibleDC(IntPtr.Zero);
        if(surface==IntPtr.Zero)throw new Win32Exception();
        bitmap=image.GetHbitmap(Color.FromArgb(0));
        previousBitmap=SelectObject(surface,bitmap);
        if(previousBitmap==IntPtr.Zero||previousBitmap==new IntPtr(-1))throw new Win32Exception();
        renderedDpi=DeviceDpi;
    }
    internal static Rectangle ReadCursorShape(IntPtr cursor)
    {
        if(!GetIconInfo(cursor,out var icon))throw new Win32Exception();
        try
        {
            IntPtr image=icon.Color!=IntPtr.Zero?icon.Color:icon.Mask;
            if(GetObject(image,Marshal.SizeOf<NativeBitmap>(),out var data)==0)throw new Win32Exception();
            return new Rectangle(-checked((int)icon.X),-checked((int)icon.Y),data.Width,icon.Color!=IntPtr.Zero?data.Height:data.Height/2);
        }
        finally{if(icon.Color!=IntPtr.Zero)DeleteObject(icon.Color);if(icon.Mask!=IntPtr.Zero)DeleteObject(icon.Mask);}
    }
    private void ReleaseSurface()
    {
        if(surface!=IntPtr.Zero&&previousBitmap!=IntPtr.Zero&&previousBitmap!=new IntPtr(-1))SelectObject(surface,previousBitmap);
        if(bitmap!=IntPtr.Zero)DeleteObject(bitmap);
        if(surface!=IntPtr.Zero)DeleteDC(surface);
        surface=bitmap=previousBitmap=IntPtr.Zero;renderedDpi=0;
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing){ReleaseSurface();artwork.Dispose();}
        base.Dispose(disposing);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Blend{internal byte Operation,Flags,Alpha,Format;}
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo{internal int Size,Flags;internal IntPtr Cursor;internal Point Position;}
    [StructLayout(LayoutKind.Sequential)] private struct IconInfo{internal int IsIcon;internal uint X,Y;internal IntPtr Mask,Color;}
    [StructLayout(LayoutKind.Sequential)] private struct NativeBitmap{internal int Type,Width,Height,WidthBytes;internal ushort Planes,BitsPixel;internal IntPtr Bits;}
    [DllImport("user32.dll",SetLastError=true)] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool GetIconInfo(IntPtr cursor,out IconInfo info);
    [DllImport("gdi32.dll",EntryPoint="GetObjectW",SetLastError=true)] private static extern int GetObject(IntPtr handle,int size,out NativeBitmap bitmap);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern IntPtr SelectObject(IntPtr dc,IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UpdateLayeredWindow(IntPtr window,IntPtr target,ref Point position,ref Size size,IntPtr source,ref Point origin,uint key,ref Blend blend,uint flags);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
}
