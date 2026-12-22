// The project builds this file with nullable enabled, but Unity compiles it with no nullable context, so the annotations are declared here.
#nullable enable annotations
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Newfarm.Wire;

namespace Newfarm.Client
{
    /// <summary>
    /// Talks to a newfarm directory on behalf of one peer: obtains a session while hosting, reports that it is still
    /// hosting, and after a host is lost either takes the session over or waits to be told where it moved to.
    /// </summary>
    /// <remarks>
    /// Poll driven, like the transports it sits beside. <see cref="Poll"/> drains the socket, raises events on the
    /// calling thread, and sends whichever heartbeat the current <see cref="Mode"/> calls for, so the client owns no
    /// threads and needs no synchronisation.
    /// </remarks>
    public sealed class NewfarmClient : IDisposable
    {
        /// <summary>
        /// Raised when newfarm has opened a session, carrying the identity the host must distribute to its clients.
        /// </summary>
        public event NewfarmSessionOpenedHandler? SessionOpened;

        /// <summary>
        /// Receives the identity of a newly opened session.
        /// </summary>
        /// <param name="identity">The identity to distribute to clients.</param>
        public delegate void NewfarmSessionOpenedHandler(NewfarmSessionIdentity identity);

        /// <summary>
        /// The former name of <see cref="SessionOpened"/>.
        /// </summary>
        [Obsolete("SessionCreated was renamed to SessionOpened; use SessionOpened instead.")]
        public event NewfarmSessionCreatedHandler? SessionCreated
        {
            add => SessionOpened += value is null ? null : new NewfarmSessionOpenedHandler(value);
            remove => SessionOpened -= value is null ? null : new NewfarmSessionOpenedHandler(value);
        }

        /// <summary>
        /// The former name of <see cref="NewfarmSessionOpenedHandler"/>.
        /// </summary>
        [Obsolete("NewfarmSessionCreatedHandler was renamed to NewfarmSessionOpenedHandler; use NewfarmSessionOpenedHandler instead.")]
        public delegate void NewfarmSessionCreatedHandler(NewfarmSessionIdentity identity);

        /// <summary>
        /// Raised when newfarm has told this peer to host the session. The peer should create a room and publish its
        /// credential through <see cref="PublishCredential"/> before the deadline, or decline through
        /// <see cref="DeclineElection"/> if it cannot.
        /// </summary>
        public event NewfarmElectedToHostHandler? ElectedToHost;

        /// <summary>
        /// Receives an instruction to host the session.
        /// </summary>
        /// <param name="epoch">The epoch the peer is elected for, which its credential must be published against.</param>
        public delegate void NewfarmElectedToHostHandler(uint epoch);

        /// <summary>
        /// Raised when newfarm has withdrawn this peer's election, because it ran out of time, declined, or went quiet.
        /// The peer is queued again and will be told where the session moved to.
        /// </summary>
        public event NewfarmElectionAbortedHandler? ElectionAborted;

        /// <summary>
        /// Receives notice that an election has been withdrawn.
        /// </summary>
        /// <param name="epoch">The epoch in force when the election was withdrawn.</param>
        public delegate void NewfarmElectionAbortedHandler(uint epoch);

        /// <summary>
        /// Raised when peers have reported they cannot reach this host, and newfarm wants it to prove otherwise. The
        /// peer should publish a credential through <see cref="PublishCredential"/>, creating a fresh room if the one it
        /// had is gone, or give the session up through <see cref="SurrenderHosting"/> if it can no longer host at all.
        /// </summary>
        /// <remarks>
        /// Saying nothing is an answer too, and the wrong one: after enough unanswered rounds newfarm stands the host
        /// down and elects a replacement, however healthily this peer is still heartbeating.
        /// </remarks>
        public event NewfarmHostingChallengedHandler? HostingChallenged;

        /// <summary>
        /// Receives a demand that this peer prove it is still hosting.
        /// </summary>
        /// <param name="epoch">The epoch the session is being hosted for.</param>
        public delegate void NewfarmHostingChallengedHandler(uint epoch);

        /// <summary>
        /// Raised when newfarm has taken the session off this peer, having asked it to prove it was hosting and heard
        /// nothing back. The peer is a waiter again, and will be told where the session moved to.
        /// </summary>
        public event NewfarmHostingRevokedHandler? HostingRevoked;

        /// <summary>
        /// Receives notice that the session has been taken off this peer.
        /// </summary>
        /// <param name="epoch">The epoch in force when the session was taken.</param>
        public delegate void NewfarmHostingRevokedHandler(uint epoch);

        /// <summary>
        /// Raised when newfarm has handed over the credential the session now lives at.
        /// </summary>
        public event NewfarmCredentialReceivedHandler? CredentialReceived;

