#nullable enable
namespace ErpNet.FP.Core.Transports
{
    using System;
    using System.Collections.Generic;
    using System.Net.Sockets;
    using System.Security.Cryptography;
    using System.Text;
    using Serilog;

    internal sealed class ParsedTcpDeviceUri
    {
        public ParsedTcpDeviceUri(string scheme, string authority, TcpEndpoint endpoint, string? password, bool passwordSupplied)
        {
            Scheme = scheme;
            Authority = authority;
            Endpoint = endpoint;
            Password = password;
            PasswordSupplied = passwordSupplied;
        }

        public string Scheme { get; }
        public string Authority { get; }
        public TcpEndpoint Endpoint { get; }
        public string? Password { get; }
        public bool PasswordSupplied { get; }
        public bool IsMaskedPassword => PasswordSupplied && string.Equals(Password, TcpDeviceUri.SecretMask, StringComparison.Ordinal);
        public string? ConnectionPassword => PasswordSupplied && !string.IsNullOrEmpty(Password) && !IsMaskedPassword ? Password : null;

        public string RestorePassword(string password)
        {
            return $"{Scheme}://{Authority}?password={Uri.EscapeDataString(password)}";
        }
    }

    /// <summary>
    /// TCP/IP transport.
    /// </summary>
    /// <seealso cref="ErpNet.FP.Core.Transport" />
    public class TcpTransport : Transport
    {
        public override string TransportName => "tcp";

        protected readonly int DefaultPort = 9100;
        private readonly Dictionary<string, Channel> openedChannels =
            new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);

        private protected virtual bool TryParseTcpDeviceUri(string deviceUri, out ParsedTcpDeviceUri parsedDeviceUri)
        {
            parsedDeviceUri = null!;
            if (!TcpEndpoint.TrySplitDeviceUri(
                    deviceUri,
                    out var scheme,
                    out var authority,
                    out _,
                    out var querySupplied)
                || !TcpDeviceUri.IsTcpScheme(scheme)
                || querySupplied
                || !TcpEndpoint.TryParse(authority, DefaultPort, null, out var endpoint))
            {
                return false;
            }

            parsedDeviceUri = new ParsedTcpDeviceUri(scheme, authority, endpoint, null, false);
            return true;
        }

        private protected virtual bool TryParseEndpointAddress(string address, out TcpEndpoint endpoint)
        {
            return TcpEndpoint.TryParse(address, DefaultPort, null, out endpoint);
        }

        internal bool TryParseDeviceUri(string deviceUri, out ParsedTcpDeviceUri parsedDeviceUri)
        {
            return TryParseTcpDeviceUri(deviceUri, out parsedDeviceUri);
        }

        internal IChannel OpenChannel(ParsedTcpDeviceUri parsedDeviceUri)
        {
            return OpenEndpoint(parsedDeviceUri.Endpoint, parsedDeviceUri.ConnectionPassword);
        }

        internal void CloseEndpoint(TcpEndpoint endpoint)
        {
            Channel? channel;
            lock (openedChannels)
            {
                if (!openedChannels.TryGetValue(endpoint.Key, out channel))
                {
                    return;
                }

                openedChannels.Remove(endpoint.Key);
            }

            if (channel != null)
            {
                try
                {
                    channel.Close();
                }
                catch (Exception ex)
                {
                    Log.Error($"Cannot close TCP channel {endpoint.Address}: {ex.GetType().Name}");
                }
            }
        }

        public override IChannel OpenChannel(string address)
        {
            if (!TryParseEndpointAddress(address, out var endpoint))
            {
                throw new FormatException("Invalid TCP address.");
            }

            return OpenEndpoint(endpoint, null);
        }

        private IChannel OpenEndpoint(TcpEndpoint endpoint, string? connectionPassword)
        {
            lock (openedChannels)
            {
                if (openedChannels.TryGetValue(endpoint.Key, out var current))
                {
                    if (current.IsOpen)
                    {
                        return current;
                    }

                    openedChannels.Remove(endpoint.Key);
                    current.Close();
                }

                var channel = new Channel(endpoint, connectionPassword);
                openedChannels.Add(endpoint.Key, channel);
                return channel;
            }
        }

