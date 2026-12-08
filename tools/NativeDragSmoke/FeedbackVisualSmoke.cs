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
        Check(new Point(400,250),new Rectangle(400,250,64,64),screen,96,new Rectangle(334,181,74,67));
        Check(new Point(1900,250),new Rectangle(1900,250,64,64),screen,96,new Rectangle(1834,181,74,67));
        Check(new Point(400,1040),new Rectangle(400,1040,64,40),screen,96,new Rectangle(334,971,74,67));
        Check(new Point(2,250),new Rectangle(2,250,64,64),screen,96,new Rectangle(68,181,74,67));
        Check(new Point(400,2),new Rectangle(400,2,64,64),screen,96,new Rectangle(334,68,74,67));
        Check(new Point(-1800,300),new Rectangle(-1800,300,64,64),new Rectangle(-1920,0,1920,1080),96,new Rectangle(-1866,231,74,67));
        Check(new Point(400,300),new Rectangle(368,270,256,256),screen,96,new Rectangle(334,201,74,67));
        Check(new Point(600,450),new Rectangle(600,450,192,192),screen,144,new Rectangle(500,346,112,101));
        using var single=new NativeDragFeedback(1);
        using var multiple=new NativeDragFeedback(3);
        using var singleImage=single.Render(96);
        using var multipleImage=multiple.Render(96);
        if(GreenPixels(multipleImage)<=GreenPixels(singleImage)+10)
            throw new IOException("Single item badge was visible or multiple item badge was missing");
        string output=Path.Combine(Environment.CurrentDirectory,".tools","drag-feedback-visuals");Directory.CreateDirectory(output);
        foreach(var rendered in new[]{singleImage,multipleImage})
        {
            var ink=NativeDragFeedback.VisibleBounds(rendered);
            var placed=NativeDragFeedback.Place(new Point(400,250),new Rectangle(400,250,32,32),screen,96,ink);
            if(placed.Top+ink.Bottom!=248||placed.Left+ink.Right!=408)throw new IOException("Visible artwork is not close to the cursor tip");
        }
        singleImage.Save(Path.Combine(output,"render-single.png"));multipleImage.Save(Path.Combine(output,"render-multiple.png"));
        foreach(int count in new[]{12,128,10000})
        {
            using var feedback=new NativeDragFeedback(count);using var image=feedback.Render(192);
            image.Save(Path.Combine(output,$"render-count-{count}.png"));
        }
        var cursor=NativeDragFeedback.ReadCursorShape(Forms.Cursors.Arrow.Handle);
        if(cursor.Width<=0||cursor.Height<=0||cursor.X>0||cursor.Y>0)throw new IOException("Actual cursor hotspot/size was not read");
        Console.WriteLine("PASS approved image, badge rule, original cursor metadata, DPI and tip placement at screen edges");
        static int GreenPixels(Bitmap image)
        {
            int count=0;
            for(int y=0;y<image.Height;y++)for(int x=0;x<image.Width;x++)
            {var color=image.GetPixel(x,y);if(color.A>100&&color.G>140&&color.R>80&&color.B<120)count++;}
            return count;
        }
        static void Check(Point tip,Rectangle pointer,Rectangle screen,int dpi,Rectangle expected)
        {
            var actual=NativeDragFeedback.Place(tip,pointer,screen,dpi);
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
        if(extent<70||frame.Bottom-frame.Top<60)throw new IOException("Feedback outline is too small");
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
            if(visible<100)throw new IOException("Outline exists but is not visible on the captured screen");
        }
        // Screen capture omits the hardware pointer; composite its actual skin and hotspot.
        var info=new CursorInfo{Size=Marshal.SizeOf<CursorInfo>()};
        if(!GetCursorInfo(ref info))throw new System.ComponentModel.Win32Exception();
        var shape=NativeDragFeedback.ReadCursorShape(info.Cursor);
        target=graphics.GetHdc();
        try{if(!DrawIconEx(target,x-crop.Left+shape.X,y-crop.Top+shape.Y,info.Cursor,shape.Width,shape.Height,0,0,3))throw new System.ComponentModel.Win32Exception();}
        finally{graphics.ReleaseHdc(target);}
        string directory=Path.Combine(Environment.CurrentDirectory,".tools","drag-feedback-visuals");
        Directory.CreateDirectory(directory);bitmap.Save(Path.Combine(directory,name+".png"));
        Console.WriteLine($"PASS captured visible {extent}x{frame.Bottom-frame.Top} branded file stack: {name}");
    }
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo{internal int Size,Flags;internal nint Cursor;internal Point Position;}
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool DrawIconEx(nint dc,int x,int y,nint icon,int width,int height,uint step,nint brush,uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct Rect{internal int Left,Top,Right,Bottom;}
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint FindWindow(string? className,string title);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window,out Rect rectangle);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window,nint dc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern bool BitBlt(nint target,int x,int y,int width,int height,nint source,int sourceX,int sourceY,uint operation);
}
