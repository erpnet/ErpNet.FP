namespace ErpNet.FP.Core
{
    using System;

    /// <summary>
    /// Represents a concrete transport channel, created from a <see cref="Transport"/>.
    /// </summary>
    public interface IChannel
    {
        /// <summary>
        /// Reads data from the transport channel.
        /// </summary>
        /// <returns>The data which was read.</returns>
        Byte[] Read();

        /// <summary>
        /// Writes the specified data to the transport channel.
        /// </summary>
        /// <param name="data">The data to write.</param>
        void Write(Byte[] data);
        string Descriptor { get; }

        /// <summary>
        /// Gets an optional fingerprint of the credentials used to authenticate the channel.
        /// It never contains the secret and is only used to scope cached device information.
        /// </summary>
        string? CredentialFingerprint => null;
    }
}
