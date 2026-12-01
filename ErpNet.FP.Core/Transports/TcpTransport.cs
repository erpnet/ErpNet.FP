namespace ErpNet.FP.Core.Transports
{
    using System;
    using System.Collections.Generic;
    using System.Net.Sockets;
    using System.Text;
    using Serilog;

    /// <summary>
    /// TCP/IP transport.
    /// </summary>
    /// <seealso cref="ErpNet.FP.Core.Transport" />
    public class TcpTransport : Transport
    {
        public override string TransportName => "tcp";

        protected readonly int DefaultPort = 9100;

        private readonly IDictionary<string, TcpTransport.Channel?> openedChannels =
            new Dictionary<string, TcpTransport.Channel?>();

        public override IChannel OpenChannel(string address)
        {
            return OpenChannelWithPassword(address, null);
        }

        protected IChannel OpenChannelWithPassword(string address, string? connectionPassword)
        {
            var channelKey = NormalizeAddress(address);
            lock (openedChannels)
            {
                if (openedChannels.TryGetValue(channelKey, out Channel? channel))
                {
                    if (channel == null)
                    {
                        throw new TimeoutException("disabled due to timeout");
                    }

                    // Keep the cached channel, but re-authenticate it: the next write reconnects.
                    channel.Reauthenticate(connectionPassword);
                    return channel;
                }

                try
                {
                    var (hostName, port) = ParseAddress(channelKey);
                    channel = new Channel(hostName, port, connectionPassword);
                    openedChannels.Add(channelKey, channel);
                    return channel;
                }
                catch (TimeoutException)
                {
                    openedChannels.Add(channelKey, null);
                    throw;
                }
            }
        }

        public override void InvalidateChannel(string deviceUri)
        {
            if (!TcpDeviceUri.TryGetAddress(deviceUri, out var address))
            {
                return;
            }

            try
            {
                InvalidateAddress(address);
            }
            catch (Exception ex)
            {
                // Invalidation is best effort and must never mask the original error.
                Log.Error($"Cannot invalidate TCP channel: {ex.GetType().Name}");
            }
        }

        protected void InvalidateAddress(string address)
        {
            var channelKey = NormalizeAddress(address);
            Channel? channel;
            lock (openedChannels)
            {
                if (!openedChannels.TryGetValue(channelKey, out channel))
                {
                    return;
                }

                openedChannels.Remove(channelKey);
            }

            CloseChannel(channelKey, channel);
        }

        private static void CloseChannel(string channelKey, Channel? channel)
        {
            if (channel == null)
            {
                return;
            }

            try
            {
                channel.Close();
            }
            catch (Exception ex)
            {
                Log.Error($"Cannot close TCP channel {channelKey}: {ex.GetType().Name}");
            }
        }
        public override void Drop(IChannel channel)
        {
            ((Channel)channel).Close();
        }

        protected string NormalizeAddress(string address)
        {
            var querySeparator = address.IndexOf('?');
            var hostAndPort = querySeparator >= 0 ? address.Substring(0, querySeparator) : address;
            var (hostName, port) = ParseAddress(hostAndPort);
            return $"{hostName}:{port}";
        }

        protected (string, int) ParseAddress(string address)
        {
            var parts = address.Split(':');
            var hostName = parts[0];
            if (parts.Length < 2 || string.IsNullOrEmpty(parts[1]))
            {
                return (hostName, DefaultPort);
            }

            return (hostName, int.Parse(parts[1]));
        }

        public class Channel : IChannel
        {
            private TcpClient tcpClient;
            private NetworkStream netStream;

            private string HostName { get; }
            private int Port { get; }
            private string? ConnectionPassword { get; set; }

            public string Descriptor => $"{HostName}:{Port}";

            public string? CredentialFingerprint => TcpDeviceUri.FingerprintSecret(ConnectionPassword);

            internal void Reauthenticate(string? connectionPassword)
            {
                if (string.Equals(ConnectionPassword, connectionPassword, StringComparison.Ordinal))
                {
                    return;
                }

                ConnectionPassword = connectionPassword;
                Close();
            }


            public Channel(string hostName, int port)
                : this(hostName, port, null)
            {
            }

            internal Channel(string hostName, int port, string? connectionPassword)
            {
                HostName = hostName;
                Port = port;
                ConnectionPassword = connectionPassword;
                tcpClient = new TcpClient();
                netStream = ConnectAndGetStream();
            }

            protected NetworkStream ConnectAndGetStream()
            {
                var task = tcpClient.ConnectAsync(HostName, Port);
                if (task.Wait(Math.Max(200, tcpClient.ReceiveTimeout)))
                {
                    NetworkStream stream;
                    try
                    {
                        stream = tcpClient.GetStream();
                    }
                    catch
                    {
                        tcpClient.Dispose();
                        throw;
                    }

                    try
                    {
                        if (ConnectionPassword != null)
                        {
                            var passwordBytes = Encoding.UTF8.GetBytes(ConnectionPassword);
                            var authenticationBytes = new byte[passwordBytes.Length + 1];
                            Array.Copy(passwordBytes, authenticationBytes, passwordBytes.Length);
                            authenticationBytes[authenticationBytes.Length - 1] = 0x0A;
                            stream.Write(authenticationBytes, 0, authenticationBytes.Length);
                        }
                        return stream;
                    }
                    catch
                    {
                        stream.Dispose();
                        tcpClient.Dispose();
                        throw;
                    }
                }
                var errorMessage = $"Timeout occured while connecting to {HostName}:{Port}";
                Log.Error(errorMessage);
                throw new TimeoutException(errorMessage);
            }

            public void Dispose()
            {
                Close();
            }

            public void Close()
            {
                tcpClient.Close();
                // Closing the tcpClient instance does not close the network stream.
                netStream.Close();
            }

            /// <summary>
            /// Reads data from the tcp connection.
            /// </summary>
            /// <returns>The data which was read.</returns>
            public byte[] Read()
            {
                var buffer = new byte[tcpClient.ReceiveBufferSize];
                var task = netStream.ReadAsync(buffer, 0, buffer.Length);
                if (task.Wait(netStream.ReadTimeout))
                {
                    var result = new byte[task.Result];
                    Array.Copy(buffer, result, task.Result);
                    return result;
                }
                var errorMessage = $"Timeout occured while reading from tcp connection {HostName}:{Port}";
                Log.Error(errorMessage);
                throw new TimeoutException(errorMessage);
            }

            private void Reconnect()
            {
                try
                {
                    Close();
                }
                finally
                {
                    // Closing TcpClient disposes instance
                    tcpClient = new TcpClient();
                    netStream = ConnectAndGetStream();
                }
            }

            /// <summary>
            /// Writes the specified data to the tcp connection.
            /// </summary>
            /// <param name="data">The data to write.</param>
            public void Write(byte[] data)
            {
                if (!tcpClient.Connected)
                {
                    try
                    {
                        Reconnect();
                    } 
                    catch (Exception inner)
                    {
                        var errorMessage = $"Cannot reconnect to {HostName}:{Port}";
                        Log.Error(errorMessage);
                        throw new TimeoutException(errorMessage, inner);
                    }
                }
                var bytesToWrite = data.Length;
                while (bytesToWrite > 0)
                {
                    var writeSize = Math.Min(bytesToWrite, tcpClient.SendBufferSize);
                    var task = netStream.WriteAsync(
                        data,
                        data.Length - bytesToWrite,
                        writeSize
                    );
                    if (task.Wait(netStream.WriteTimeout))
                    {
                        bytesToWrite -= writeSize;
                    }
                    else
                    {
                        var errorMessage = $"Timeout occured while writing to tcp connection {HostName}:{Port}";
                        Log.Error(errorMessage);
                        throw new TimeoutException(errorMessage);
                    }
                }
            }
        }

    }
}