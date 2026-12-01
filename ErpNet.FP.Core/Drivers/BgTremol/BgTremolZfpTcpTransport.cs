namespace ErpNet.FP.Core.Drivers.BgTremol
{
    using System;
    using ErpNet.FP.Core.Transports;

    /// <summary>
    /// TCP transport for TREMOL ZFP devices. The ZFP protocol accepts an optional connection password,
    /// which is written to the socket right after connecting, terminated with 0x0A.
    /// The password is the optional third part of the address: host[:port[:password]].
    /// </summary>
    public class BgTremolZfpTcpTransport : TcpTransport
    {
        public override IChannel OpenChannel(string address)
        {
            if (!TrySplitPassword(address, out var hostAndPort, out var password))
            {
                throw new FormatException("TREMOL TCP address must be host[:port[:password]]");
            }

            return OpenChannelWithPassword(hostAndPort, password);
        }

        public override void InvalidateChannel(string deviceUri)
        {
            if (!TcpDeviceUri.TryGetAddress(deviceUri, out var address)
                || !TrySplitPassword(address, out var hostAndPort, out _))
            {
                return;
            }

            InvalidateAddress(hostAndPort);
        }

        private static bool TrySplitPassword(string address, out string hostAndPort, out string? password)
        {
            hostAndPort = address;
            password = null;

            if (string.IsNullOrEmpty(address))
            {
                return false;
            }

            var querySeparator = address.IndexOf('?');
            if (querySeparator >= 0)
            {
                hostAndPort = address.Substring(0, querySeparator);
                var query = address.Substring(querySeparator + 1);
                const string prefix = "password=";
                if (query.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var rawPassword = query.Substring(prefix.Length);
                    if (rawPassword.Length > 0 && rawPassword.IndexOf('&') < 0)
                    {
                        var decodedPassword = Uri.UnescapeDataString(rawPassword);
                        if (decodedPassword.Length > 0)
                        {
                            password = decodedPassword;
                        }
                    }
                }
            }

            if (hostAndPort.Length == 0)
            {
                return false;
            }

            var hostSeparator = hostAndPort.IndexOf(':');
            if (hostSeparator < 0)
            {
                return true;
            }

            var host = hostAndPort.Substring(0, hostSeparator);
            var port = hostAndPort.Substring(hostSeparator + 1);
            return host.Length > 0 && (port.Length == 0 || int.TryParse(port, out _));
        }
    }
}
