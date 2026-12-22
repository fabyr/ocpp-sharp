using System.Net;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using OcppSharp.Client;
using OcppSharp.Protocol;

namespace OcppSharp.Server;

public class OcppClientConnection : OcppSharpClient
{
    public OcppSharpServer ParentServer { get; }
    public IPEndPoint EndPoint { get; set; }

    // Propagate MaxIncomingData from the parent server if MaxIncomingData is null
    protected override int MaxIncomingDataValue => MaxIncomingData ?? ParentServer.MaxIncomingData;

    public OcppClientConnection(OcppSharpServer parentServer, WebSocket socket, IPEndPoint endPoint, string id, ProtocolVersion version, ILoggerFactory? loggerFactory = null)
        : base(socket, id, version, loggerFactory)
    {
        ParentServer = parentServer;
        EndPoint = endPoint;
    }

    private static InvalidOperationException HandlerException => new("Per-client handlers are not supported on a client instance that stems from a server.");

    public override ClientRequestHandler RegisterHandler(Type payloadType, Client.RequestPayloadHandlerDelegate handler) => throw HandlerException;
    public override ClientRequestHandler RegisterHandler<T>(Client.RequestPayloadHandlerDelegateGeneric<T> handler) => throw HandlerException;
    public override ClientRequestHandler RegisterHandler(Type payloadType, Client.RequestPayloadHandlerDelegateAsync handler) => throw HandlerException;
    public override ClientRequestHandler RegisterHandler<T>(Client.RequestPayloadHandlerDelegateGenericAsync<T> handler) => throw HandlerException;

    public override ClientRequestHandler SetDefaultHandler(Client.RequestPayloadHandlerDelegate handler) => throw HandlerException;
    public override ClientRequestHandler SetDefaultHandler(Client.RequestPayloadHandlerDelegateAsync handler) => throw HandlerException;

    public override ClientRequestHandler? RemoveDefaultHandler() => throw HandlerException;
    public override bool UnregisterHandler(ClientRequestHandler handler) => throw HandlerException;

    // Remove the original RunHandler logic and instead pass it to the parent server
    protected override async Task<ResponsePayload> RunHandler(RequestPayload payload)
    {
        return await ParentServer.RunHandler(this, payload);
    }
}