        /// <summary>
        /// Receives the credential a session now lives at.
        /// </summary>
        /// <param name="credential">Where the session lives, and which service it lives on.</param>
        public delegate void NewfarmCredentialReceivedHandler(NewfarmCredential credential);

        /// <summary>
        /// The former name of <see cref="CredentialReceived"/>.
        /// </summary>
        [Obsolete("CredentialAvailable was renamed to CredentialReceived; use CredentialReceived instead.")]
        public event NewfarmCredentialAvailableHandler? CredentialAvailable
        {
            add => CredentialReceived += value is null ? null : new NewfarmCredentialReceivedHandler(value);
            remove => CredentialReceived -= value is null ? null : new NewfarmCredentialReceivedHandler(value);
        }

        /// <summary>
        /// The former name of <see cref="NewfarmCredentialReceivedHandler"/>.
        /// </summary>
        [Obsolete("NewfarmCredentialAvailableHandler was renamed to NewfarmCredentialReceivedHandler; use NewfarmCredentialReceivedHandler instead.")]
        public delegate void NewfarmCredentialAvailableHandler(NewfarmCredential credential);

        /// <summary>
        /// Raised when newfarm has refused a request, whether because it holds no such session, because the session is
        /// full, or because the directory itself is.
        /// </summary>
        public event NewfarmRefusedHandler? Refused;

        /// <summary>
        /// Receives the reason newfarm refused a request.
        /// </summary>
        /// <param name="newfarmRefusalReason">Why newfarm refused.</param>
        public delegate void NewfarmRefusedHandler(NewfarmRefusalReason newfarmRefusalReason);

        /// <summary>
        /// Raised from <see cref="Poll"/> when looking up <see cref="NewfarmClientConfig.DirectoryAddress"/> fails or finds no address.
        /// </summary>
        /// <remarks>
        /// Nothing reaches the directory until a lookup succeeds, unless an earlier session's lookup already found it, so the request in
        /// progress goes unanswered and its caller times out as it would for a directory that is down. The next session looks it up again.
        /// </remarks>
        public event NewfarmDirectoryLookupFailedHandler? DirectoryLookupFailed;

        /// <summary>
        /// Handles <see cref="DirectoryLookupFailed"/>.
        /// </summary>
        /// <param name="message">Names the host and why its lookup failed.</param>
        public delegate void NewfarmDirectoryLookupFailedHandler(string message);

        /// <summary>
        /// The former name of <see cref="DirectoryLookupFailed"/>.
        /// </summary>
        [Obsolete("ServerLookupFailed was renamed to DirectoryLookupFailed; use DirectoryLookupFailed instead.")]
        public event NewfarmServerLookupFailedHandler? ServerLookupFailed
        {
            add => DirectoryLookupFailed += value is null ? null : new NewfarmDirectoryLookupFailedHandler(value);
            remove => DirectoryLookupFailed -= value is null ? null : new NewfarmDirectoryLookupFailedHandler(value);
        }

        /// <summary>
        /// The former name of <see cref="NewfarmDirectoryLookupFailedHandler"/>.
        /// </summary>
        [Obsolete("NewfarmServerLookupFailedHandler was renamed to NewfarmDirectoryLookupFailedHandler; use NewfarmDirectoryLookupFailedHandler instead.")]
        public delegate void NewfarmServerLookupFailedHandler(string message);

        /// <summary>
        /// The configuration the client was constructed with.
        /// </summary>
        public NewfarmClientConfig Config { get; }

        /// <summary>
        /// What the client is currently doing.
        /// </summary>
        public NewfarmClientMode Mode { get; private set; } = NewfarmClientMode.Idle;

        /// <summary>
        /// The session the client holds, valid once <see cref="Mode"/> has left
        /// <see cref="NewfarmClientMode.Idle"/> and <see cref="NewfarmClientMode.OpeningSession"/>.
        /// </summary>
        public NewfarmSessionIdentity Identity { get; private set; }

        /// <summary>
        /// The socket used to reach newfarm, bound to an ephemeral port, or <see langword="null"/> until the directory's address is known.
        /// </summary>
        private Socket? _socket;

        /// <summary>
        /// Where the directory is, or <see langword="null"/> until its address is known.
        /// </summary>
        private IPEndPoint? _serverEndPoint;

        /// <summary>
        /// The DNS lookup of the directory's host name in progress, or <see langword="null"/> when none is.
        /// </summary>
        private Task<IPAddress[]>? _serverLookup;

        /// <summary>
        /// Whether <see cref="NewfarmClientConfig.DirectoryAddress"/> is an IP address, which is never looked up.
        /// </summary>
        private readonly bool _isServerAddressIp;

