using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Shiny.UniversalHubs;

internal abstract class MeshTopic(string name, Type type, byte? ttl)
{
    public string Name { get; } = name;
    public Type Type { get; } = type;
    public byte? Ttl { get; } = ttl;
    public abstract bool Handled { get; }

    public abstract Task Deliver(IServiceProvider services, MeshEnvelope envelope, CancellationToken cancellationToken);
}


internal sealed class MeshTopic<T>(string name, JsonTypeInfo<T> typeInfo, byte? ttl, Func<IServiceProvider, IMeshHandler<T>>? handler)
    : MeshTopic(name, typeof(T), ttl)
{
    public override bool Handled => handler != null;

    public byte[] Serialize(T body) => JsonSerializer.SerializeToUtf8Bytes(body, typeInfo);

    public override Task Deliver(IServiceProvider services, MeshEnvelope envelope, CancellationToken cancellationToken)
    {
        if (handler is null)
            return Task.CompletedTask;

        var body = JsonSerializer.Deserialize(envelope.Payload, typeInfo)!;
        var message = new MeshMessage<T>(body, envelope.Origin, envelope.Sequence, envelope.Hops + 1, envelope.Sent, envelope.Kind == MeshKind.Broadcast);
        return handler(services).OnMessage(message, cancellationToken);
    }
}


internal abstract class MeshRequestTopic(string name, Type requestType)
{
    public string Name { get; } = name;
    public Type RequestType { get; } = requestType;

    /// <summary>
    /// The answer, serialized - null when this node doesn't answer the topic
    /// </summary>
    public abstract Task<byte[]>? Answer(IServiceProvider services, MeshEnvelope envelope, CancellationToken cancellationToken);
}


internal sealed class MeshRequestTopic<TRequest, TResult>(
    string name,
    JsonTypeInfo<TRequest> requestInfo,
    JsonTypeInfo<TResult> resultInfo,
    Func<IServiceProvider, IMeshRequestHandler<TRequest, TResult>>? handler
) : MeshRequestTopic(name, typeof(TRequest))
{
    public byte[] Serialize(TRequest request) => JsonSerializer.SerializeToUtf8Bytes(request, requestInfo);
    public TResult ReadResult(byte[] result) => JsonSerializer.Deserialize(result, resultInfo)!;

    public override Task<byte[]>? Answer(IServiceProvider services, MeshEnvelope envelope, CancellationToken cancellationToken)
        => handler is null ? null : this.Run(handler(services), envelope, cancellationToken);

    async Task<byte[]> Run(IMeshRequestHandler<TRequest, TResult> h, MeshEnvelope envelope, CancellationToken cancellationToken)
    {
        var request = JsonSerializer.Deserialize(envelope.Payload, requestInfo)!;
        var message = new MeshMessage<TRequest>(request, envelope.Origin, envelope.Sequence, envelope.Hops + 1, envelope.Sent, false);
        var result = await h.OnRequest(message, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToUtf8Bytes(result, resultInfo);
    }
}
