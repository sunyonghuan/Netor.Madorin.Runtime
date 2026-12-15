namespace Madorin.AI.Runtime.Providers.Worker.Shared;

internal readonly record struct WorkerBlobChunk(
    string InvocationId,
    string? Generation,
    string TransferId,
    long Offset,
    byte[] Data,
    bool EndOfBlob,
    string? Error);

internal readonly record struct WorkerBlobWriteAck(
    string InvocationId,
    string? Generation,
    string TransferId,
    string Operation,
    long Offset,
    byte[]? BlobJson,
    string? Error);

internal interface IWorkerBlobTransport
{
    public Task<WorkerBlobChunk> RequestBlobChunkAsync(
        byte[] requestFrame,
        string transferId,
        long offset,
        CancellationToken ct);

    public Task<WorkerBlobWriteAck> ExchangeBlobWriteAsync(
        byte[] writeFrame,
        string transferId,
        string operation,
        long offset,
        CancellationToken ct);
}