        /// <summary>
        /// The receive buffer, sized to <see cref="NewfarmWireFormat.MaximumDatagramSize"/>.
        /// </summary>
        private readonly byte[] _receiveBuffer = new byte[NewfarmWireFormat.MaximumDatagramSize];

#if NET8_0_OR_GREATER
        /// <summary>
        /// Where the datagram just received came from, which the socket overwrites on every receive so that receiving
        /// allocates nothing. Sized for the socket's address family.
        /// </summary>
        private SocketAddress? _senderSocketAddress;

        /// <summary>
        /// The directory's address bytes, which every sender is compared against.
        /// </summary>
        private byte[]? _serverAddressBytes;
#endif

        /// <summary>
        /// The send buffer. Only ever used between building a message and handing it to the socket.
        /// </summary>
        private readonly byte[] _sendBuffer = new byte[NewfarmWireFormat.MaximumDatagramSize];

        /// <summary>
        /// When the next heartbeat is due, in <see cref="NewfarmClock.Milliseconds"/> milliseconds.
        /// </summary>
        private long _nextHeartbeatMilliseconds;

        /// <summary>
        /// When an unanswered request should be repeated, in <see cref="NewfarmClock.Milliseconds"/> milliseconds, or zero
        /// when nothing is outstanding.
        /// </summary>
        private long _nextRequestRetryMilliseconds;

        /// <summary>
        /// The request to repeat while it goes unanswered, so a lost datagram does not strand the peer.
        /// </summary>
        private NewfarmPacketType _outstandingRequest;

        /// <summary>
        /// The service tag of a credential published but not yet confirmed, or <see langword="null"/> when nothing is
        /// awaiting confirmation.
        /// </summary>
        private string? _unconfirmedAdapterTag;

        /// <summary>
        /// The bytes of a credential published but not yet confirmed.
        /// </summary>
        private string? _unconfirmedCredential;

        /// <summary>
        /// The epoch a credential awaiting confirmation was published against, so a confirmation for an earlier
        /// publication does not clear a later one.
        /// </summary>
        private uint _unconfirmedEpoch;

        /// <summary>
        /// The earliest this peer will next tell newfarm it cannot reach the host, in
        /// <see cref="NewfarmClock.Milliseconds"/> milliseconds.
        /// </summary>
        private long _nextUnreachableReportMilliseconds;

        /// <summary>
        /// True once <see cref="Dispose"/> has run.
        /// </summary>
        private bool _isDisposed;

        /// <summary>
        /// Creates a client bound to an ephemeral local port.
        /// </summary>
        /// <param name="config">The configuration naming the directory to talk to.</param>
        public NewfarmClient(NewfarmClientConfig config)
        {
            Config = config ?? throw new ArgumentNullException(nameof(config));

            _isServerAddressIp = IPAddress.TryParse(Config.DirectoryAddress, out IPAddress? serverIpAddress);

            if (_isServerAddressIp)
                SetServerEndPoint(serverIpAddress!);
        }

        /// <summary>
        /// Asks newfarm for a session. The identity arrives through <see cref="SessionOpened"/>, after which the peer
        /// is treated as hosting and is heartbeated for.
        /// </summary>
        public void OpenSession()
        {
            LookUpServerAddress(isSessionStart: true);

            Mode = NewfarmClientMode.OpeningSession;

            StartRequest(NewfarmPacketType.OpenSession);
        }

        /// <summary>
        /// The former name of <see cref="OpenSession"/>.
        /// </summary>
        [Obsolete("CreateSession was renamed to OpenSession; use OpenSession instead.")]
        public void CreateSession() => OpenSession();

        /// <summary>
        /// Joins the waiting set for a session whose host has been lost. The peer is either elected, through
        /// <see cref="ElectedToHost"/>, or told where the session moved to, through <see cref="CredentialReceived"/>.
        /// </summary>
        /// <param name="identity">The identity the peer was given by the host.</param>
        public void AwaitSession(NewfarmSessionIdentity identity)
        {
            LookUpServerAddress(isSessionStart: Mode is NewfarmClientMode.Idle);

            Identity = identity;
            Mode = NewfarmClientMode.Waiting;

            ClearUnconfirmedCredential();

            StartRequest(NewfarmPacketType.AwaitSession);
        }

        /// <summary>
        /// Declares that this peer is hosting an already known session, which is what a peer does after publishing a
        /// credential or when resuming a session it created earlier.
        /// </summary>
        /// <param name="identity">The identity of the session being hosted.</param>
        public void StartHosting(NewfarmSessionIdentity identity)
        {
            LookUpServerAddress(isSessionStart: Mode is NewfarmClientMode.Idle);

            Identity = identity;
            Mode = NewfarmClientMode.Hosting;

            ClearUnconfirmedCredential();

            _outstandingRequest = default;
            _nextRequestRetryMilliseconds = 0;
            _nextHeartbeatMilliseconds = 0;
        }

