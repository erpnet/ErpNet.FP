#nullable enable
namespace ErpNet.FP.Core.Provider
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.RegularExpressions;
    using System.Threading.Tasks;
    using ErpNet.FP.Core.Configuration;
    using ErpNet.FP.Core.Drivers;
    using ErpNet.FP.Core.Transports;
    using Serilog;
    using static ErpNet.FP.Core.Transports.ComTransport;

    /// <summary>
    /// General functions for finding and connecting fiscal printers.
    /// </summary>
    public class Provider
    {
        public Provider(ServiceOptions serviceOptions)
        {
            this.ServiceOptions = serviceOptions;
        }

        /// <summary>
        /// Adds the specified protocol to the provider.
        /// A protocol consists of a printer driver and a transport.
        /// </summary>
        /// <param name="driver">The driver.</param>
        /// <param name="transport">The transport.</param>
        public Provider Register(FiscalPrinterDriver driver, Transport transport)
        {
            var key = driver.DriverName + "." + transport.TransportName;
            protocols.Add(key, (driver, transport));
            return this;
        }

        public async Task<IFiscalPrinter?> DetectPrinterAsync(
            IChannel channel,
            Transport transport,
            List<FiscalPrinterDriver> drivers)
        {
            IFiscalPrinter? printer = null;
            var unknownDeviceConnectedToChannel = true;
            var positionInList = 1;
            var detectionTask = Task.Run(async () =>
            {
                foreach (var driver in drivers)
                {
                    try
                    {
                        var uri = $"{driver.DriverName}.{transport.TransportName}://{channel.Descriptor}";
                        Log.Information($"Probing ({positionInList++}/{drivers.Count}){uri}...");

                        printer = await Task<IFiscalPrinter>.Run(() => driver.Connect(channel, ServiceOptions));
                        printer.DeviceInfo.Uri = uri;

                        // We found our driver, so do not test more
                        unknownDeviceConnectedToChannel = false;
                        Log.Information($"Successfully detected {uri}.");
                        break;
                    }
                    catch (TimeoutException ex)
                    {
                        // Timeout occured while connecting. Skip this transport address.
                        Log.Error($"Timeout occured: {ex.Message}");
                    }
                    catch (InvalidResponseException ex)
                    {
                        // If speed not matched, then skip this transport address detection.
                        if (ex.Message.Contains("communication speed not match"))
                            break;
                        // Autodetect probe not passed for this channel. No response.
                        Log.Information($"Device at {channel.Descriptor} incompatible with protocol {driver.DriverName}: {ex.Message}");
                    }
                    catch (InvalidDeviceInfoException ex)
                    {
                        // Autodetect probe not passed for this channel. Invalid device.
                        Log.Information($"Device at {channel.Descriptor} incompatible with protocol {driver.DriverName}: invalid device info returned ({ex.Message}).");
                    }
                    catch (FileNotFoundException)
                    {
                        // Port not exists
                        break;
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Unexpected error: {ex.Message}");
                    }
                }
            });

            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(ServiceOptions.DetectionTimeout));

            var completedTask = await Task.WhenAny(detectionTask, timeoutTask);

            if (completedTask == timeoutTask)
            {
                Log.Error($"Detection for channel {channel.Descriptor} timed out after {ServiceOptions.DetectionTimeout} seconds.");
                return null;
            }

            if (unknownDeviceConnectedToChannel)
            {
                // We did not recognize the device, so drop that channel 
                // and leave it available for others
                // transport.Drop(channel);   // hangs here if device driver problem occure
            }
            Log.Information($"Probing finished for {channel.Descriptor}.");
            return printer;
        }

        /// <summary>
        /// Returns the available fiscal printers.
        /// </summary>
        /// <returns>The available fiscal printers.</returns>
        public IDictionary<string, IFiscalPrinter> DetectAvailablePrinters(IEnumerable<string> excludedPorts)
        {
            var fp = new Dictionary<string, IFiscalPrinter>();
            var transportDrivers = new Dictionary<Transport, List<FiscalPrinterDriver>>();

            foreach (var (driver, transport) in protocols.Values)
            {
                if (!transportDrivers.ContainsKey(transport))
                {
                    transportDrivers[transport] = new List<FiscalPrinterDriver>();
                }

                transportDrivers[transport].Add(driver);
            }

            List<Task<IFiscalPrinter?>> listOfTasks = new List<Task<IFiscalPrinter?>>();
            foreach (KeyValuePair<Transport, List<FiscalPrinterDriver>> td in transportDrivers)
            {
                var transport = td.Key;
                var drivers = td.Value;
                foreach (var (address, _) in transport.GetAvailableAddresses())
                {
                    if ( excludedPorts.ToList().Contains(address))
                    {
                        Log.Information($"Port {address} is excluded from probing.");
                        continue;
                    }

                    try
                    {
                        var channel = transport.OpenChannel(address);
                        listOfTasks.Add(DetectPrinterAsync(channel, transport, drivers));
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Cannot open channel {address}: {ex.Message}");
                    }
                }
            }

            try
            {
                var task = (Task.WhenAll<IFiscalPrinter?>(listOfTasks));
                task.Wait();
                foreach (var printer in task.Result)
                {
                    if (printer != null)
                    {
                        fp.Add(printer.DeviceInfo.Uri, printer);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Probing error: {ex.Message}");
            }

            return fp;
        }

        private static readonly Regex uriPattern = new Regex(
            @"^(?<protocol>.+)://(?<address>.+)$");

        public static bool IsMaskedDeviceUri(string? deviceUri) => TcpDeviceUri.IsMasked(deviceUri);

        public static bool HasDeviceUriSecret(string? deviceUri) => TcpDeviceUri.HasSecret(deviceUri);

        public static bool MightContainDeviceUri(string? text)
        {
            return text != null && text.IndexOf("://", StringComparison.Ordinal) >= 0;
        }

        public static bool MightContainDeviceUriSecret(string? text) => TcpDeviceUri.MightContainSecret(text);

        public static string? RedactDeviceUri(string? deviceUri) => TcpDeviceUri.Redact(deviceUri);

        public static string RedactDeviceUrisInText(string? text) => TcpDeviceUri.RedactInText(text);

        internal bool TryValidateDeviceUri(string? deviceUri)
        {
            if (!TryGetRegisteredProtocol(deviceUri, out _, out var protocol))
            {
                return false;
            }

            return protocol.transport is not TcpTransport tcp
                || tcp.TryParseDeviceUri(deviceUri!, out _);
        }

        internal bool TryRestoreDeviceUriSecret(
            string existingDeviceUri,
            string requestedDeviceUri,
            out string deviceUriToStore)
        {
            deviceUriToStore = requestedDeviceUri;
            if (!TryGetRegisteredProtocol(requestedDeviceUri, out var requestedScheme, out var requestedProtocol))
            {
                return false;
            }

            if (requestedProtocol.transport is not TcpTransport requestedTcp)
            {
                return true;
            }

            if (!requestedTcp.TryParseDeviceUri(requestedDeviceUri, out var requestedParsed))
            {
                return false;
            }

            if (!requestedParsed.IsMaskedPassword)
            {
                return true;
            }

            if (!TryGetTcpParsed(existingDeviceUri, out var existingScheme, out _, out var existingParsed)
                || !string.Equals(requestedScheme, existingScheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    requestedParsed.Endpoint.Key,
                    existingParsed.Endpoint.Key,
                    StringComparison.OrdinalIgnoreCase)
                || !existingParsed.PasswordSupplied
                || string.IsNullOrEmpty(existingParsed.Password)
                || existingParsed.IsMaskedPassword)
            {
                return false;
            }

            deviceUriToStore = requestedParsed.RestorePassword(existingParsed.Password);
            return true;
        }

        /// <summary>
        /// <para>
        /// Connects to the fiscal printer with the specified device URI.
        /// 
        /// The Uri is in format "protocol://address". For example:
        /// </para>
        /// <para>
        /// bg.dy.json.http://printeraddress
        /// </para>
        /// </summary>
        /// <param name="deviceUri">The URI of the fiscal printer device.</param>
        /// <param name="autoDetect">While parsing the raw device info, driver tries to autodetect the protocol compliance.</param>
        /// <param name="options">Options for the printer.</param>
        /// <returns>
        /// The fiscal printer object.
        /// </returns>
        /// <exception cref="InvalidOperationException">When the printer is not found or the URI is not correctly formatted.</exception>
        public IFiscalPrinter Connect(string deviceUri, ServiceOptions serviceOptions, bool autoDetect = true, IDictionary<string, string>? options = null)
        {
            var match = uriPattern.Match(deviceUri);
            if (!match.Success)
            {
                throw new FormatException($"'{deviceUri}' is not recognized as valid device URI (protocol://address)");
            }

            var protocolName = match.Groups["protocol"].Value;
            var address = match.Groups["address"].Value;
            if (!protocols.TryGetValue(protocolName, out var protocol))
            {
                throw new InvalidOperationException($"Unknown protocol '{protocolName}'.");
            }

            var driver = protocol.driver;
            var transport = protocol.transport;
            var uriForLog = RedactDeviceUri(deviceUri) ?? TcpDeviceUri.RedactedPlaceholder;
            IChannel? channel = null;

            try
            {
                if (transport is TcpTransport tcpTransport)
                {
                    if (!tcpTransport.TryParseDeviceUri(deviceUri, out var parsedDeviceUri)
                        || parsedDeviceUri.IsMaskedPassword)
                    {
                        throw new FormatException("Invalid TCP device URI.");
                    }

                    // Detection starts a fresh TCP session with the current configuration password.
                    tcpTransport.CloseEndpoint(parsedDeviceUri.Endpoint);
                    channel = tcpTransport.OpenChannel(parsedDeviceUri);
                }
                else
                {
                    channel = transport.OpenChannel(address);
                }

                var uri = $"{driver.DriverName}.{transport.TransportName}://{channel.Descriptor}";
                var printer = driver.Connect(channel, serviceOptions, autoDetect, options);
                printer.DeviceInfo.Uri = uri;
                return printer;
            }
            catch (Exception ex)
            {
                if (transport is TcpTransport && channel != null)
                {
                    try
                    {
                        transport.Drop(channel);
                    }
                    catch (Exception cleanupException)
                    {
                        Log.Error($"Cannot drop failed TCP channel: {cleanupException.GetType().Name}");
                    }
                }

                Log.Error($"Cannot connect to {uriForLog}: {DescribeDeviceError(deviceUri, ex)}");
                throw;
            }
        }

        internal string DescribeDeviceError(string deviceUri, Exception exception)
        {
            var message = exception.Message;
            if (MightContainDeviceUriSecret(deviceUri))
            {
                if (!TryGetTcpParsed(deviceUri, out _, out _, out var parsedDeviceUri))
                {
                    message = "The device URI contains invalid credential syntax.";
                }
                else if (!parsedDeviceUri.IsMaskedPassword
                    && !string.IsNullOrEmpty(parsedDeviceUri.Password))
                {
                    message = message.Replace(
                        parsedDeviceUri.Password,
                        TcpDeviceUri.SecretMask,
                        StringComparison.Ordinal);
                }
            }

            return $"{exception.GetType().Name}: {TcpDeviceUri.RedactInText(message)}";
        }

        private bool TryGetTcpParsed(
            string? deviceUri,
            out string protocolName,
            out TcpTransport tcp,
            out ParsedTcpDeviceUri parsedDeviceUri)
        {
            protocolName = string.Empty;
            tcp = null!;
            parsedDeviceUri = null!;
            if (!TryGetRegisteredProtocol(deviceUri, out protocolName, out var protocol)
                || protocol.transport is not TcpTransport tcpTransport
                || !tcpTransport.TryParseDeviceUri(deviceUri!, out parsedDeviceUri))
            {
                return false;
            }

            tcp = tcpTransport;
            return true;
        }

        private bool TryGetRegisteredProtocol(
            string? deviceUri,
            out string protocolName,
            out (FiscalPrinterDriver driver, Transport transport) protocol)
        {
            protocolName = string.Empty;
            protocol = default;
            if (string.IsNullOrEmpty(deviceUri))
            {
                return false;
            }

            var match = uriPattern.Match(deviceUri);
            if (!match.Success)
            {
                return false;
            }

            protocolName = match.Groups["protocol"].Value;
            return protocols.TryGetValue(protocolName, out protocol);
        }

        private readonly Dictionary<string, (FiscalPrinterDriver driver, Transport transport)> protocols =
            new Dictionary<string, (FiscalPrinterDriver driver, Transport transport)>(StringComparer.OrdinalIgnoreCase);

        public ServiceOptions ServiceOptions { get; }
    }
}