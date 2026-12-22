using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OcppSharp.Protocol;

namespace OcppSharp.Client;

public class OcppSharpClient : IAsyncDisposable, IDisposable
{
    private readonly ILogger<OcppSharpClient> _logger;
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>
    /// The number of bytes that will be accepted in a single WebSocket message.
    /// <para>If it is set to null, the default of 32767 will be used.</para>
    /// </summary>
    public int? MaxIncomingData { get; set; } = null;
    protected virtual int MaxIncomingDataValue => MaxIncomingData ?? 32767;

    [MemberNotNullWhen(true, nameof(_loopCancellation))]
    public bool Active => (!_loopCancellation?.IsCancellationRequested) ?? false;

    public WebSocket? Socket { get; protected set; }
    public ProtocolVersion OcppVersion { get; }

    /// <summary>
    /// The encoding used for encoding and decoding WebSocket data.
    /// <para>Defaults to <see cref="Encoding.UTF8"/></para>
    /// </summary>
    public static Encoding Encoding { get; set; } = Encoding.UTF8;

    public ICredentials? Credentials { get; }

    /// <summary>
    /// The ID the station identifies with.
    /// </summary>
    public string Id { get; }

    public DateTime? LastCommunication { get; set; }

    public bool IsDisposed { get; protected set; } = false;

    public event ResponseHandlerDelegate? ResponseReceived;
    public event ResponseHandlerDelegate? ResponseSent;
    public event RequestHandlerDelegate? RequestReceived;
    public event RequestHandlerDelegate? RequestSent;
    public event EventHandler? Closed;

    public ClientRequestHandler? DefaultHandler { get; protected set; }
    protected readonly List<ClientRequestHandler> handlers = [];

    protected delegate void ResponseHandlerDelegateInternal(OcppSharpClient client, Response response);
    protected event ResponseHandlerDelegateInternal? ResponseReceivedInternal;

    private Task? _loopTask;
    private CancellationTokenSource? _loopCancellation;
    private readonly bool _ownsSocket;

    /// <summary>
    /// Create an OCPP-Client using an existing <see cref="WebSocket"/> connection.
    /// This is realistically only needed by a server which is accepting new clients via its websocket logic.
    /// </summary>
    /// <param name="socket">The client websocket connection.</param>
    /// <param name="id">The id the client identifies with.</param>
    /// <param name="version">The ocpp protocol version to use.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public OcppSharpClient(WebSocket socket, string id, ProtocolVersion version, ILoggerFactory? loggerFactory = null)
        : this(id, version, loggerFactory)
    {
        _ownsSocket = false;
        Socket = socket;
    }

    /// <summary>
    /// Create an OCPP-Client.
    /// </summary>
    /// <param name="id">
    /// The id the client identifies with.
    /// This should ideally be the same that is used in the url when calling <see cref="Connect"/> afterwards.
    /// </param>
    /// <param name="version">The ocpp protocol version to use.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public OcppSharpClient(string id, ProtocolVersion version, ILoggerFactory? loggerFactory = null)
    {
        _ownsSocket = true;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<OcppSharpClient>();

        OcppVersion = version;
        Id = id;
    }

    protected static InvalidOperationException UninitializedException => new("This client has not been initialized yet.");

    /// <summary>
    /// Starts the asynchronous loop.
    /// </summary>
    /// <remarks>
    /// This method should only be used if the client has been initialized
    /// using an existing WebSocket using this constructor: <see cref="OcppSharpClient(WebSocket, string, ProtocolVersion, ILoggerFactory?)"/>.
    /// <para>Use <see cref="Connect"/> in the other case instead.</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">If this client is already disposed.</exception>
    /// <exception cref="InvalidOperationException">If this client has not yet been initialized with a connection.</exception>
    public virtual void StartLoop()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (Socket == null)
            throw UninitializedException;

        if (Active)
            throw new InvalidOperationException("Already started.");

