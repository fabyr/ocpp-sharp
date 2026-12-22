using Microsoft.Extensions.Logging;
using OcppSharp.Client;
using OcppSharp.Protocol;
using OcppSharp.Protocol.Version16.RequestPayloads;
using OcppSharp.Protocol.Version16.ResponsePayloads;

namespace OcppSharp.Examples.Client;

public class Program
{
    private static readonly SemaphoreSlim _close = new(0, 1);

    public static async Task Main(string[] args)
    {
        Console.CancelKeyPress += (s, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("Ctrl+C detected. Shutting down...");
            _close.Release();
        };

        const string stationId = "example_id_1234";
        const string serverUrl = $"ws://localhost:8000/ocpp/{stationId}";

        using ILoggerFactory loggerFactory = LoggerFactory.Create((builder) =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        await using OcppSharpClient client = new(stationId, ProtocolVersion.OCPP16, loggerFactory);

        // any message that does not have a dedicated handler can be processed by a default handler
        // this is optional
        client.SetDefaultHandler(async (client, request) =>
        {
            // request can be any valid message type
            if (request is DataTransferRequest dataTransfer)
            {
                // ...
                return new DataTransferResponse();
            }

            // or access the OCPP type name
            string messageType = request.FullRequest!.MessageType;

            throw new NotImplementedException();
        });

        // or remove it again
        client.RemoveDefaultHandler();

        // Example handler
        client.RegisterHandler<GetConfigurationRequest>((client, request) =>
        {
            Console.WriteLine("Got a GetConfiguration request from the server.");

            if (request.Key != null)
                throw new NotImplementedException();

            return new GetConfigurationResponse()
            {
                ConfigurationKey = [
                    new() { Key = "ExampleKey", Value = "ConfigValue" },
                    new() { Key = "ExampleKey2", Value = "ExampleValue2", ReadOnly = true }
                ]
            };
        });

        client.Closed += (sender, e) =>
        {
            Console.WriteLine("Client connection has been closed.");
            _close.Release();
        };

        await client.Connect(serverUrl);

        // Send a boot notification
        Response response = await client.SendRequestAsync(new BootNotificationRequest()
        {
            ChargePointVendor = "example",
            ChargePointModel = "example-model",
            FirmwareVersion = "1.0",
            ChargePointSerialNumber = "Test Serial"
        });

        BootNotificationResponse? payload = response.Payload as BootNotificationResponse;

        // Do something with the payload...

        // Example output of full json
        Console.WriteLine($"Got BootNotification response: {response.OriginalJsonBody}");

        await _close.WaitAsync();
        await client.DisconnectAsync();

        Console.WriteLine("Stopped.");
    }
}
