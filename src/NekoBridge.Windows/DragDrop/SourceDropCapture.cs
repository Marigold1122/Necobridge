using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using NekoBridge.Windows.Input;

namespace NekoBridge.Windows.DragDrop;

// Source-side OLE capture owns only the transient desktop window. It does not
// prepare network offers or read file contents, and must live on an OLE STA.
internal sealed class SourceDropCapture : HelperWindow
{
    private readonly TaskCompletionSource<IReadOnlyList<string>> files = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<IReadOnlyList<string>> Files => files.Task;
    internal event Action? FilesReady;

    internal SourceDropCapture()
    {
        AllowDrop = true;
        DragEnter += OnDragEnter;
    }

    internal void ShowAt(int x, int y)
    {
        if (!NativeDragBridge.SystemLeftDown || !NativeMethods.GetCursorPos(out var pointer)
            || Math.Abs((long)pointer.X - x) >= 8 || Math.Abs((long)pointer.Y - y) >= 8)
            throw new IOException("拖放光标已离开来源位置。");
        x = pointer.X;
        y = pointer.Y;
        Location = new Point(x - 3, y - 3);
        Show();
        // Force an OLE hit-test even when the pointer is pinned at the edge.
        NativeMethods.MoveCursor(x, y > SystemInformation.VirtualScreen.Top ? y - 2 : y + 2);
    }

    private void OnDragEnter(object? sender, DragEventArgs args)
    {
        args.Effect = DragDropEffects.None;
        try
        {
            if (files.Task.IsCompleted || args.Data?.GetDataPresent(DataFormats.FileDrop) != true) return;
            if (args.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
            if (paths.Length > 10000) throw new IOException("一次最多拖放 10000 个项目。");
            var valid = new List<string>(paths.Length);
            foreach (string path in paths)
            {
                if (!Path.IsPathFullyQualified(path) || (!File.Exists(path) && !Directory.Exists(path)))
                    throw new IOException("拖放来源包含不可访问的文件路径。");
                valid.Add(path);
            }
            if(files.TrySetResult(valid.AsReadOnly()))FilesReady?.Invoke();
        }
        catch (Exception ex) { files.TrySetException(ex); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) files.TrySetCanceled();
        base.Dispose(disposing);
    }
}
