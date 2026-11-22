using System;
using System.Buffers.Binary;
using System.Net;

namespace Newfarm.Server;

/// <summary>
/// The address a sender is limited and counted under: an IPv4 address whole, and an IPv6 address by its /64.
/// </summary>
/// <remarks>
/// An IPv6 machine is handed a whole /64 and can send from any address in it, so keying the full address gave one machine a
/// fresh allowance, and a fresh share of the session cap, for every address it cared to use. IPv4 senders reach the
/// dual-stack socket as IPv4-mapped IPv6 addresses, which all share one /64, so they are keyed as the IPv4 address they are.
/// </remarks>
internal readonly struct NewfarmAddressKey : IEquatable<NewfarmAddressKey>
{
    /// <summary>
    /// The first 64 bits of an IPv6 sender's address, or zero for an IPv4 sender.
    /// </summary>
    private readonly ulong _ipv6Prefix;

    /// <summary>
    /// The last 64 bits of an IPv4 sender's IPv4-mapped address, which is never zero, or zero for an IPv6 sender.
    /// </summary>
    private readonly ulong _ipv4Address;

    /// <summary>
    /// Creates a key from its two halves.
    /// </summary>
    /// <param name="ipv6Prefix">The first 64 bits of an IPv6 sender's address, or zero for an IPv4 sender.</param>
    /// <param name="ipv4Address">The last 64 bits of an IPv4 sender's IPv4-mapped address, or zero for an IPv6 sender.</param>
    private NewfarmAddressKey(ulong ipv6Prefix, ulong ipv4Address)
    {
        _ipv6Prefix = ipv6Prefix;
        _ipv4Address = ipv4Address;
    }

    /// <summary>
    /// Returns the key a sender's address is limited and counted under.
    /// </summary>
    /// <param name="address">The address the datagram came from.</param>
    /// <returns>The key for <paramref name="address"/>.</returns>
    public static NewfarmAddressKey Create(IPAddress address)
    {
        Span<byte> addressBytes = stackalloc byte[16];

        address.TryWriteBytes(addressBytes, out int addressLength);

        if (addressLength == 4)
            return new(0, IPv4MappedMarker | BinaryPrimitives.ReadUInt32BigEndian(addressBytes));

        if (address.IsIPv4MappedToIPv6)
            return new(0, BinaryPrimitives.ReadUInt64BigEndian(addressBytes.Slice(8)));

        return new(BinaryPrimitives.ReadUInt64BigEndian(addressBytes), 0);
    }

    /// <inheritdoc/>
    public bool Equals(NewfarmAddressKey other) => _ipv6Prefix == other._ipv6Prefix && _ipv4Address == other._ipv4Address;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is NewfarmAddressKey other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_ipv6Prefix, _ipv4Address);

    /// <summary>
    /// The 0xffff that sits in front of an IPv4 address in its IPv4-mapped form, so an IPv4 address read on its own keys the
    /// same as when the dual-stack socket reports it.
    /// </summary>
    private const ulong IPv4MappedMarker = 0xFFFF_0000_0000;
}
