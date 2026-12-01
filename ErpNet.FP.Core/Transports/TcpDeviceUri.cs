namespace ErpNet.FP.Core.Transports
{
    using System;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Parses and redacts TCP device Uris of the form <c>scheme://host[:port][?password=secret]</c>.
    /// A missing or empty port means <see cref="DefaultPort"/>; the password is an optional,
    /// percent-encoded query parameter and is never exposed.
    /// </summary>
    public static class TcpDeviceUri
    {
        public const int DefaultPort = 9100;
        public const string SecretMask = "<password>";
        public const string RedactedPlaceholder = "<redacted>";

        private const string PasswordParameter = "password=";
        private const string TokenTrailingCharacters = ".,;)]}\"'";

        private static readonly Regex deviceUriInTextPattern = new Regex(
            @"[a-zA-Z][a-zA-Z0-9+.\-]*://[^\s""'<>]+",
            RegexOptions.IgnoreCase);

        /// <summary>
        /// Gets a value indicating whether the scheme belongs to a TCP device transport.
        /// </summary>
        public static bool IsTcpScheme(string? scheme)
        {
            return scheme != null && scheme.EndsWith(".tcp", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Parses a TCP device Uri. Returns false for non-TCP Uris and for malformed TCP Uris.
        /// The password query parameter is decoded; any other query content is rejected.
        /// </summary>
        public static bool TryParse(
            string? deviceUri,
            out string scheme,
            out string host,
            out string portText,
            out int port,
            out string? secret,
            out bool secretSupplied)
        {
            scheme = string.Empty;
            host = string.Empty;
            portText = string.Empty;
            port = DefaultPort;
            secret = null;
            secretSupplied = false;

            if (deviceUri == null)
            {
                return false;
            }

            var schemeSeparator = deviceUri.IndexOf("://", StringComparison.Ordinal);
            if (schemeSeparator < 0)
            {
                return false;
            }

            scheme = deviceUri.Substring(0, schemeSeparator);
            if (!IsTcpScheme(scheme))
            {
                return false;
            }

            var address = deviceUri.Substring(schemeSeparator + 3);
            string authority;
            string? query = null;
            var querySeparator = address.IndexOf('?');
            if (querySeparator >= 0)
            {
                authority = address.Substring(0, querySeparator);
                query = address.Substring(querySeparator + 1);
            }
            else
            {
                authority = address;
            }

            var hostEnd = authority.IndexOf(':');
            if (hostEnd < 0)
            {
                host = authority;
            }
            else
            {
                host = authority.Substring(0, hostEnd);
                portText = authority.Substring(hostEnd + 1);
            }

            if (host.Length == 0)
            {
                return false;
            }

            if (portText.Length > 0)
            {
                if (!int.TryParse(portText, out port) || port <= 0 || port > 65535)
                {
                    return false;
                }
            }

            if (query == null)
            {
                return true;
            }

            if (!query.StartsWith(PasswordParameter, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var rawSecret = query.Substring(PasswordParameter.Length);
            if (rawSecret.IndexOf('&') >= 0)
            {
                // Additional parameters (or a duplicated password) are not supported.
                return false;
            }

            if (rawSecret.Length > 0)
            {
                var decodedSecret = Uri.UnescapeDataString(rawSecret);
                if (decodedSecret.Length > 0)
                {
                    secret = decodedSecret;
                    secretSupplied = true;
                }
            }

            return true;
        }

        /// <summary>
        /// Returns true when both Uris address the same transport channel (<c>host:port</c>).
        /// The scheme and the secret are logical settings, not part of the channel identity.
        /// </summary>
        public static bool HasSameConnection(string? firstDeviceUri, string? secondDeviceUri)
        {
            return TryParse(firstDeviceUri, out _, out var firstHost, out _, out var firstPort, out _, out _)
                && TryParse(secondDeviceUri, out _, out var secondHost, out _, out var secondPort, out _, out _)
                && string.Equals(firstHost, secondHost, StringComparison.OrdinalIgnoreCase)
                && firstPort == secondPort;
        }

        /// <summary>
        /// Returns true when the cached channel of <paramref name="previousDeviceUri"/> must be retired:
        /// the connection identity changed and no other printer uses the old connection.
        /// </summary>
        public static bool NeedsChannelRetirement(
            string previousDeviceUri,
            string storedDeviceUri,
            System.Collections.Generic.IEnumerable<string> otherDeviceUris)
        {
            if (HasSameConnection(previousDeviceUri, storedDeviceUri))
            {
                return false;
            }

            foreach (var otherDeviceUri in otherDeviceUris)
            {
                if (HasSameConnection(otherDeviceUri, previousDeviceUri))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Returns true when both Uris use the same secret. When the secret concept does not apply,
        /// the Uris are treated as equal.
        /// </summary>
        public static bool HasSameSecret(string? firstDeviceUri, string? secondDeviceUri)
        {
            if (!TryParse(firstDeviceUri, out _, out _, out _, out _, out var firstSecret, out var firstSupplied)
                || !TryParse(secondDeviceUri, out _, out _, out _, out _, out var secondSecret, out var secondSupplied))
            {
                return true;
            }

            return firstSupplied == secondSupplied
                && string.Equals(firstSecret, secondSecret, StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns a short CRC32 fingerprint of the secret, or null when there is no secret.
        /// Used only to detect that a credential changed.
        /// </summary>
        public static string? FingerprintSecret(string? secret)
        {
            if (string.IsNullOrEmpty(secret))
            {
                return null;
            }

            var crc = 0xFFFFFFFFu;
            foreach (var b in System.Text.Encoding.UTF8.GetBytes(secret))
            {
                crc ^= b;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }

            return $"{~crc:x8}";
        }

        public static bool HasSecret(string? deviceUri)
        {
            return TryParse(deviceUri, out _, out _, out _, out _, out _, out var secretSupplied)
                && secretSupplied;
        }

        public static bool IsMasked(string? deviceUri)
        {
            return TryParse(deviceUri, out _, out _, out _, out _, out var secret, out var secretSupplied)
                && secretSupplied
                && string.Equals(secret, SecretMask, StringComparison.Ordinal);
        }

        /// <summary>
        /// Masks the secret of a TCP device Uri. Returns null when the Uri looks like a TCP device Uri
        /// but cannot be represented safely in the canonical masked form.
        /// </summary>
        public static string? Redact(string? deviceUri)
        {
            if (deviceUri == null)
            {
                return null;
            }

            if (TryParse(
                deviceUri,
                out var scheme,
                out var host,
                out var portText,
                out _,
                out _,
                out var secretSupplied))
            {
                if (!secretSupplied)
                {
                    return deviceUri;
                }

                return $"{BuildAddress(scheme, host, portText)}?password={SecretMask}";
            }

            return MightContainSecret(deviceUri) ? null : deviceUri;
        }

        /// <summary>
        /// Heuristically detects a TCP device Uri that may carry a secret, even when it is malformed.
        /// </summary>
        public static bool MightContainSecret(string? text)
        {
            if (text == null)
            {
                return false;
            }

            var schemeSeparator = text.IndexOf("://", StringComparison.Ordinal);
            if (schemeSeparator < 0 || !IsTcpScheme(text.Substring(0, schemeSeparator)))
            {
                return false;
            }

            return text.IndexOf("?password=", schemeSeparator + 3, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Masks all TCP device Uri secrets inside a free-text message.
        /// </summary>
        public static string RedactInText(string? text)
        {
            if (text == null)
            {
                return string.Empty;
            }

            if (text.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                return text;
            }

            return deviceUriInTextPattern.Replace(text, match =>
            {
                var token = match.Value;
                var coreEnd = token.Length;
                while (coreEnd > 0 && TokenTrailingCharacters.IndexOf(token[coreEnd - 1]) >= 0)
                {
                    coreEnd--;
                }

                var trailing = token.Substring(coreEnd);
                var core = token.Substring(0, coreEnd);
                var redacted = Redact(core) ?? RedactedPlaceholder;
                return redacted + trailing;
            });
        }

        /// <summary>
        /// Builds the Uri to store. A masked secret is restored from the existing configuration
        /// only when the requested Uri points to the same host.
        /// </summary>
        public static bool TryRestoreSecret(
            string existingDeviceUri,
            string requestedDeviceUri,
            out string deviceUriToStore)
        {
            deviceUriToStore = requestedDeviceUri;

            if (!TryParse(
                requestedDeviceUri,
                out var scheme,
                out var host,
                out var portText,
                out _,
                out var requestedSecret,
                out var requestedSecretSupplied))
            {
                // Not a TCP device Uri - keep it as requested. A malformed TCP Uri is rejected.
                return !MightContainSecret(requestedDeviceUri);
            }

            if (!requestedSecretSupplied)
            {
                return true;
            }

            if (!string.Equals(requestedSecret, SecretMask, StringComparison.Ordinal))
            {
                return true;
            }

            if (!TryParse(
                    existingDeviceUri,
                    out _,
                    out var existingHost,
                    out _,
                    out _,
                    out var existingSecret,
                    out var existingSecretSupplied)
                || !existingSecretSupplied
                || !string.Equals(existingHost, host, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            deviceUriToStore = $"{BuildAddress(scheme, host, portText)}?password={Uri.EscapeDataString(existingSecret!)}";
            return true;
        }

        /// <summary>
        /// Returns the raw address part (<c>host[:port]</c>, without the query) of a device Uri.
        /// </summary>
        public static bool TryGetAddress(string deviceUri, out string address)
        {
            address = string.Empty;
            var schemeSeparator = deviceUri.IndexOf("://", StringComparison.Ordinal);
            if (schemeSeparator < 0)
            {
                return false;
            }

            address = deviceUri.Substring(schemeSeparator + 3);
            var querySeparator = address.IndexOf('?');
            if (querySeparator >= 0)
            {
                address = address.Substring(0, querySeparator);
            }

            return address.Length > 0;
        }

        private static string BuildAddress(string scheme, string host, string portText)
        {
            return string.IsNullOrEmpty(portText) ? $"{scheme}://{host}" : $"{scheme}://{host}:{portText}";
        }
    }
}
