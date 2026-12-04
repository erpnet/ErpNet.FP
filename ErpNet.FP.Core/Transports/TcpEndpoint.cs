#nullable enable
namespace ErpNet.FP.Core.Transports
{
    using System;
    using System.Globalization;

    /// <summary>
    /// A normalized TCP endpoint shared by all transports that reach the same physical device.
    /// </summary>
    internal sealed class TcpEndpoint
    {
        private TcpEndpoint(string hostName, int port)
        {
            HostName = hostName;
            Port = port;
            Address = string.Concat(hostName, ":", port.ToString(CultureInfo.InvariantCulture));
        }

        public string HostName { get; }

        public int Port { get; }

        public string Address { get; }

        public string Key => Address;

        public static bool TrySplitDeviceUri(
            string deviceUri,
            out string scheme,
            out string authority,
            out string? query,
            out bool querySupplied)
        {
            scheme = string.Empty;
            authority = string.Empty;
            query = null;
            querySupplied = false;

            var schemeSeparator = deviceUri.IndexOf("://", StringComparison.Ordinal);
            if (schemeSeparator < 0)
            {
                return false;
            }

            scheme = deviceUri.Substring(0, schemeSeparator);
            var address = deviceUri.Substring(schemeSeparator + 3);
            var querySeparator = address.IndexOf('?');
            if (querySeparator >= 0)
            {
                authority = address.Substring(0, querySeparator);
                query = address.Substring(querySeparator + 1);
                querySupplied = true;
            }
            else
            {
                authority = address;
            }

            return authority.Length > 0;
        }

        public static bool TryParse(
            string address,
            int defaultPort,
            int? requiredPort,
            out TcpEndpoint endpoint)
        {
            endpoint = null!;
            if (string.IsNullOrWhiteSpace(address)
                || defaultPort <= 0
                || defaultPort > 65535
                || address.IndexOfAny(new[] { '/', '\\', '?', '#', '@' }) >= 0)
            {
                return false;
            }

            var separator = address.IndexOf(':');
            string hostName;
            string portText;
            if (separator < 0)
            {
                hostName = address;
                portText = string.Empty;
            }
            else
            {
                if (address.IndexOf(':', separator + 1) >= 0)
                {
                    return false;
                }

                hostName = address.Substring(0, separator);
                portText = address.Substring(separator + 1);
            }

            if (hostName.Length == 0)
            {
                return false;
            }

            for (var index = 0; index < hostName.Length; index++)
            {
                if (char.IsWhiteSpace(hostName[index]))
                {
                    return false;
                }
            }

            var port = defaultPort;
            if (portText.Length > 0
                && !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port))
            {
                return false;
            }

            if (port <= 0 || port > 65535 || (requiredPort.HasValue && port != requiredPort.Value))
            {
                return false;
            }

            endpoint = new TcpEndpoint(hostName.ToLowerInvariant(), port);
            return true;
        }
    }
}
