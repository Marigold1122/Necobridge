namespace NekoBridge.Core;

public enum FileDragAction
{
    None, CaptureSource, SourceFiles, PrepareHover, HoverReady, LeaveHover,
    RequestDrop, DropResult, CopyResult, EndSource, ReleaseOffer, QueryDrop, SourceFeedback, HoverFeedback
}

public enum FileCopyState { None, Pending, Accepted, Rejected, Succeeded, Failed, Unknown }

public sealed record FileDragMessage
{
    public const int CurrentVersion = 1;
    public int Version { get; init; }
    public FileDragAction Action { get; init; }
    public Guid SessionId { get; init; }
    public Guid ControllerId { get; init; }
    public Guid SourceId { get; init; }
    public Guid TargetId { get; init; }
    public long HoverEpoch { get; init; }
    public long InputSequence { get; init; }
    public Guid InputEpochId { get; init; }
    public Guid GeometryId { get; init; }
    public Guid OfferId { get; init; }
    public Guid ProviderId { get; init; }
    public Guid DropId { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public bool FilesFound { get; init; }
    public int ItemCount { get; init; }
    public bool ReturnedToSource { get; init; }
    public FileCopyState State { get; init; }
    public string? Error { get; init; }

    public void Validate()
    {
        if (Version != CurrentVersion || !Enum.IsDefined(Action) || Action == FileDragAction.None
            || SessionId == Guid.Empty || ControllerId == Guid.Empty || SourceId == Guid.Empty
            || HoverEpoch < 0 || InputSequence < 0 || Error?.Length > 512 || !Enum.IsDefined(State))
            throw new InvalidDataException("文件拖放消息无效或协议版本不受支持。");
        if (ItemCount is < 0 or > 10000 || Action is FileDragAction.SourceFeedback or FileDragAction.HoverFeedback && ItemCount == 0)
            throw new InvalidDataException("Invalid drag feedback count.");
        if (Action is FileDragAction.HoverFeedback or FileDragAction.PrepareHover or FileDragAction.HoverReady or FileDragAction.LeaveHover
            or FileDragAction.RequestDrop or FileDragAction.DropResult or FileDragAction.CopyResult or FileDragAction.QueryDrop)
        {
            if (TargetId == Guid.Empty || HoverEpoch == 0)
                throw new InvalidDataException("缺少悬停目标或代次。");
        }
        if (Action is FileDragAction.PrepareHover or FileDragAction.RequestDrop or FileDragAction.ReleaseOffer
            || Action == FileDragAction.SourceFiles && FilesFound)
        {
            if (OfferId == Guid.Empty) throw new InvalidDataException("缺少文件提供授权。");
        }
        if (Action is FileDragAction.RequestDrop or FileDragAction.DropResult or FileDragAction.CopyResult or FileDragAction.QueryDrop)
        {
            if (DropId == Guid.Empty) throw new InvalidDataException("缺少最终投放标识。");
        }
        if (Action == FileDragAction.RequestDrop
            && (GeometryId == Guid.Empty || InputEpochId == Guid.Empty || InputSequence == 0 || X < 0 || Y < 0 || X >= 65536 || Y >= 65536))
            throw new InvalidDataException("最终投放的输入位置无效。");
        if (Action == FileDragAction.DropResult && State is not (FileCopyState.Pending or FileCopyState.Accepted or FileCopyState.Rejected or FileCopyState.Succeeded or FileCopyState.Failed or FileCopyState.Unknown)
            || Action == FileDragAction.CopyResult && State is not (FileCopyState.Succeeded or FileCopyState.Failed or FileCopyState.Unknown))
            throw new InvalidDataException("文件复制结果无效。");
    }

    public bool AuthorizedSender(Guid sender, Guid localId) => Action switch
    {
        FileDragAction.CaptureSource or FileDragAction.EndSource or FileDragAction.ReleaseOffer
            => sender == ControllerId && localId == SourceId,
        FileDragAction.SourceFiles or FileDragAction.SourceFeedback => sender == SourceId && localId == ControllerId,
        FileDragAction.HoverFeedback or FileDragAction.PrepareHover or FileDragAction.LeaveHover or FileDragAction.RequestDrop or FileDragAction.QueryDrop
            => sender == ControllerId && localId == TargetId,
        FileDragAction.HoverReady or FileDragAction.DropResult or FileDragAction.CopyResult
            => sender == TargetId && localId == ControllerId,
        _ => false
    };
}

// Input remains an input message; this context only identifies the native
// source button that must remain held while its controller changes screens.
public sealed record FileDragInput(Guid SessionId, Guid SourceId, bool PreserveSource = false);
public sealed record FileDragReleaseSnapshot(Guid SessionId, Guid TargetId, int X, int Y, long InputSequence, Guid GeometryId, Guid InputEpochId);

public sealed record FileDropReceipt(FileDragMessage Request, FileCopyState State, string? Error);

// Keep active copies and in-flight decisions. Only terminal results can be
// evicted; a duplicate request can query a result but never start another copy.
public sealed class FileDropJournal
{
    private readonly int capacity;
    private readonly Dictionary<Guid, FileDropReceipt> entries = [];
    private readonly Queue<Guid> terminalOrder = [];
    private readonly Dictionary<Guid, (Guid Scope, long Sequence)> highWater = [];

