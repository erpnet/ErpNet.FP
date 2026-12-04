#nullable enable
namespace ErpNet.FP.Core.Drivers.BgTremol
{
    using System;
    using ErpNet.FP.Core.Transports;

    /// <summary>
    /// TCP transport for TREMOL ZFP devices with an optional connection password.
    /// Both registered ZFP protocols use the fixed TCP port 8000.
    /// </summary>
    public class BgTremolZfpTcpTransport : TcpTransport
    {
        private const int TremolPort = 8000;
        private const string PasswordParameter = "password=";

        private protected override bool TryParseTcpDeviceUri(
            string deviceUri,
            out ParsedTcpDeviceUri parsedDeviceUri)
        {
            parsedDeviceUri = null!;
            if (!TcpEndpoint.TrySplitDeviceUri(
                    deviceUri,
                    out var scheme,
                    out var authority,
                    out var query,
                    out var querySupplied)
                || !IsTremolScheme(scheme)
                || !TcpEndpoint.TryParse(authority, TremolPort, TremolPort, out var endpoint))
            {
                return false;
            }

            var passwordSupplied = false;
            string? password = null;
            if (querySupplied && !string.IsNullOrEmpty(query))
            {
                if (!query.StartsWith(PasswordParameter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var rawPassword = query.Substring(PasswordParameter.Length);
                if (rawPassword.IndexOf('&') >= 0)
                {
                    return false;
                }

                try
                {
                    password = Uri.UnescapeDataString(rawPassword);
                    passwordSupplied = true;
                }
                catch (UriFormatException)
                {
                    return false;
                }
            }

            parsedDeviceUri = new ParsedTcpDeviceUri(
                scheme,
                authority,
                endpoint,
                password,
                passwordSupplied);
            return true;
        }

        private protected override bool TryParseEndpointAddress(string address, out TcpEndpoint endpoint)
        {
            return TcpEndpoint.TryParse(address, TremolPort, TremolPort, out endpoint);
        }

        private static bool IsTremolScheme(string scheme)
        {
            return string.Equals(scheme, "bg.zk.zfp.tcp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(scheme, "bg.zk.v2.zfp.tcp", StringComparison.OrdinalIgnoreCase);
        }
    }
}