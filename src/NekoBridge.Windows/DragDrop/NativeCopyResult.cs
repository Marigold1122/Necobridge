namespace NekoBridge.Windows.DragDrop;

public sealed record NativeCopyResult(int HResult, uint Effect, bool Asynchronous)
{
    public bool Succeeded => HResult >= 0 && (Effect & 1) != 0;
}
