using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Files across hops: an offer (a request the receiver's handler decides), pieces (each acked, a window of them in flight),
/// then done (a request the receiver answers once it has checked the hash)
/// </summary>
internal sealed partial class MeshNode
{
    sealed class IncomingFile(string transferId, string from, string name, long size, byte[] sha256, int chunkSize, string tempPath, FileStream stream, DateTimeOffset at)
    {
        public string TransferId { get; } = transferId;
        public string From { get; } = from;
        public string Name { get; } = name;
        public long Size { get; } = size;
        public byte[] Sha256 { get; } = sha256;
        public int ChunkSize { get; } = chunkSize;
        public string TempPath { get; } = tempPath;
        public FileStream Stream { get; } = stream;
        public HashSet<long> Received { get; } = new();
        public DateTimeOffset LastActivity { get; set; } = at;
        public long ChunkCount => (this.Size + this.ChunkSize - 1) / this.ChunkSize;
    }

    readonly ConcurrentDictionary<string, IncomingFile> incomingFiles = new();


    public async Task<MeshFileTransferResult> SendFile(
        string nodeId,
        string filePath,
        string? remoteFileName = null,
        IProgress<HubTransferProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        this.EnsureRunning();
        this.ValidateTarget(nodeId);
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("The file to send doesn't exist", filePath);

        var name = remoteFileName ?? info.Name;
        var size = info.Length;
        var chunkSize = this.options.FileChunkSize;
        var watch = Stopwatch.StartNew();

        byte[] sha;
        await using (var hashing = File.OpenRead(filePath))
            sha = await SHA256.HashDataAsync(hashing, cancellationToken).ConfigureAwait(false);

        var transferId = Guid.NewGuid().ToString("N");
        var offer = JsonSerializer.SerializeToUtf8Bytes(new MeshFileOfferWire(transferId, name, size, sha, chunkSize), MeshJsonContext.Default.MeshFileOfferWire);
        var accepted = await this.AskSystem(nodeId, MeshProtocol.FileOfferTopic, offer, cancellationToken).ConfigureAwait(false);
        if (!accepted.Accepted)
            throw new MeshRequestException($"{nodeId} didn't take {name}: {accepted.Reason}", null);

        try
        {
            await this.SendChunks(nodeId, filePath, transferId, size, chunkSize, progress, watch, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            this.SendAndForget(nodeId, MeshProtocol.FileCancelTopic, JsonSerializer.SerializeToUtf8Bytes(transferId, MeshJsonContext.Default.String));
            throw;
        }

        var done = JsonSerializer.SerializeToUtf8Bytes(transferId, MeshJsonContext.Default.String);
        var checkedOut = await this.AskSystem(nodeId, MeshProtocol.FileDoneTopic, done, cancellationToken).ConfigureAwait(false);
        if (!checkedOut.Accepted)
            throw new MeshRequestException($"{nodeId} didn't keep {name}: {checkedOut.Reason}", null);

        return new MeshFileTransferResult(nodeId, name, size, watch.Elapsed);
    }


    async Task SendChunks(
        string nodeId,
        string filePath,
        string transferId,
        long size,
        int chunkSize,
        IProgress<HubTransferProgress>? progress,
        Stopwatch watch,
        CancellationToken cancellationToken
    )
    {
        using var failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(this.options.FileWindow, this.options.FileWindow);
        var sending = new List<Task>();
        long transferred = 0;
        var count = (size + chunkSize - 1) / chunkSize;

        await using (var file = File.OpenRead(filePath))
        {
            try
            {
                for (long i = 0; i < count; i++)
                {
                    await window.WaitAsync(failed.Token).ConfigureAwait(false);
                    var piece = new byte[(int)Math.Min(chunkSize, size - i * chunkSize)];
                    await file.ReadExactlyAsync(piece, failed.Token).ConfigureAwait(false);
                    var envelope = this.NewEnvelope(MeshKind.FileChunk, nodeId, null, transferId, i, piece, this.DefaultTtl);
                    sending.Add(SendOne(envelope, piece.Length));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // a piece failed - WhenAll below says which
            }
        }
        await Task.WhenAll(sending).ConfigureAwait(false);

        async Task SendOne(MeshEnvelope envelope, int length)
        {
            try
            {
                await this.SendReliable(envelope, false, failed.Token).ConfigureAwait(false);
                var total = Interlocked.Add(ref transferred, length);
                var seconds = Math.Max(watch.Elapsed.TotalSeconds, 0.001);
                progress?.Report(new HubTransferProgress((long)(total / seconds), size, total));
            }
            catch
            {
                failed.Cancel();
                throw;
            }
            finally
            {
                window.Release();
            }
        }
    }


    async Task<MeshAnswer> OnFileOffer(MeshEnvelope request)
    {
        var directory = this.settings.FilesDirectory;
        var handler = this.settings.FileHandler?.Invoke(this.services);
        var offer = JsonSerializer.Deserialize(request.Payload, MeshJsonContext.Default.MeshFileOfferWire);

        if (directory is null || handler is null)
            return new MeshAnswer(false, "This node takes no files");
        if (offer is not { TransferId: not null, Name: not null, Sha256: not null } || offer.Size < 0 || offer.ChunkSize is < 1024 or > 128 * 1024)
            return new MeshAnswer(false, "Not a file offer");
        if (this.incomingFiles.ContainsKey(offer.TransferId))
            return new MeshAnswer(true, null);

        var name = SafeFileName(offer.Name);
        var accept = await handler.Accept(new MeshFileOffer(request.Origin, name, offer.Size), this.Stopping).ConfigureAwait(false);
        if (!accept)
            return new MeshAnswer(false, "Refused");

        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".mesh-{offer.TransferId}.part");
        var stream = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        stream.SetLength(offer.Size);
        this.incomingFiles[offer.TransferId] = new IncomingFile(offer.TransferId, request.Origin, name, offer.Size, offer.Sha256, offer.ChunkSize, temp, stream, this.Now);
        return new MeshAnswer(true, null);
    }


    void ReceiveChunk(MeshEnvelope envelope, DateTimeOffset now)
    {
        if (envelope.Correlation is { } id && this.incomingFiles.TryGetValue(id, out var file) && file.From == envelope.Origin)
        {
            var offset = envelope.Sequence * file.ChunkSize;
            var length = envelope.Payload.Length;
            var fits = envelope.Sequence >= 0
                && envelope.Sequence < file.ChunkCount
                && (length == file.ChunkSize || offset + length == file.Size);

            if (fits)
            {
                lock (file)
                {
                    // a cancel may have closed it meanwhile
                    if (file.Stream.CanWrite)
                    {
                        file.Stream.Position = offset;
                        file.Stream.Write(envelope.Payload);
                        file.Received.Add(envelope.Sequence);
                        file.LastActivity = now;
                    }
                }
            }
        }
    }


    async Task<MeshAnswer> OnFileDone(MeshEnvelope request)
    {
        var transferId = JsonSerializer.Deserialize(request.Payload, MeshJsonContext.Default.String);
        var file = transferId is null ? null : this.incomingFiles.GetValueOrDefault(transferId);
        if (file is null || file.From != request.Origin || !this.incomingFiles.TryRemove(transferId!, out _))
            return new MeshAnswer(false, "No such transfer");

        bool intact;
        lock (file)
        {
            file.Stream.Flush();
            intact = file.Received.Count == file.ChunkCount;
            if (intact)
            {
                file.Stream.Position = 0;
                intact = SHA256.HashData(file.Stream).AsSpan().SequenceEqual(file.Sha256);
            }
            file.Stream.Dispose();
        }

        if (!intact)
        {
            TryDelete(file.TempPath);
            return new MeshAnswer(false, "The file arrived damaged");
        }

        var final = UniquePath(this.settings.FilesDirectory!, file.Name);
        File.Move(file.TempPath, final);
        await this.settings.FileHandler!(this.services)
            .Received(new MeshReceivedFile(file.From, file.Name, final, file.Size), this.Stopping)
            .ConfigureAwait(false);
        return new MeshAnswer(true, null);
    }


    void CancelIncomingFile(MeshEnvelope envelope)
    {
        var transferId = JsonSerializer.Deserialize(envelope.Payload, MeshJsonContext.Default.String);
        if (transferId != null && this.incomingFiles.TryGetValue(transferId, out var file) && file.From == envelope.Origin)
            this.DropIncomingFile(transferId);
    }


    void ExpireIncomingFiles(DateTimeOffset now)
    {
        var idle = this.incomingFiles.Values
            .Where(x => now - x.LastActivity > this.options.FileIdleTimeout)
            .Select(x => x.TransferId)
            .ToList();
        foreach (var id in idle)
            this.DropIncomingFile(id);
    }


    void DropIncomingFiles()
    {
        foreach (var id in this.incomingFiles.Keys.ToList())
            this.DropIncomingFile(id);
    }


    void DropIncomingFile(string transferId)
    {
        if (this.incomingFiles.TryRemove(transferId, out var file))
        {
            lock (file)
                file.Stream.Dispose();
            TryDelete(file.TempPath);
            this.logger?.LogDebug("Dropped the file {Name} from {Node}", file.Name, file.From);
        }
    }


    static string SafeFileName(string name)
    {
        var bare = Path.GetFileName(name.Replace('\\', '/'));
        var cleaned = new string(bare.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).TrimStart('.');
        return String.IsNullOrWhiteSpace(cleaned) ? "file" : cleaned;
    }


    static string UniquePath(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var n = 1;
        while (File.Exists(path))
        {
            path = Path.Combine(directory, $"{stem} ({n}){extension}");
            n++;
        }
        return path;
    }


    static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // left for the app
        }
    }
}