    public FileDropJournal(int capacity = 64)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
    }

    public bool Begin(FileDragMessage request, out FileDropReceipt receipt)
    {
        request.Validate();
        if (request.Action != FileDragAction.RequestDrop) throw new ArgumentException("Expected a drop request.");
        if (entries.TryGetValue(request.DropId, out receipt!))
        {
            if (receipt.Request != request) throw new InvalidDataException("同一投放标识不能更换来源或落点。");
            return false;
        }
        if (highWater.TryGetValue(request.ControllerId, out var previous) && previous.Scope == request.InputEpochId
            && request.InputSequence <= previous.Sequence)
        {
            // A bounded journal may forget an old result. Forgetting must not
            // authorize replaying an old copy after reconnection.
            receipt = new(request, FileCopyState.Unknown, "投放结果已不在当前结果表中，未重新执行复制。");
            return false;
        }
        while (entries.Count >= capacity && terminalOrder.TryDequeue(out var expired)) entries.Remove(expired);
        if (entries.Count >= capacity) throw new IOException("尚未结束的复制任务过多。");
        highWater[request.ControllerId] = (request.InputEpochId, request.InputSequence);
        receipt = new(request, FileCopyState.Pending, null);
        entries.Add(request.DropId, receipt);
        return true;
    }

    public FileDropReceipt? Find(FileDragMessage query)
    {
        if (!entries.TryGetValue(query.DropId, out var receipt)) return null;
        var original = receipt.Request;
        return original.SessionId == query.SessionId && original.ControllerId == query.ControllerId
            && original.SourceId == query.SourceId && original.TargetId == query.TargetId && original.HoverEpoch == query.HoverEpoch
            && original.InputEpochId == query.InputEpochId
            ? receipt : null;
    }

    public FileDropReceipt Complete(Guid dropId, FileCopyState state, string? error = null)
    {
        if (state is not (FileCopyState.Accepted or FileCopyState.Rejected or FileCopyState.Succeeded or FileCopyState.Failed or FileCopyState.Unknown))
            throw new ArgumentException("Invalid drop outcome.");
        var previous = entries[dropId];
        if (Terminal(previous.State)) return previous;
        if (previous.State == FileCopyState.Accepted && state == FileCopyState.Rejected)
            throw new InvalidOperationException("An accepted copy cannot become a rejected gesture.");
        var result = previous with { State = state, Error = error };
        entries[dropId] = result;
        if (Terminal(state)) terminalOrder.Enqueue(dropId);
        return result;
    }

    private static bool Terminal(FileCopyState state) => state is FileCopyState.Rejected or FileCopyState.Succeeded or FileCopyState.Failed or FileCopyState.Unknown;
    // Only call after the pairing itself is removed, never on a disconnect.
    public void ForgetUnpairedController(Guid controllerId) => highWater.Remove(controllerId);
}
