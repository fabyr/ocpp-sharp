using Microsoft.Extensions.Logging;
using OcppSharp.Protocol;
using OcppSharp.Protocol.Version16.RequestPayloads;
using OcppSharp.Protocol.Version16.ResponsePayloads;
using OcppSharp.Server;

namespace OcppSharp.Examples.Server;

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

        const int port = 8000;

        // Set the loggerFactory paramter to null when creating the server instance for no logging.
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        // set up a server to listen on port 8000
        // Stations will be connecting to ws://<Hostname>/ocpp/<Station ID>
        // You can support multiple protocol versions at once. Be sure to add the corresponding handlers.
        await using OcppSharpServer server = new("/ocpp", [ProtocolVersion.OCPP16], port, loggerFactory);

        // any message that does not have a dedicated handler can be processed by a default handler
        // this is optional
        server.SetDefaultHandler((server, sender, request) =>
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
        server.RemoveDefaultHandler();

        server.RegisterHandler<BootNotificationRequest>((server, sender, request) =>
        {
            Console.WriteLine($"Received BootNotification! (Message ID = {request.FullRequest!.MessageId})");
            Console.WriteLine($"Vendor: {request.ChargePointVendor}");
            Console.WriteLine($"Serial Number: {request.ChargePointSerialNumber}");
            // ...

            // Always need to send a response
            return new BootNotificationResponse()
            {
                CurrentTime = DateTime.Now,
                Interval = 90 // Heartbeat Interval
            };
        });

        server.ClientAccepted += (sender, station) =>
        {
            Console.WriteLine($"New station connected: {station.Id}");

            // Accessing other connected clients
            Console.WriteLine($"Total connections: {server.ConnectedClients.Count}");
            Console.WriteLine($"All station IP addresses: {string.Join(", ", server.ConnectedClients.Select(client => client.EndPoint))}");

            // Example of sending a request to some station.
            // A delay of 3000ms is supposed to simulate a random event to show usage.
            // This could also be run outside of any handler/event.
            // You just need a reference to some station. (OcppClientConnection)
            // e.g. with server.ConnectedClients or server.GetStation(id)
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(3000);
                    Console.WriteLine($"Fetching configuration for '{station.Id}'...");

                    Response rawResponse = await station.SendRequestAsync(new GetConfigurationRequest());
                    GetConfigurationResponse response = (GetConfigurationResponse)rawResponse.Payload!;

                    Console.WriteLine(
                        "Got configuration for '{0}': {1}",
                        station.Id,
                        string.Join(", ",
                            response.ConfigurationKey?.Select(entry => $"{entry.Key}={entry.Value}") ?? []
                        )
                    );
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error while fetching: {ex}");
                }
            });
        };

        server.Start();

        Console.WriteLine($"Server started on port {port}!");

        await _close.WaitAsync();
        await server.StopAsync();
    }
}
