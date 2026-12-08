using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using NekoBridge.Windows.DragDrop;
using Forms=System.Windows.Forms;

internal static class FeedbackVisualSmoke
{
    internal static void CheckPlacement()
    {
        var screen=new Rectangle(0,0,1920,1080);
        Check(new Rectangle(400,250,64,64),screen,96,new Rectangle(476,262,64,64));
        Check(new Rectangle(1880,250,40,64),screen,96,new Rectangle(1804,262,64,64));
        Check(new Rectangle(400,1040,64,40),screen,96,new Rectangle(476,964,64,64));
        Check(new Rectangle(1880,1040,40,40),screen,96,new Rectangle(1804,964,64,64));
        Check(new Rectangle(-8,-8,64,64),screen,96,new Rectangle(68,4,64,64));
        Check(new Rectangle(-1800,300,64,64),new Rectangle(-1920,0,1920,1080),96,new Rectangle(-1724,312,64,64));
        Check(new Rectangle(400,300,256,256),screen,96,new Rectangle(668,312,64,64));
        Check(new Rectangle(600,450,192,192),screen,144,new Rectangle(810,468,96,96));
        Console.WriteLine("PASS marker stays beside the pointer, flips at edges, and keeps its size with enlarged pointers and DPI");
        static void Check(Rectangle pointer,Rectangle screen,int dpi,Rectangle expected)
        {
            var actual=NativeDragFeedback.Place(pointer,screen,dpi);
            if(actual!=expected||!screen.Contains(actual)||actual.IntersectsWith(pointer))
                throw new IOException($"Feedback placement mismatch: {actual}, expected {expected}, pointer {pointer}");
        }
    }
    internal static void Capture(string name,int x,int y,bool whiteBackground=false)
    {
        nint window=FindWindow(null,NativeDragFeedback.WindowTitle);
        long deadline=Environment.TickCount64+1000;
        while(window==0&&Environment.TickCount64<deadline)
        {Thread.Sleep(10);window=FindWindow(null,NativeDragFeedback.WindowTitle);}
        if(window==0||!GetWindowRect(window,out var frame))throw new IOException("Native feedback window is missing");
        int extent=frame.Right-frame.Left;
        if(extent<64||frame.Bottom-frame.Top!=extent)throw new IOException("Feedback outline is too small");
        var crop=Rectangle.FromLTRB(Math.Min(x-32,frame.Left-12),Math.Min(y-32,frame.Top-12),
            Math.Max(x+extent+16,frame.Right+16),Math.Max(y+extent+16,frame.Bottom+16));
        Thread.Sleep(80); // Let the compositor present the already-painted layered window.
        using var bitmap=new Bitmap(crop.Width,crop.Height);
        using var graphics=Graphics.FromImage(bitmap);
        nint source=GetDC(0),target=graphics.GetHdc();
        try
        {
            if(!BitBlt(target,0,0,crop.Width,crop.Height,source,crop.X,crop.Y,0x40CC0020))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally{graphics.ReleaseHdc(target);ReleaseDC(0,source);}
        if(whiteBackground)
        {
            int visible=0;
            for(int row=frame.Top;row<frame.Bottom;row++)
            for(int column=frame.Left;column<frame.Right;column++)
                if(bitmap.GetPixel(column-crop.Left,row-crop.Top).GetBrightness()<0.3f)visible++;
            if(visible<extent/2)throw new IOException("Outline exists but is not visible on the captured screen");
        }
        // Screen capture omits the hardware pointer. Composite an enlarged native
        // pointer as large as the frame to inspect the requested occlusion case.
        Forms.Cursors.Arrow.DrawStretched(graphics,new Rectangle(x-crop.Left,y-crop.Top,extent,extent));
        string directory=Path.Combine(Environment.CurrentDirectory,".tools","drag-feedback-visuals");
        Directory.CreateDirectory(directory);bitmap.Save(Path.Combine(directory,name+".png"));
        Console.WriteLine($"PASS captured visible {extent}x{extent} outline: {name}");
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect{internal int Left,Top,Right,Bottom;}
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint FindWindow(string? className,string title);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window,out Rect rectangle);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window,nint dc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern bool BitBlt(nint target,int x,int y,int width,int height,nint source,int sourceX,int sourceY,uint operation);
}
