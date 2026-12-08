using System;
using System.IO;

namespace NekoBridge.Windows.DragDrop;

// An observation ending without Windows supplying file data is a normal held
// button gesture. Keep it distinct from unreadable files and transport failure.
internal sealed class NoFileDragException(Exception? inner=null) : IOException("Windows 未识别到文件拖动。",inner);