        /// <summary>
        /// Reports the credential the peer's newly created room can be joined with, which newfarm hands to every waiting
        /// peer and which promotes this peer to host.
        /// </summary>
        /// <param name="adapterTag">Names the service the credential belongs to.</param>
        /// <param name="credential">The opaque bytes a peer needs to reach the room.</param>
        /// <remarks>
        /// The publication is repeated from <see cref="Poll"/> until newfarm confirms it, because a publication lost on
        /// the way would leave this peer hosting a room newfarm cannot direct anyone to.
        /// </remarks>
        public void PublishCredential(string adapterTag, string credential)
        {
            if (adapterTag is null)
                throw new ArgumentNullException(nameof(adapterTag));

            if (credential is null)
                throw new ArgumentNullException(nameof(credential));

            // Thrown rather than trimmed, because a credential that has been shortened points at nothing and would send
            // the whole session there.
            if (!NewfarmWireFormat.IsTextWithinLimit(adapterTag))
                throw new ArgumentException($"An adapter tag may run to [{NewfarmWireFormat.MaximumTextLength}] characters, and this one runs to [{adapterTag.Length}].", nameof(adapterTag));

            if (!NewfarmWireFormat.IsTextWithinLimit(credential))
                throw new ArgumentException($"A credential may run to [{NewfarmWireFormat.MaximumTextLength}] characters, and this one runs to [{credential.Length}].", nameof(credential));

            _unconfirmedAdapterTag = adapterTag;
            _unconfirmedCredential = credential;
            _unconfirmedEpoch = Identity.Epoch;

            _outstandingRequest = NewfarmPacketType.PublishCredential;
            _nextRequestRetryMilliseconds = NewfarmClock.Milliseconds + Config.RequestRetryIntervalMilliseconds;

            SendCredential();

            Mode = NewfarmClientMode.Hosting;

            _nextHeartbeatMilliseconds = 0;
        }

        /// <summary>
        /// Tells newfarm this peer cannot host after all, so the next waiter is elected without waiting for the
        /// election deadline to pass.
        /// </summary>
        public void DeclineElection()
        {
            SendSessionEpoch(NewfarmPacketType.DeclineElection);

            Mode = NewfarmClientMode.Waiting;
        }

        /// <summary>
        /// Gives up hosting while staying in the session, so newfarm elects a replacement at once instead of waiting for
        /// this peer's heartbeat to lapse.
        /// </summary>
        /// <remarks>
        /// This is what a peer calls when it stops being able to host but is still perfectly online: the player left the
        /// match, or the game server it was running shut down. Its heartbeats would otherwise keep the session waiting on
        /// a host that is not hosting anything.
        /// </remarks>
        public void SurrenderHosting()
        {
            ClearUnconfirmedCredential();

            Mode = NewfarmClientMode.Waiting;

            StartRequest(NewfarmPacketType.SurrenderHosting);
        }

        /// <summary>
        /// Reports that the credential this peer holds does not get it to the host, which asks newfarm to make the host
        /// prove it is still hosting.
        /// </summary>
        /// <remarks>
        /// Call this when joining the credential has actually been tried and failed. It is the only way newfarm can find
        /// out that a host is unreachable while its heartbeats keep arriving, since only the peers can tell.
        /// Safe to call as often as a join fails: reports made inside
        /// <see cref="NewfarmClientConfig.UnreachableReportIntervalMilliseconds"/> of the last one are dropped here
        /// rather than sent.
        /// </remarks>
        public void ReportCredentialUnreachable()
        {
            long nowMilliseconds = NewfarmClock.Milliseconds;

            if (nowMilliseconds < _nextUnreachableReportMilliseconds)
                return;

            _nextUnreachableReportMilliseconds = nowMilliseconds + Config.UnreachableReportIntervalMilliseconds;

            Mode = NewfarmClientMode.Waiting;

            StartRequest(NewfarmPacketType.CredentialUnreachable);
        }

        /// <summary>
        /// Ends the session deliberately, so newfarm forgets it rather than electing a replacement host.
        /// </summary>
        /// <remarks>
        /// Only the peer newfarm believes is hosting can do this, and a call from any other peer is ignored. Every
        /// peer in a session holds the session id, so a close newfarm took anyone's word for would let any one of
        /// them end the session for everybody. A peer that is leaving rather than shutting the session down wants
        /// <see cref="SurrenderHosting"/>, or simply to stop polling.
        /// </remarks>
        public void CloseSession()
        {
            SendSessionEpoch(NewfarmPacketType.CloseSession);

            Mode = NewfarmClientMode.Idle;
        }

