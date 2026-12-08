using System;
using NekoBridge.Core;

internal static class GestureStateSmoke
{
    internal static void Check()
    {
        Guid source=Guid.NewGuid(),controller=Guid.NewGuid(),other=Guid.NewGuid(),third=Guid.NewGuid();
        var gesture=new FileDragGesture(Guid.NewGuid(),controller,source);
        if(gesture.FilesIdentified||!gesture.ConfirmFiles()||!gesture.FilesIdentified)
            throw new Exception("File observation did not preserve explicit Windows identification");
        Guid old=Guid.NewGuid(),latest=Guid.NewGuid();
        gesture.Enter(other,old);
        gesture.ReturnToSource();
        gesture.Enter(other,latest);
        if(gesture.HoverEpoch!=3||gesture.SourceId!=source||gesture.Ready(old)||!gesture.Ready(latest))
            throw new Exception("A late hover acknowledgement changed the current entry");
        if(gesture.Release(other)!=FileDragRelease.Remote||gesture.Release(third)!=FileDragRelease.Duplicate
            ||gesture.FinalPeerId!=other||gesture.Enter(third,Guid.NewGuid())||gesture.Ready(latest))
            throw new Exception("Release did not freeze one final target");
        var early=new FileDragGesture(Guid.NewGuid(),controller,source);
        Guid pending=Guid.NewGuid();early.Enter(other,pending);
        if(early.Release(other)!=FileDragRelease.Unavailable||early.Ready(pending))
            throw new Exception("A late startup acknowledgement enabled an already released drop");
        if(early.ConfirmFiles()||early.FilesIdentified)throw new Exception("Late file identification revived a released ordinary gesture");
        var returning=new FileDragGesture(Guid.NewGuid(),controller,source);
        returning.Enter(other,Guid.NewGuid());returning.ReturnToSource();
        if(returning.Release(source)!=FileDragRelease.Source)
            throw new Exception("Returning to the source required remote readiness");
        Console.WriteLine("PASS one fixed source, monotonic hover epochs, stale acknowledgements, early release and immutable final target");
    }
}
