#nullable enable
namespace ErpNet.FP.Core.Transports
{
    using System;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Conservatively redacts password parameters from TCP device URI text.
    /// Endpoint and authentication validation are owned by the registered TCP transport.
    /// </summary>
    public static class TcpDeviceUri
    {
        public const string SecretMask = "<password>";
        public const string RedactedPlaceholder = "<redacted>";

        private const string TokenTrailingCharacters = ".,;)]}\"'";

        private static readonly Regex deviceUriInTextPattern = new Regex(
            @"[a-zA-Z][a-zA-Z0-9+.\-]*://[^\s<>]+(?:<password>)?",
            RegexOptions.IgnoreCase);

        private static readonly Regex passwordParameterPattern = new Regex(
            @"(?<separator>^|&)password\s*=(?!&|$)[^&]*",
            RegexOptions.IgnoreCase);

        private static readonly Regex maskedPasswordPattern = new Regex(
            @"(?:^|&)password\s*=<password>(?:&|$)",
            RegexOptions.IgnoreCase);

        public static bool IsTcpScheme(string? scheme)
        {
            return scheme != null && scheme.EndsWith(".tcp", StringComparison.OrdinalIgnoreCase);
        }

        public static bool HasSecret(string? deviceUri)
        {
            return MightContainSecret(deviceUri);
        }

        public static bool IsMasked(string? deviceUri)
        {
            if (!TryGetTcpQuery(deviceUri, out var query))
            {
                return false;
            }

            return maskedPasswordPattern.IsMatch(query);
        }

        public static bool MightContainSecret(string? text)
        {
            if (text == null || text.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                return false;
            }

            foreach (Match match in deviceUriInTextPattern.Matches(text))
            {
                var token = match.Value;
                var schemeSeparator = token.IndexOf("://", StringComparison.Ordinal);
                if (schemeSeparator < 0 || !IsTcpScheme(token.Substring(0, schemeSeparator)))
                {
                    continue;
                }

                var querySeparator = token.IndexOf('?', schemeSeparator + 3);
                if (querySeparator >= 0
                    && passwordParameterPattern.IsMatch(token.Substring(querySeparator + 1)))
                {
                    return true;
                }
            }

            return false;
        }

        public static string? Redact(string? deviceUri)
        {
            if (deviceUri == null)
            {
                return null;
            }

            var schemeSeparator = deviceUri.IndexOf("://", StringComparison.Ordinal);
            if (schemeSeparator < 0 || !IsTcpScheme(deviceUri.Substring(0, schemeSeparator)))
            {
                return deviceUri;
            }

            var querySeparator = deviceUri.IndexOf('?', schemeSeparator + 3);
            if (querySeparator < 0)
            {
                return deviceUri;
            }

            var query = deviceUri.Substring(querySeparator + 1);
            if (!passwordParameterPattern.IsMatch(query))
            {
                return deviceUri;
            }

            var redactedQuery = passwordParameterPattern.Replace(
                query,
                match => match.Groups["separator"].Value + "password=" + SecretMask);
            return deviceUri.Substring(0, querySeparator + 1) + redactedQuery;
        }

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
                return (Redact(core) ?? RedactedPlaceholder) + trailing;
            });
        }

        private static bool TryGetTcpQuery(string? deviceUri, out string query)
        {
            query = string.Empty;
            if (deviceUri == null)
            {
                return false;
            }

            var schemeSeparator = deviceUri.IndexOf("://", StringComparison.Ordinal);
            if (schemeSeparator < 0 || !IsTcpScheme(deviceUri.Substring(0, schemeSeparator)))
            {
                return false;
            }

            var querySeparator = deviceUri.IndexOf('?', schemeSeparator + 3);
            if (querySeparator < 0)
            {
                return false;
            }

            query = deviceUri.Substring(querySeparator + 1);
            return true;
        }
    }
}