        /// <summary>
        /// Leaves the session this peer is waiting in or playing in, without ending it for anybody else.
        /// </summary>
        /// <remarks>
        /// Nothing is sent. The heartbeats stop, so newfarm forgets this peer once
        /// <c>WaiterTimeoutMilliseconds</c> passes without one, and the identity is let go, so an election or a credential
        /// newfarm sends for the session before then is ignored rather than acted on. A peer that is hosting surrenders
        /// first, through <see cref="SurrenderHosting"/>, so the session is handed on at once.
        /// </remarks>
        public void LeaveSession()
        {
            Identity = default;
            Mode = NewfarmClientMode.Idle;

            ClearUnconfirmedCredential();

            _outstandingRequest = default;
            _nextRequestRetryMilliseconds = 0;
        }

        /// <summary>
        /// Drains everything newfarm has sent, raises the events for it, and sends any heartbeat or retry now due. Call
        /// this regularly, for instance once per frame or per network tick.
        /// </summary>
        public void Poll()
        {
            if (_isDisposed)
                return;

            CompleteServerLookup();
            ReceiveAll();

            long nowMilliseconds = NewfarmClock.Milliseconds;

            SendHeartbeatIfDue(nowMilliseconds);
            RepeatRequestIfDue(nowMilliseconds);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;

            _socket?.Dispose();
        }

        /// <summary>
        /// Starts looking the directory's host name up when a session starts, or when no address is known yet, so each session reaches
        /// the directory where it is now without a lookup on every request.
        /// </summary>
        /// <param name="isSessionStart">Whether a session is being opened or joined, rather than continued.</param>
        /// <remarks>
        /// Requests sent while the lookup runs go to the address the last one found, or nowhere when none has, and are repeated by the
        /// request retry and heartbeat timers once it completes.
        /// </remarks>
        private void LookUpServerAddress(bool isSessionStart)
        {
            if (_isServerAddressIp || _serverLookup is not null)
                return;

            if (_serverEndPoint is not null && !isSessionStart)
                return;

            try
            {
                _serverLookup = Dns.GetHostAddressesAsync(Config.DirectoryAddress);
            }
            catch (Exception exception) when (exception is SocketException or ArgumentException)
            {
                DirectoryLookupFailed?.Invoke($"The DNS lookup of newfarm directory [{Config.DirectoryAddress}] failed: {exception.Message}");
            }
        }

        /// <summary>
        /// Takes the address a finished lookup found, or raises <see cref="DirectoryLookupFailed"/> when it found none.
        /// </summary>
        private void CompleteServerLookup()
        {
            if (_serverLookup is not { IsCompleted: true } serverLookup)
                return;

            _serverLookup = null;

            if (serverLookup.IsFaulted)
                DirectoryLookupFailed?.Invoke($"The DNS lookup of newfarm directory [{Config.DirectoryAddress}] failed: {serverLookup.Exception!.GetBaseException().Message}");
            else if (serverLookup.IsCanceled || serverLookup.Result.Length == 0)
                DirectoryLookupFailed?.Invoke($"The DNS lookup of newfarm directory [{Config.DirectoryAddress}] returned no addresses.");
            else
                SetServerEndPoint(serverLookup.Result[0]);
        }