        // reset cancellation token
        _loopCancellation?.Dispose();
        _loopCancellation = new();

        _loopTask = StartLoopInternal();
    }

    protected virtual async Task StartLoopInternal()
    {
        _logger.LogDebug("Client loop start.");
        byte[]? receiveBuffer = null;
        try
        {
            while (Active && Socket != null && Socket.State == WebSocketState.Open)
            {
                // update the size of the buffer if MaxIncomingDataValue changes
                if (receiveBuffer?.Length != MaxIncomingDataValue)
                    receiveBuffer = new byte[MaxIncomingDataValue];

                int totalBytesReceived = 0;
                WebSocketReceiveResult? receiveResult = null;

                // receive all chunks of the message
                do
                {
                    receiveResult = await Socket.ReceiveAsync(
                        new ArraySegment<byte>(receiveBuffer, totalBytesReceived, receiveBuffer.Length - totalBytesReceived),
                        _loopCancellation.Token
                    );
                    totalBytesReceived += receiveResult.Count;
                } while (!receiveResult.EndOfMessage);

                if (receiveResult.MessageType == WebSocketMessageType.Close)
                {
                    if (Socket.State == WebSocketState.CloseReceived)
                        await Socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            string.Empty,
                            _loopCancellation.Token
                        );

                    // Wait for close-handshake completion
                    while (Socket.State == WebSocketState.CloseReceived)
                        await Task.Delay(10, _loopCancellation.Token);

                    break;
                }
                else if (receiveResult.MessageType == WebSocketMessageType.Text)
                {
                    string text = Encoding.GetString(receiveBuffer, 0, totalBytesReceived);

                    // Process
                    await ProcessMessageAsync(text);
                }
                else
                {
                    await Socket.CloseOutputAsync(
                        WebSocketCloseStatus.InvalidMessageType,
                        "Cannot accept binary data",
                        _loopCancellation.Token
                    );

                    // Wait for close-handshake completion
                    while (Socket.State == WebSocketState.CloseSent)
                        await Task.Delay(10, _loopCancellation.Token);

                    break;
                }
            }
        }
        catch (OperationCanceledException)
        { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebSocket Error");
        }
        finally
        {
            // Clean up by disposing the WebSocket once it is closed/aborted.
            if (_ownsSocket)
            {
                Socket?.Dispose();
            }

            StopLoop();
        }

        _logger.LogDebug("Client loop stop.");
    }

    /// <summary>
    /// Stops the asynchronous loop.
    /// </summary>
    /// <remarks>
    /// This method should only be used if the client has been initialized
    /// using an existing WebSocket using this constructor: <see cref="OcppSharpClient(WebSocket, string, ProtocolVersion, ILoggerFactory?)"/>.
    /// <para>Use <see cref="Disconnect"/> in the other case instead.</para>
    /// </remarks>
    public virtual void StopLoop()
    {
        if (!Active)
            return;

        _loopCancellation.Cancel();

        Closed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Initializes this client with a new WebSocket connection
    /// to some server.
    /// </summary>
    /// <param name="url">
    /// The URL of the server to connect to.
    /// <example>
    /// For example:
    /// <c>ws://localhost:8000/ocpp16/example_id_1234</c>
    /// </example>
    /// </param>
    /// <param name="credentials">
    /// Connection credentials. Leave set to null if none are required.
    /// <para>
    /// <example>
    /// For example:
    /// <c>new System.Net.NetworkCredential(username, password)</c>
    /// </example>
    /// </para>
    /// </param>
    /// <param name="cancellationToken">The cancellation token to observe.</param>
    /// <returns>The task object representing the asynchronous operation.</returns>
    public virtual async Task Connect(string url, ICredentials? credentials = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (Active)
            throw new InvalidOperationException("Client is already active.");

        ClientWebSocket socket = new();

        socket.Options.Credentials = credentials;
        socket.Options.AddSubProtocol(OcppVersion.GetWebSocketSubProtocol());

        await socket.ConnectAsync(new Uri(url), cancellationToken);

        Socket = socket;
        StartLoop();
    }

    /// <summary>
    /// Disconnect from the server and close the connection.
    /// Tries to close the connection gracefully. If that does not succees within a specified timeout,
    /// the connection will be closed forcefully.
    /// </summary>
    /// <param name="timeoutMsForConnectionKill">Time to wait before killing the connection.</param>
    /// <exception cref="InvalidOperationException">If this client has not yet been initialized with a connection.</exception>
    public virtual async Task DisconnectAsync(int timeoutMsForConnectionKill = 5000, CancellationToken cancellationToken = default)
    {
        if (Socket == null)
            throw UninitializedException;

        try
        {
            if (Socket.State == WebSocketState.Open)
            {
                using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                await Socket.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure,
                    string.Empty,
                    timeoutSource.Token
                );

                // Wait for close-handshake completion
                while (!timeoutSource.IsCancellationRequested && Socket.State == WebSocketState.CloseSent)
                    await Task.Delay(10, timeoutSource.Token);
            }
        }
        catch { }

        _logger.LogInformation("Closed WebSocket connection of client '{Id}'", Id);

        StopLoop();
    }

    /// <inheritdoc cref="DisconnectAsync" />
    public void Disconnect(int timeoutMsForConnectionKill = 5000)
        => Task.Run(() => DisconnectAsync(timeoutMsForConnectionKill)).GetAwaiter().GetResult();

    protected virtual bool CheckBeforeRegisteringHandler(Type payloadType)
    {
        if (handlers.Any(x => x.OnType == payloadType))
            throw new ArgumentException("A handler has already been registered for this type.", nameof(payloadType));

        OcppMessageAttribute attr = payloadType.GetCustomAttribute<OcppMessageAttribute>()
            ?? throw new ArgumentException("The supplied RequestPayload-Type does not have an OcppMessage-Attribute.", nameof(payloadType));

        if (attr.Dir == OcppMessageAttribute.Direction.PointToCentral)
            throw new InvalidOperationException($"An OCPP-Message of type '{payloadType.Name}' cannot be received by a client (charge point) as per the OCPP-Specification.");

        return true;
    }

    /// <summary>
    /// Sets the default handler for all OCPP-Requests that don't have an explicitly registered handler.
    /// <para>
    /// If a message is processed by a dedicated handler, this default handler won't be called for that message.
    /// It only handles all other messages that do not have an explicit handler.
    /// </para>
    /// <para>
    /// Note: This replaces an existing default handler if one has already been set.
    /// </para>
    /// </summary>
    /// <remarks>
    /// By default, no such handler is set. If no default handler is present and an OCPP-Request
    /// with no matching explicit handler is received, and exception is thrown internally.
    /// </remarks>
    /// <param name="handler">The handler to be executed upon receival of all requests.</param>
    /// <returns>A reference to the created <see cref="ClientRequestHandler"/>.</returns>
    public virtual ClientRequestHandler SetDefaultHandler(RequestPayloadHandlerDelegate handler)
    {
        return DefaultHandler = new(null, handler);
    }

    /// <inheritdoc cref="SetDefaultHandler(RequestPayloadHandlerDelegate)"/>
    public virtual ClientRequestHandler SetDefaultHandler(RequestPayloadHandlerDelegateAsync handler)
    {
        return DefaultHandler = new(null, handler);
    }

    /// <summary>
    /// Removes the default handler.
    /// </summary>
    /// <returns>A reference to the old, now removed, handler, if any was present. Otherwise <c>null</c>.</returns>
    public virtual ClientRequestHandler? RemoveDefaultHandler()
    {
        ClientRequestHandler? oldReference = DefaultHandler;
        DefaultHandler = null;

        return oldReference;
    }

    /// <summary>
    /// Registers a handler to this client instance for a specific type of OCPP-Request.
    /// </summary>
    /// <param name="payloadType">The type of request the handler is supposed to process. Must be a derived class of <see cref="RequestPayload"/>.</param>
    /// <param name="handler">The handler to be executed upon receival of a request matching the type.</param>
    /// <returns>A reference to the created <see cref="ClientRequestHandler"/>. This can be used to call <see cref="UnregisterHandler"/>.</returns>
    /// <exception cref="ArgumentException">If a handler for this specific type has already been registered or an invalid type was given.</exception>
    /// <exception cref="InvalidOperationException">If the payload is not meant to be received by a client (OCPP-Specification).</exception>
    public virtual ClientRequestHandler RegisterHandler(Type payloadType, RequestPayloadHandlerDelegate handler)
    {
        if (CheckBeforeRegisteringHandler(payloadType))
        {
            ClientRequestHandler result = new(payloadType, handler);
            handlers.Add(result);

            return result;
        }

        throw new InvalidOperationException("Handler registration checks failed.");
    }

    /// <inheritdoc cref="RegisterHandler(Type, RequestPayloadHandlerDelegate)"/>
    [Obsolete($"Use {nameof(RegisterHandler)} instead.")]
    public virtual ClientRequestHandler RegisterAsyncHandler(Type payloadType, RequestPayloadHandlerDelegateAsync handler)
        => RegisterHandler(payloadType, handler);

    /// <inheritdoc cref="RegisterHandler(Type, RequestPayloadHandlerDelegate)"/>
    public virtual ClientRequestHandler RegisterHandler(Type payloadType, RequestPayloadHandlerDelegateAsync handler)
    {
        if (CheckBeforeRegisteringHandler(payloadType))
        {
            ClientRequestHandler result = new(payloadType, handler);
            handlers.Add(result);

            return result;
        }

        throw new InvalidOperationException("Handler registration checks failed.");
    }

    /// <summary>
    /// Registers a handler to this client instance for a specific type of OCPP-Request.
    /// </summary>
    /// <typeparam name="T">The type of request the handler is supposed to process. Must be a derived class of <see cref="RequestPayload"/>.</typeparam>
    /// <param name="handler">The handler to be executed upon receival of a request matching the type.</param>
    /// <returns>A reference to the created <see cref="ClientRequestHandler"/>. This can be used to call <see cref="UnregisterHandler"/>.</returns>
    public virtual ClientRequestHandler RegisterHandler<T>(RequestPayloadHandlerDelegateGeneric<T> handler) where T : RequestPayload
    {
        return RegisterHandler(typeof(T), (server, request) =>
        {
            return handler(server, (T)request);
        });
    }

    /// <inheritdoc cref="RegisterHandler{T}(RequestPayloadHandlerDelegateGeneric{T})"/>
    [Obsolete($"Use {nameof(RegisterHandler)}<T> instead.")]
    public virtual ClientRequestHandler RegisterAsyncHandler<T>(RequestPayloadHandlerDelegateGenericAsync<T> handler) where T : RequestPayload
        => RegisterHandler<T>(handler);

    /// <inheritdoc cref="RegisterHandler{T}(RequestPayloadHandlerDelegateGeneric{T})"/>
    public virtual ClientRequestHandler RegisterHandler<T>(RequestPayloadHandlerDelegateGenericAsync<T> handler) where T : RequestPayload
    {
        return RegisterHandler(typeof(T), (server, request) =>
        {
            return handler(server, (T)request);
        });
    }

    /// <summary>
    /// Removes a handler for a specific type of OCPP-Request.
    /// </summary>
    /// <param name="handler">
    /// A reference to a <see cref="ClientRequestHandler"/> which has been created by
    /// <para><see cref="RegisterHandler"/> or <see cref="RegisterHandler{T}"/>.</para>
    /// </param>
    /// <returns>true if the handler is successfully removed; otherwise, false.
    /// <para>This method also returns false if no handler was found.</para>
    /// <para>Or if the handler reference doesn't originate from a call to <see cref="RegisterHandler"/> or <see cref="RegisterHandler{T}"/>.</para>
    /// </returns>
    public virtual bool UnregisterHandler(ClientRequestHandler handler) => handlers.Remove(handler);

    /// <summary>
    /// Sends a request to server and returns the answer.
    /// </summary>
    /// <typeparam name="T">The type of the request payload. Must derive from <see cref="RequestPayload"/>. See parameter <paramref name="payload"/>.</typeparam>
    /// <param name="payload">The payload to be sent.</param>
    /// <param name="timeoutMs">The timeout in milliseconds after which an exception is raised. (Defaults to 5000). Pass in <see cref="Timeout.Infinite"/> for no timeout.</param>
    /// <param name="cancellationToken"></param>
    /// <exception cref="TimeoutException">If no response is received after <paramref name="timeoutMs"/> milliseconds.</exception>
    /// <exception cref="OperationCanceledException">If the provided <paramref name="cancellationToken"/> is cancelled before completion.</exception>
    /// <exception cref="InvalidOperationException">If this client has not yet been initialized with a connection.</exception>
    public virtual async Task<Response> SendRequestAsync<T>(T payload, int timeoutMs = 5000, CancellationToken cancellationToken = default)
        where T : RequestPayload
    {
        if (Socket == null)
            throw UninitializedException;

        // GetType() instead of T is used to get the exact type if T is inferred to be just "RequestPayload" (at the call site), if you don't explicitly specify a type between the <>
        var ocppMessageAttr = payload.GetType().GetCustomAttribute<OcppMessageAttribute>()
            ?? throw new ArgumentException("The supplied RequestPayload-Type does not have an OcppMessage-Attribute.", nameof(payload));

        string id = Guid.NewGuid().ToString(); // RequestID needn't be numeric. Easiest way to generate unique identifier
        string payloadType = ocppMessageAttr.Name;

        // Create Request object from payload
        Request request = new(id, payloadType)
        {
            Payload = payload
        };
        payload.FullRequest = request;

        string json = OcppJson.SerializeRequest(request);
        request.OriginalJsonBody = json;

        Response? response = null;

        using SemaphoreSlim semaphore = new(0, 1);
        using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        ResponseHandlerDelegateInternal handler = (client, r) => // A temporary (local scope) event handler to wait for incoming packets
        {
            // If the Stations match and the Ids match, the response was received
            if (client != null && r.MessageId.Equals(id))
            {
                response = r;
                OcppJson.DecodeResponseFull(response, payloadType); // We can now decode the full response payload because we know the payload type
                semaphore.Release();

                ResponseReceived?.Invoke(client, r, payloadType);
            }
        };

        try
        {
            ResponseReceivedInternal += handler;

            _logger.LogDebug("Request: {Json}", json);

            byte[] bytes = Encoding.GetBytes(json);

            await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken); // Send the request

            if (timeoutMs != Timeout.Infinite)
                timeoutSource.CancelAfter(timeoutMs);

            RequestSent?.Invoke(this, request);

            // Wait until it is received or abort if it takes too long
            await semaphore.WaitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException)
        { }
        finally
        {
            // Important: unregister; otherwise they would stack the more Requests are sent
            ResponseReceivedInternal -= handler;
        }

        // If the cancellation is not due to a timeout, we want to make sure to properly raise
        // an OperationCanceledException
        cancellationToken.ThrowIfCancellationRequested();

        if (response == null)
            throw new TimeoutException($"Got no answer within {timeoutMs}ms");

        return response;
    }

    /// <summary>
    /// This method will be called by the main message processing logic.
    /// It will call a registered handler with the request payload.
    /// </summary>
    /// <param name="payload">The request payload to be processed.</param>
    /// <returns>The response payload resulting from the processing by the handler.</returns>
    /// <exception cref="KeyNotFoundException">If no handler for this OCPP message type has been registered.</exception>
    /// <exception cref="InvalidOperationException">If the payload is not meant to be received by a client (OCPP-Specification).</exception>
    protected virtual async Task<ResponsePayload> RunHandler(RequestPayload payload)
    {
        Type payloadType = payload.GetType();

        if (payloadType.GetCustomAttribute<OcppMessageAttribute>()?.Dir == OcppMessageAttribute.Direction.PointToCentral)
            throw new InvalidOperationException($"Received an OCPP-Message of type '{payloadType.Name}', which cannot be received by a client (charge point) as per the OCPP-Specification.");

        string? messageTypeName = OcppMessageAttribute.GetMessageIdentifier(payloadType);
        ClientRequestHandler? handler = handlers.FirstOrDefault(
            x => x!.OnType == payloadType,
            DefaultHandler
        ) ?? throw new KeyNotFoundException($"No handler registered for '{messageTypeName}' and no default handler exists.");

        return await handler.HandleAsync(this, payload);
    }

    /// <summary>
    /// Main method executing when a message is received by the WebSocket connection.
    /// </summary>
    /// <param name="json">The raw ocpp message.</param>
    /// <returns>The task object representing the asynchronous operation.</returns>
    protected virtual async Task ProcessMessageAsync(string json)
    {
        if (Socket == null)
            throw UninitializedException;

        try
        {
            if (OcppJson.IsRequest(json))
            {
                _logger.LogDebug("Request: {Json}", json);

                // Deserialize JSON to a request object
                Request request = OcppJson.DecodeRequest(json, OcppVersion);
                request.OriginalJsonBody = json; // The original Json is saved for later use within handlers

                RequestReceived?.Invoke(this, request);

                Type payloadType = request.Payload!.GetType();

                string? messageTypeName = OcppMessageAttribute.GetMessageIdentifier(payloadType);

                if (string.IsNullOrWhiteSpace(messageTypeName))
                {
                    throw new FormatException("Received a request with an empty message type.");
                }

                // Handle the request
                ResponsePayload payload = await RunHandler(request.Payload);

                // Make and send Response
                Response response = new(request.MessageId)
                {
                    Payload = payload
                };
                payload.FullResponse = response;

                // Serialize to JSON
                json = OcppJson.SerializeResponse(response);
                response.OriginalJsonBody = json;

                _logger.LogDebug("Response: {Json}", json);

                // Send json to station
                byte[] bytes = Encoding.GetBytes(json);
                await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
                ResponseSent?.Invoke(this, response, messageTypeName);
            }
            else if (OcppJson.IsResponse(json)) // Responses to our requests are handled differently
            {
                _logger.LogDebug("Response: {Json}", json);

                // Just parse the Response "header" (everything except payload)
                Response response = OcppJson.DecodeResponseCrude(json, OcppVersion);
                response.OriginalJsonBody = json;

                // Invoke the event (Used in SendRequestAsync)
                ResponseReceivedInternal?.Invoke(this, response);
            }
            else
            {
                _logger.LogDebug("Other unhandled message: {Json}", json);  // Notifications have the id 4
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Request Error");
        }
    }

    public virtual void Dispose()
    {
        if (IsDisposed)
            return;

        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();

        GC.SuppressFinalize(this);
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (IsDisposed)
            return;
        IsDisposed = true;

        if (_ownsSocket && Active && Socket != null)
            await DisconnectAsync();
        else
            StopLoop();

        if (_ownsSocket)
            Socket?.Dispose();

        if (_loopTask != null)
        {
            await _loopTask;
            _loopTask = null;
        }

        _loopCancellation?.Dispose();

        GC.SuppressFinalize(this);
    }

    public override bool Equals([NotNullWhen(true)] object? obj)
    {
        if (obj == null)
            return false;

        if (obj is OcppSharpClient connection)
            return connection.Id.Equals(Id);

        return false;
    }

    public override int GetHashCode()
    {
        return Id.GetHashCode();
    }
}
