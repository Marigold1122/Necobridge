namespace NekoBridge.Core;

public sealed record FileDragHover(Guid SessionId, long Epoch, Guid PeerId, Guid OperationId, bool Ready = false);

public enum FileDragRelease { Duplicate, Source, Remote, Unavailable }

// A gesture has one immutable source. Hover readiness belongs to one entry,
// and release freezes that entry before any asynchronous drop work begins.
public sealed class FileDragGesture
{
    public Guid SessionId { get; }
    public Guid ControllerId { get; }
    public Guid SourceId { get; }
    public long HoverEpoch { get; private set; }
    public FileDragHover? Hover { get; private set; }
    public bool Released { get; private set; }
    public bool FilesIdentified { get; private set; }
    public Guid FinalPeerId { get; private set; }

    public FileDragGesture(Guid sessionId, Guid controllerId, Guid sourceId)
    {
        if (sessionId == Guid.Empty || controllerId == Guid.Empty || sourceId == Guid.Empty)
            throw new ArgumentException("A file gesture requires a session, controller and source.");
        SessionId = sessionId; ControllerId = controllerId; SourceId = sourceId;
    }

    public bool Enter(Guid peerId, Guid operationId)
    {
        if (Released) return false;
        if (peerId == Guid.Empty || operationId == Guid.Empty) throw new ArgumentException("Invalid hover identity.");
        Hover = new(SessionId, checked(++HoverEpoch), peerId, operationId);
        return true;
    }
    public bool ConfirmFiles()
    {
        if(Released)return false;
        FilesIdentified=true;
        return true;
    }

    public void ReturnToSource()
    {
        if (Released) return;
        HoverEpoch = checked(HoverEpoch + 1);
        Hover = null;
    }

    public bool Ready(Guid operationId)
    {
        if (Released || Hover is not {} hover || hover.OperationId != operationId) return false;
        Hover = hover with { Ready = true };
        return true;
    }

    public void Leave() => Hover = null;

    public FileDragRelease Release(Guid peerId)
    {
        if (Released) return FileDragRelease.Duplicate;
        Released = true; FinalPeerId = peerId;
        if (peerId == SourceId) return FileDragRelease.Source;
        return Hover is { Ready: true } hover && hover.PeerId == peerId
            ? FileDragRelease.Remote : FileDragRelease.Unavailable;
    }
}