        /// <summary>
        /// Points the client at the directory's address, opening a socket for its address family when the current one cannot reach it.
        /// </summary>
        /// <param name="serverIpAddress">The directory's address.</param>
        private void SetServerEndPoint(IPAddress serverIpAddress)
        {
            _serverEndPoint = new(serverIpAddress, Config.DirectoryPort);
#if NET8_0_OR_GREATER
            _serverAddressBytes = serverIpAddress.GetAddressBytes();
#endif

            if (_socket?.AddressFamily == serverIpAddress.AddressFamily)
                return;

            _socket?.Dispose();
            _socket = new(serverIpAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
#if NET8_0_OR_GREATER
            _senderSocketAddress = new(serverIpAddress.AddressFamily);
#endif
        }

        /// <summary>
        /// Reads every datagram the socket has buffered, acting only on those the directory sent.
        /// </summary>
        /// <remarks>
        /// Every peer in a session holds its id, so a datagram from anywhere else naming the session could otherwise stand
        /// the host down or send a client to another room.
        /// </remarks>
        private void ReceiveAll()
        {
            if (_socket is null)
                return;

            while (true)
            {
                int receivedLength;
                bool isFromServer;

                try
                {
                    if (_socket.Available == 0)
                        return;

                    receivedLength = ReceiveDatagram(out isFromServer);
                }
                catch (SocketException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (receivedLength <= 0)
                    return;

                if (!isFromServer)
                    continue;

                HandleDatagram(new(_receiveBuffer, 0, receivedLength));
            }
        }

        /// <summary>
        /// Receives one datagram into the receive buffer.
        /// </summary>
        /// <param name="isFromServer">Whether the directory sent it.</param>
        /// <returns>How many bytes were received.</returns>
        private int ReceiveDatagram(out bool isFromServer)
        {
#if NET8_0_OR_GREATER
            int receivedLength = _socket!.ReceiveFrom(_receiveBuffer, SocketFlags.None, _senderSocketAddress!);

            // Every platform lays the port out at bytes 2 and 3 in network order, with the IPv4 address after it at byte 4,
            // or an IPv6 address after the flow label at byte 8.
            ReadOnlySpan<byte> sender = _senderSocketAddress!.Buffer.Span;
            int addressOffset = _serverAddressBytes!.Length == 4 ? 4 : 8;

            isFromServer = ((sender[2] << 8) | sender[3]) == _serverEndPoint!.Port && sender.Slice(addressOffset, _serverAddressBytes.Length).SequenceEqual(_serverAddressBytes);

            return receivedLength;
#else
            /* Unity's runtime cannot report a sender without creating an endpoint for it. The directory only sends while a
             * session is opening or changing host, so this costs nothing during play. */
            EndPoint senderEndPoint = _serverEndPoint!;

            int receivedLength = _socket!.ReceiveFrom(_receiveBuffer, ref senderEndPoint);

            isFromServer = senderEndPoint.Equals(_serverEndPoint);

            return receivedLength;
#endif
        }

        /// <summary>
        /// Dispatches one datagram from newfarm to the event it represents.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleDatagram(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadType(datagram, out NewfarmPacketType newfarmPacketType))
                return;

            switch (newfarmPacketType)
            {
                case NewfarmPacketType.SessionOpened:
                    HandleSessionOpened(datagram);
                    break;

                case NewfarmPacketType.ElectHost:
                    HandleElectHost(datagram);
                    break;

                case NewfarmPacketType.AbortElection:
                    HandleAbortElection(datagram);
                    break;

                case NewfarmPacketType.CredentialAvailable:
                    HandleCredentialAvailable(datagram);
                    break;

                case NewfarmPacketType.CredentialAccepted:
                    HandleCredentialAccepted(datagram);
                    break;

                case NewfarmPacketType.ProveHosting:
                    HandleProveHosting(datagram);
                    break;

                case NewfarmPacketType.HostingRevoked:
                    HandleHostingRevoked(datagram);
                    break;

                case NewfarmPacketType.Waiting:
                    HandleWaiting(datagram);
                    break;

                case NewfarmPacketType.Refused:
                    HandleRefused(datagram);
                    break;

                default:
                    // Peer-to-server types, and anything unrecognised, have no meaning arriving here.
                    break;
            }
        }

        /// <summary>
        /// Adopts a newly opened session and reports its identity.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleSessionOpened(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadSessionEpoch(datagram, out ulong sessionId, out uint epoch))
                return;

            /* Only the first answer is taken. Over a slow link the request is retried before that answer arrives, and newfarm opens
             * a session for every copy, so adopting a later answer swapped the host onto a session it had published nothing for
             * while its clients held the first. The ones not taken go quiet and newfarm forgets them. */
            if (Mode is not NewfarmClientMode.OpeningSession)
                return;

            Identity = new(sessionId, epoch);
            Mode = NewfarmClientMode.Hosting;

            _outstandingRequest = default;
            _nextRequestRetryMilliseconds = 0;
            _nextHeartbeatMilliseconds = 0;

            SessionOpened?.Invoke(Identity);
        }

        /// <summary>
        /// Adopts the epoch being elected for and reports the instruction to host.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleElectHost(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadSessionEpoch(datagram, out ulong sessionId, out uint epoch))
                return;

            if (sessionId != Identity.SessionId)
                return;

            Identity = new(Identity.SessionId, epoch);
            Mode = NewfarmClientMode.Elected;

            _outstandingRequest = default;
            _nextRequestRetryMilliseconds = 0;

            ClearUnconfirmedCredential();

            ElectedToHost?.Invoke(epoch);
        }

        /// <summary>
        /// Returns to waiting and reports that the election was withdrawn.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleAbortElection(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadSessionEpoch(datagram, out ulong sessionId, out uint epoch))
                return;

            if (sessionId != Identity.SessionId)
                return;

            Mode = NewfarmClientMode.Waiting;

            ClearUnconfirmedCredential();