        public override void Drop(IChannel channel)
        {
            if (channel is Channel tcpChannel)
            {
                CloseEndpoint(tcpChannel.Endpoint);
            }
        }


        public class Channel : IChannel
        {
            private readonly string? connectionPassword;
            private TcpClient? tcpClient;
            private NetworkStream? netStream;

            internal Channel(TcpEndpoint endpoint, string? connectionPassword)
            {
                Endpoint = endpoint;
                this.connectionPassword = connectionPassword;
                tcpClient = new TcpClient();
                netStream = ConnectAndGetStream();
            }

            internal TcpEndpoint Endpoint { get; }
            internal bool IsOpen => tcpClient != null && tcpClient.Connected;
            public string Descriptor => Endpoint.Address;

            protected NetworkStream ConnectAndGetStream()
            {
                var client = tcpClient!;
                var task = client.ConnectAsync(Endpoint.HostName, Endpoint.Port);
                if (!task.Wait(Math.Max(200, client.ReceiveTimeout)))
                {
                    var errorMessage = $"Timeout occured while connecting to {Endpoint.HostName}:{Endpoint.Port}";
                    Log.Error(errorMessage);
                    throw new TimeoutException(errorMessage);
                }

                var stream = client.GetStream();
                if (connectionPassword != null)
                {
                    var passwordBytes = Encoding.UTF8.GetBytes(connectionPassword);
                    var authenticationBytes = new byte[passwordBytes.Length + 1];
                    try
                    {
                        Array.Copy(passwordBytes, authenticationBytes, passwordBytes.Length);
                        authenticationBytes[authenticationBytes.Length - 1] = 0x0A;
                        stream.Write(authenticationBytes, 0, authenticationBytes.Length);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(passwordBytes);
                        CryptographicOperations.ZeroMemory(authenticationBytes);
                    }
                }

                return stream;
            }

            public byte[] Read()
            {
                if (tcpClient == null || netStream == null)
                {
                    throw new ObjectDisposedException(nameof(Channel));
                }

                var buffer = new byte[tcpClient.ReceiveBufferSize];
                var task = netStream.ReadAsync(buffer, 0, buffer.Length);
                if (task.Wait(netStream.ReadTimeout))
                {
                    var result = new byte[task.Result];
                    Array.Copy(buffer, result, task.Result);
                    return result;
                }

                var errorMessage = $"Timeout occured while reading from tcp connection {Endpoint.HostName}:{Endpoint.Port}";
                Log.Error(errorMessage);
                throw new TimeoutException(errorMessage);
            }

            private void Reconnect()
            {
                Close();
                tcpClient = new TcpClient();
                netStream = ConnectAndGetStream();
            }

            public void Write(byte[] data)
            {
                if (tcpClient == null || !tcpClient.Connected)
                {
                    try
                    {
                        Reconnect();
                    }
                    catch (Exception inner)
                    {
                        var errorMessage = $"Cannot reconnect to {Endpoint.HostName}:{Endpoint.Port}";
                        Log.Error(errorMessage);
                        throw new TimeoutException(errorMessage, inner);
                    }
                }

                var bytesToWrite = data.Length;
                while (bytesToWrite > 0)
                {
                    var writeSize = Math.Min(bytesToWrite, tcpClient!.SendBufferSize);
                    var task = netStream!.WriteAsync(data, data.Length - bytesToWrite, writeSize);
                    if (task.Wait(netStream.WriteTimeout))
                    {
                        bytesToWrite -= writeSize;
                    }
                    else
                    {
                        var errorMessage = $"Timeout occured while writing to tcp connection {Endpoint.HostName}:{Endpoint.Port}";
                        Log.Error(errorMessage);
                        throw new TimeoutException(errorMessage);
                    }
                }
            }

            public void Close()
            {
                var client = tcpClient;
                var stream = netStream;
                tcpClient = null;
                netStream = null;

                try
                {
                    client?.Close();
                }
                finally
                {
                    try
                    {
                        stream?.Close();
                    }
                    catch
                    {
                    }
                }
            }

            public void Dispose()
            {
                Close();
            }
        }
    }
}