            ElectionAborted?.Invoke(epoch);
        }

        /// <summary>
        /// Reports where the session now lives.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleCredentialAvailable(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadSessionEpoch(datagram, out ulong sessionId, out uint epoch))
                return;

            if (sessionId != Identity.SessionId)
                return;

            if (!NewfarmWireFormat.TryReadCredential(datagram, NewfarmWireFormat.SessionEpochHeaderSize, out string adapterTag, out string credential))
                return;

            Identity = new(Identity.SessionId, epoch);

            _outstandingRequest = default;
            _nextRequestRetryMilliseconds = 0;

            CredentialReceived?.Invoke(new(adapterTag, credential, epoch));
        }

        /// <summary>
        /// Passes on a demand that this peer prove it is still hosting.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleProveHosting(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadSessionEpoch(datagram, out ulong sessionId, out uint epoch))
                return;

            if (sessionId != Identity.SessionId || Mode is not NewfarmClientMode.Hosting)
                return;

            HostingChallenged?.Invoke(epoch);
        }

        /// <summary>
        /// Reports that newfarm refused a request, and stops repeating whatever it refused.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleRefused(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadRefused(datagram, out ulong sessionId, out NewfarmRefusalReason newfarmRefusalReason))
                return;

            // A refusal naming no session answers a request that named none either, which is only ever OpenSession.
            if (sessionId is not 0 && sessionId != Identity.SessionId)
                return;

            _outstandingRequest = default;
            _nextRequestRetryMilliseconds = 0;

            ClearUnconfirmedCredential();

            /* The refusal ends the pursuit it answers, so the client returns to idle rather than staying in a mode whose
             * heartbeats keep addressing the session newfarm just said it does not hold. Left waiting, every heartbeat earns
             * another refusal at the heartbeat interval, forever: the peer learns nothing new and the log fills with the same
             * answer. What to pursue next is the game's decision, taken from the Refused event this raises. */
            Mode = NewfarmClientMode.Idle;

            Refused?.Invoke(newfarmRefusalReason);
        }

        /// <summary>
        /// Steps down from hosting, because newfarm has taken the session off this peer.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleHostingRevoked(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadSessionEpoch(datagram, out ulong sessionId, out uint epoch))
                return;

            if (sessionId != Identity.SessionId || Mode is not NewfarmClientMode.Hosting)
                return;

            Identity = new(Identity.SessionId, epoch);

            // Waiting rather than idle, so this peer keeps its place in the session and is told where it moves to.
            Mode = NewfarmClientMode.Waiting;

            ClearUnconfirmedCredential();

            _nextHeartbeatMilliseconds = 0;

            /* Asked rather than waited for. A host revoked after the session already moved on is no waiter of newfarm's,
             * so nothing would ever be sent its way; the request is answered with where the session is now, and retried
             * until it is. */
            StartRequest(NewfarmPacketType.AwaitSession);

            HostingRevoked?.Invoke(epoch);
        }

        /// <summary>
        /// Accepts confirmation that a published credential was taken, which stops it being repeated.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleCredentialAccepted(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadSessionEpoch(datagram, out ulong sessionId, out uint epoch))
                return;

            if (sessionId != Identity.SessionId || epoch != _unconfirmedEpoch)
                return;

            ClearUnconfirmedCredential();
        }

        /// <summary>
        /// Accepts confirmation that the peer is queued, which also confirms the request arrived.
        /// </summary>
        /// <param name="datagram">The bytes received.</param>
        private void HandleWaiting(ReadOnlySpan<byte> datagram)
        {
            if (!NewfarmWireFormat.TryReadSessionEpoch(datagram, out ulong sessionId, out uint epoch))
                return;

            if (sessionId != Identity.SessionId)
                return;

            Identity = new(Identity.SessionId, epoch);

            // Waiting is the answer to all three of these, and without clearing them here a report or a surrender would
            // be repeated at the retry interval for as long as the peer stayed queued.
            if (_outstandingRequest is NewfarmPacketType.AwaitSession or NewfarmPacketType.CredentialUnreachable or NewfarmPacketType.SurrenderHosting)
            {
                _outstandingRequest = default;
                _nextRequestRetryMilliseconds = 0;
            }
        }

        /// <summary>
        /// Sends the heartbeat the current mode calls for, when one is due.
        /// </summary>
        /// <param name="nowMilliseconds">The current <see cref="NewfarmClock.Milliseconds"/> reading.</param>
        private void SendHeartbeatIfDue(long nowMilliseconds)
        {
            if (Mode is NewfarmClientMode.Idle or NewfarmClientMode.OpeningSession)
                return;

            if (nowMilliseconds < _nextHeartbeatMilliseconds)
                return;

            if (Mode is NewfarmClientMode.Hosting)
            {
                _nextHeartbeatMilliseconds = nowMilliseconds + Config.HostHeartbeatIntervalMilliseconds;

                SendSessionEpoch(NewfarmPacketType.HostHeartbeat);

                return;
            }

            _nextHeartbeatMilliseconds = nowMilliseconds + Config.WaiterHeartbeatIntervalMilliseconds;

            SendSessionEpoch(NewfarmPacketType.WaiterHeartbeat);
        }

        /// <summary>
        /// Repeats an unanswered request, since a request lost on the way to newfarm would otherwise strand the peer.
        /// </summary>
        /// <param name="nowMilliseconds">The current <see cref="NewfarmClock.Milliseconds"/> reading.</param>
        private void RepeatRequestIfDue(long nowMilliseconds)
        {
            if (_nextRequestRetryMilliseconds == 0 || nowMilliseconds < _nextRequestRetryMilliseconds)
                return;

            _nextRequestRetryMilliseconds = nowMilliseconds + Config.RequestRetryIntervalMilliseconds;

            if (_outstandingRequest is NewfarmPacketType.OpenSession)
            {
                SendType(NewfarmPacketType.OpenSession);

                return;
            }

            if (_outstandingRequest is NewfarmPacketType.PublishCredential)
            {
                SendCredential();

                return;
            }

            SendSessionEpoch(_outstandingRequest);
        }

        /// <summary>
        /// Sends a request and arms its repeat.
        /// </summary>
        /// <param name="newfarmPacketType">The request to send.</param>
        private void StartRequest(NewfarmPacketType newfarmPacketType)
        {
            _outstandingRequest = newfarmPacketType;
            _nextRequestRetryMilliseconds = NewfarmClock.Milliseconds + Config.RequestRetryIntervalMilliseconds;

            if (newfarmPacketType is NewfarmPacketType.OpenSession)
            {
                SendType(newfarmPacketType);

                return;
            }

            SendSessionEpoch(newfarmPacketType);
        }

        /// <summary>
        /// Sends the credential awaiting confirmation, against the epoch it was published for rather than the current
        /// one, so a repeat is refused for the same reason the original would have been if the epoch has since moved on.
        /// </summary>
        private void SendCredential()
        {
            if (_unconfirmedAdapterTag is null || _unconfirmedCredential is null)
                return;

            int length = NewfarmWireFormat.WriteSessionEpoch(_sendBuffer, NewfarmPacketType.PublishCredential, Identity.SessionId, _unconfirmedEpoch);

            length += NewfarmWireFormat.WriteCredential(new(_sendBuffer, length, _sendBuffer.Length - length), _unconfirmedAdapterTag, _unconfirmedCredential);

            Send(length);
        }

        /// <summary>
        /// Forgets a credential awaiting confirmation, and stops repeating it.
        /// </summary>
        private void ClearUnconfirmedCredential()
        {
            _unconfirmedAdapterTag = null;
            _unconfirmedCredential = null;
            _unconfirmedEpoch = 0;

            if (_outstandingRequest is not NewfarmPacketType.PublishCredential)
                return;

            _outstandingRequest = default;
            _nextRequestRetryMilliseconds = 0;
        }

        /// <summary>
        /// Sends a message carrying the session id and the current epoch.
        /// </summary>
        /// <param name="newfarmPacketType">The message to send.</param>
        private void SendSessionEpoch(NewfarmPacketType newfarmPacketType)
        {
            int length = NewfarmWireFormat.WriteSessionEpoch(_sendBuffer, newfarmPacketType, Identity.SessionId, Identity.Epoch);

            Send(length);
        }

        /// <summary>
        /// Sends a message that carries nothing but its type.
        /// </summary>
        /// <param name="newfarmPacketType">The message to send.</param>
        private void SendType(NewfarmPacketType newfarmPacketType)
        {
            int length = NewfarmWireFormat.WriteType(_sendBuffer, newfarmPacketType);

            Send(length);
        }

        /// <summary>
        /// Puts the first <paramref name="length"/> bytes of the send buffer on the wire.
        /// </summary>
        /// <param name="length">How many bytes of the send buffer to send.</param>
        private void Send(int length)
        {
            // Padded because newfarm ignores anything shorter, which is what keeps it from being turned into a weapon
            // against a third party.
            int paddedLength = NewfarmWireFormat.PadRequest(_sendBuffer, length);

            // Nowhere to send yet: the directory's host name is still being looked up, and the timers repeat this once it resolves.
            if (_socket is null || _serverEndPoint is null)
                return;

            try
            {
                _socket.SendTo(_sendBuffer, 0, paddedLength, SocketFlags.None, _serverEndPoint);
            }
            catch (SocketException)
            {
                // Newfarm being briefly unreachable is expected; the retry and heartbeat timers cover it.
            }
            catch (ObjectDisposedException)
            {
                // The client is shutting down.
            }
        }
    }
}
