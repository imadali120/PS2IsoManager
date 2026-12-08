using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace PS2IsoManager.Services;

/// <summary>
/// Integrated LAN-only UDPFS (over UDPRDMA) file & block server for PS2-Launcher / OPL.
/// Listens on UDP port 62966 (0xF5F6), enforces RFC 1918 / link-local IP filtering and strict
/// folder sandboxing, supports full read/write file and sector I/O, and keeps open handles
/// persistent across PS2 IOP reboots.
/// Uses a dedicated AboveNormal socket thread with zero-allocation hot buffers, RandomAccess
/// OS-cached sequential I/O, fast LAN backoff (35 ms initial), and adaptive 1 Gbps -> 100 Mbps
/// micro-pacing to eliminate FMV cutscene stutters.
/// </summary>
public sealed class UdpfsServerService : IDisposable
{
    private const int MaxHandles = 64;
    private const int MaxRetransmits = 10;
    private const int MaxTxSlots = 64;          // 64 * 1408 = 90 KiB (> 64 KiB MaxReadBytes)
    private const int MaxPacketWireBytes = 1500;
    private const int BasePacingUs = 35;        // ~335 Mbps ceiling: zero cap on 100 Mbps PS2, 3x gentler bursts
    private const int MaxPacingUs = 130;        // ~90 Mbps floor: prevents switch/SMAP 16 KiB FIFO overruns
    private const int PacingStepUpUs = 25;
    private const int PacingStepDownUs = 5;
    private const int CleanTransfersBeforeRelax = 256;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    private sealed class OpenHandle : IDisposable
    {
        public int HandleId { get; init; }
        public string FullPath { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public bool IsDir { get; init; }
        public bool IsAppend { get; init; }
        public bool CanWrite { get; init; }
        public long FileLength { get; init; }
        public FileStream? Stream { get; init; }
        public DirEntrySnapshot[]? DirEntries { get; init; }
        public int DirCursor { get; set; }
        public long LastUsedTicks { get; set; }

        public void Dispose()
        {
            Stream?.Dispose();
        }
    }

    private readonly record struct DirEntrySnapshot(
        string Name,
        bool IsDir,
        long Size,
        DateTime CreationTime,
        DateTime LastAccessTime,
        DateTime LastWriteTime);

    private sealed class PendingWriteState
    {
        public bool IsBlock { get; init; }
        public int Handle { get; init; }
        public long BlockByteOffset { get; init; }
        public int ExpectedBytes { get; init; }
        public int TotalChunks { get; set; }
        public int ReceivedChunks { get; set; }
        public byte[] Buffer { get; init; } = Array.Empty<byte>();
        public int WrittenLength { get; set; }
        public HashSet<ushort> SeenChunkNumbers { get; } = new();
    }

    private sealed class PeerSession
    {
        public IPAddress Address { get; }
        public IPEndPoint EndPoint { get; set; }
        public ushort TxSeq { get; set; }
        public ushort RxExpected { get; set; }
        public PendingWriteState? PendingWrite { get; set; }
        public byte[]? LastSingleReply { get; set; }
        public ushort LastRequestSeq { get; set; } = 0xFFFF;
        public bool HasLastRequest { get; set; }
        public int PacingUs { get; set; } = BasePacingUs;
        public int CleanMultiTransfers { get; set; }

        public PeerSession(IPEndPoint endPoint)
        {
            Address = endPoint.Address;
            EndPoint = endPoint;
            PacingUs = IPAddress.IsLoopback(endPoint.Address) ? 0 : BasePacingUs;
        }

        public void ResetSequenceState(IPEndPoint endPoint)
        {
            EndPoint = endPoint;
            TxSeq = 0;
            RxExpected = 0;
            PendingWrite = null;
            LastSingleReply = null;
            HasLastRequest = false;
            LastRequestSeq = 0xFFFF;
        }
    }

    private readonly object _lifecycleLock = new();
    private readonly Dictionary<int, OpenHandle> _handles = new();
    private readonly Dictionary<IPAddress, PeerSession> _peers = new();
    private readonly Queue<(IPEndPoint Remote, byte[] Data)> _pendingPackets = new();

    // Preallocated zero-allocation hot-path buffers (owned exclusively by _serverThread)
    private readonly byte[] _rxBuf = new byte[2048];
    private readonly byte[] _readBuf = new byte[UdpfsProtocol.MaxReadBytes];
    private readonly byte[][] _txSlots;
    private readonly int[] _txSlotLengths = new int[MaxTxSlots];
    private readonly byte[] _ackBuf = new byte[6];
    private readonly byte[] _resultHdrBuf = new byte[8];
    private readonly List<(IPEndPoint Remote, byte[] Data)> _deferredScratch = new(8);

    private Socket? _socket;
    private Thread? _serverThread;
    private WindowsBackgroundExecutionGuard? _backgroundGuard;
    private UdpfsReadAheadCache? _readAheadCache;
    private volatile bool _stopRequested;
    private volatile bool _backgroundOptOutActive;
    private string _rootFolder = string.Empty;
    private int _nextHandleId = 1;
    private long _bytesServed;
    private long _bytesWritten;
    private long _readOps;
    private long _writeOps;
    private long _retransmits;
    private long _nacksReceived;
    private long _timeouts;
    private int _pacingMicroseconds;
    private long _startedAtUtcTicks;
    private long _lastActivityUtcTicks;
    private volatile string _activeFilePath = string.Empty;
    private long _lastTelemetryNotifyTicks;
    private volatile bool _isRunning;
    private volatile bool _disposed;
    private string _primaryLanIp = "127.0.0.1";
    private string? _connectedClientIp;
    private int _boundPort = UdpfsProtocol.UdpfsPort;
    private int _activeHandleCount;

    public event Action? StatusChanged;

    public UdpfsServerService()
    {
        _txSlots = new byte[MaxTxSlots][];
        for (int i = 0; i < MaxTxSlots; i++)
            _txSlots[i] = new byte[MaxPacketWireBytes];
    }

    public bool IsRunning => _isRunning;
    public string RootFolder => _rootFolder;
    public int Port => _boundPort;
    public string PrimaryLanIp => _primaryLanIp;
    public string? ConnectedClientIp => _connectedClientIp;
    public int ActiveHandleCount => _activeHandleCount;
    public long BytesServed => Interlocked.Read(ref _bytesServed);
    public long BytesWritten => Interlocked.Read(ref _bytesWritten);
    public long ReadOps => Interlocked.Read(ref _readOps);
    public long WriteOps => Interlocked.Read(ref _writeOps);
    public long Retransmits => Interlocked.Read(ref _retransmits);
    public long NacksReceived => Interlocked.Read(ref _nacksReceived);
    public long Timeouts => Interlocked.Read(ref _timeouts);
    public int PacingMicroseconds => Volatile.Read(ref _pacingMicroseconds);
    public long CacheHits => _readAheadCache?.CacheHits ?? 0;
    public long CacheMisses => _readAheadCache?.CacheMisses ?? 0;
    public long MaxDiskReadMicroseconds => _readAheadCache?.MaxDiskReadMicroseconds ?? 0;
    public bool IsBackgroundThrottlingOptOutActive => _backgroundOptOutActive;
    public string ActiveFilePath => _activeFilePath;

    public void ResetReadAheadStats() => _readAheadCache?.ResetStats();

    public UdpfsRawTelemetrySnapshot GetTelemetrySnapshot()
    {
        long startTicks = Interlocked.Read(ref _startedAtUtcTicks);
        long actTicks = Interlocked.Read(ref _lastActivityUtcTicks);
        var cache = _readAheadCache;
        return new UdpfsRawTelemetrySnapshot(
            IsRunning: _isRunning,
            PrimaryLanIp: _primaryLanIp,
            Port: _boundPort,
            ConnectedClientIp: _connectedClientIp,
            ActiveHandleCount: _activeHandleCount,
            ActiveFilePath: _activeFilePath,
            BytesRead: Interlocked.Read(ref _bytesServed),
            BytesWritten: Interlocked.Read(ref _bytesWritten),
            ReadOps: Interlocked.Read(ref _readOps),
            WriteOps: Interlocked.Read(ref _writeOps),
            StartedAtUtc: startTicks > 0 ? new DateTime(startTicks, DateTimeKind.Utc) : null,
            LastActivityUtc: actTicks > 0 ? new DateTime(actTicks, DateTimeKind.Utc) : null,
            Retransmits: Interlocked.Read(ref _retransmits),
            NacksReceived: Interlocked.Read(ref _nacksReceived),
            Timeouts: Interlocked.Read(ref _timeouts),
            PacingMicroseconds: Volatile.Read(ref _pacingMicroseconds),
            CacheHits: cache?.CacheHits ?? 0,
            CacheMisses: cache?.CacheMisses ?? 0,
            MaxDiskReadMicroseconds: cache?.MaxDiskReadMicroseconds ?? 0);
    }

    public string StatusSummary
    {
        get
        {
            if (!_isRunning)
                return "UDPFS Off";

            string endpoint = $"{_primaryLanIp}:{_boundPort}";
            return string.IsNullOrEmpty(_connectedClientIp)
                ? $"UDPFS ON • {endpoint} (Waiting for PS2)"
                : $"UDPFS ON • {endpoint} • PS2: {_connectedClientIp}";
        }
    }

    public void Start(string rootFolder, int port = UdpfsProtocol.UdpfsPort)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(rootFolder) || !Directory.Exists(rootFolder))
            throw new DirectoryNotFoundException($"Shared games folder does not exist: {rootFolder}");

        Stop();

        lock (_lifecycleLock)
        {
            string fullRoot = Path.GetFullPath(rootFolder);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
                socket.ReceiveBufferSize = 2 * 1024 * 1024;
                socket.SendBufferSize = 2 * 1024 * 1024;
                socket.EnableBroadcast = true;
                socket.Bind(new IPEndPoint(IPAddress.Any, port));

                try
                {
                    socket.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
                }
                catch
                {
                    // Non-Windows or unsupported socket option
                }
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            var lanIfaces = UdpfsLanSecurity.GetActiveLanInterfaces();
            _primaryLanIp = lanIfaces.Count > 0 ? lanIfaces[0].Address.ToString() : "127.0.0.1";
            _rootFolder = fullRoot;
            _boundPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            _connectedClientIp = null;
            _activeHandleCount = 0;
            Interlocked.Exchange(ref _bytesServed, 0);
            Interlocked.Exchange(ref _bytesWritten, 0);
            Interlocked.Exchange(ref _readOps, 0);
            Interlocked.Exchange(ref _writeOps, 0);
            Interlocked.Exchange(ref _retransmits, 0);
            Interlocked.Exchange(ref _nacksReceived, 0);
            Interlocked.Exchange(ref _timeouts, 0);
            Volatile.Write(ref _pacingMicroseconds, 0);
            Interlocked.Exchange(ref _startedAtUtcTicks, DateTime.UtcNow.Ticks);
            Interlocked.Exchange(ref _lastActivityUtcTicks, 0);
            _activeFilePath = string.Empty;

            _socket = socket;
            _backgroundGuard = new WindowsBackgroundExecutionGuard();
            _backgroundOptOutActive = _backgroundGuard.ProcessPowerThrottlingOptOutActive;
            _readAheadCache = new UdpfsReadAheadCache();
            _stopRequested = false;
            _isRunning = true;

            var thread = new Thread(() => ServerLoop(socket))
            {
                Name = "UDPFS-Server",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            _serverThread = thread;
            thread.Start();
        }

        NotifyStatusChanged(force: true);
    }

    public void Stop()
    {
        Socket? socketToClose;
        Thread? threadToJoin;
        WindowsBackgroundExecutionGuard? guardToDispose;
        UdpfsReadAheadCache? cacheToDispose;

        lock (_lifecycleLock)
        {
            if (!_isRunning && _socket == null)
                return;

            _isRunning = false;
            _stopRequested = true;
            socketToClose = _socket;
            threadToJoin = _serverThread;
            guardToDispose = _backgroundGuard;
            cacheToDispose = _readAheadCache;

            _socket = null;
            _serverThread = null;
            _backgroundGuard = null;
            _readAheadCache = null;
            _backgroundOptOutActive = false;
        }

        try { socketToClose?.Close(); } catch { }
        try { socketToClose?.Dispose(); } catch { }

        try
        {
            threadToJoin?.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore thread join exceptions during shutdown
        }

        try { cacheToDispose?.Dispose(); } catch { }
        try { guardToDispose?.Dispose(); } catch { }

        CloseAllHandles();
        _peers.Clear();
        _pendingPackets.Clear();
        _deferredScratch.Clear();
        _connectedClientIp = null;
        _activeHandleCount = 0;
        _activeFilePath = string.Empty;
        Volatile.Write(ref _pacingMicroseconds, 0);
        Interlocked.Exchange(ref _startedAtUtcTicks, 0);
        Interlocked.Exchange(ref _lastActivityUtcTicks, 0);

        NotifyStatusChanged(force: true);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }

    private void ServerLoop(Socket socket)
    {
        EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
        WindowsBackgroundExecutionGuard.ApplyToCurrentServerThread();

        try
        {
            while (!_stopRequested)
            {
                try
                {
                    if (_pendingPackets.Count > 0)
                    {
                        var queued = _pendingPackets.Dequeue();
                        HandlePacket(socket, queued.Remote, queued.Data);
                        continue;
                    }

                    if (socket.Available == 0 && !socket.Poll(50_000, SelectMode.SelectRead))
                        continue;

                    int rxLen = socket.ReceiveFrom(_rxBuf, 0, _rxBuf.Length, SocketFlags.None, ref remoteEp);
                    if (rxLen <= 0 || remoteEp is not IPEndPoint ipEp)
                        continue;

                    // Strictly drop any non-LAN/public IPv4 packet before touching protocol state
                    if (!UdpfsLanSecurity.IsPrivateLanAddress(ipEp.Address))
                        continue;

                    HandlePacket(socket, ipEp, _rxBuf.AsSpan(0, rxLen));
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (_stopRequested)
                {
                    break;
                }
                catch (SocketException)
                {
                    // Transient Winsock error (e.g. ICMP reset / link blip): keep serving
                    if (_stopRequested)
                        break;
                    Thread.Sleep(1);
                }
            }
        }
        finally
        {
            WindowsBackgroundExecutionGuard.ClearCurrentServerThread();
        }
    }

    private PeerSession GetOrCreatePeer(IPEndPoint remote)
    {
        if (!_peers.TryGetValue(remote.Address, out PeerSession? peer))
        {
            peer = new PeerSession(remote);
            _peers[remote.Address] = peer;
            Volatile.Write(ref _pacingMicroseconds, peer.PacingUs);
        }
        else
        {
            if (!peer.EndPoint.Equals(remote))
                peer.EndPoint = remote;
        }
        return peer;
    }

    private void HandlePacket(Socket socket, IPEndPoint remote, ReadOnlySpan<byte> packet)
    {
        if (!UdpfsProtocol.TryParseBaseHeader(packet, out var baseHdr))
            return;

        if (baseHdr.PacketType == UdpfsProtocol.PtDiscovery)
        {
            ushort svc = UdpfsProtocol.ParseDiscoveryServiceId(packet);
            if (svc != UdpfsProtocol.ServiceId)
                return;

            // Reset ONLY sequence state on DISCOVERY; keep open file handles alive so
            // in-game udpfs_fhi can continue BREAD/BWRITE after PS2 IOP reset!
            PeerSession peer = GetOrCreatePeer(remote);
            peer.ResetSequenceState(remote);

            string clientIp = remote.Address.ToString();
            bool changed = !string.Equals(_connectedClientIp, clientIp, StringComparison.Ordinal);
            _connectedClientIp = clientIp;

            SendInform(socket, remote);

            if (changed)
                NotifyStatusChanged(force: true);
            return;
        }

        if (baseHdr.PacketType != UdpfsProtocol.PtData)
            return;

        var dataHdr = UdpfsProtocol.ParseDataHeader(packet);
        PeerSession session = GetOrCreatePeer(remote);

        // Standalone ACK / NACK arriving outside an active SendReliable -> ignore
        if (dataHdr.TotalPayloadBytes == 0)
            return;

        int availablePayload = packet.Length - 6;
        if (availablePayload <= 0)
            return;

        // Duplicate request check (retransmitted last packet)
        ushort prevSeq = (ushort)((session.RxExpected - 1) & 0x0FFF);
        if (baseHdr.SeqNr != session.RxExpected)
        {
            if (baseHdr.SeqNr == prevSeq && session.HasLastRequest)
            {
                // PS2 missed our ACK or single-packet reply: re-ACK and resend cached single reply
                SendAck(socket, remote, session.TxSeq, prevSeq, isAck: true);
                if (session.LastSingleReply != null)
                {
                    SendRaw(socket, remote, session.LastSingleReply, session.LastSingleReply.Length);
                    Interlocked.Increment(ref _retransmits);
                }
                return;
            }

            // Reconnect recovery: if PS2 restarted with seq 0 without DISCOVERY (e.g. after no_message probe)
            if (baseHdr.SeqNr == 0 && session.RxExpected > 1)
            {
                session.ResetSequenceState(remote);
            }
            else
            {
                // Out of order -> send NACK with expected seq
                SendAck(socket, remote, session.TxSeq, session.RxExpected, isAck: false);
                return;
            }
        }

        // In-order packet accepted
        ushort receivedSeq = baseHdr.SeqNr;
        session.RxExpected = (ushort)((receivedSeq + 1) & 0x0FFF);
        session.HasLastRequest = true;
        session.LastRequestSeq = receivedSeq;
        session.LastSingleReply = null;

        int payloadLen = Math.Min(dataHdr.TotalPayloadBytes, availablePayload);
        ReadOnlySpan<byte> payload = packet.Slice(6, payloadLen);
        byte msgType = payload[0];

        // Message type 0 probe (udprdma.c): ACK silently, no reply
        if (msgType == 0)
        {
            SendAck(socket, remote, session.TxSeq, receivedSeq, isAck: true);
            return;
        }

        switch (msgType)
        {
            case UdpfsProtocol.MsgBreadReq:
                HandleBread(socket, session, receivedSeq, payload);
                break;

            case UdpfsProtocol.MsgReadReq:
                HandleRead(socket, session, receivedSeq, payload);
                break;

            case UdpfsProtocol.MsgOpenReq:
                HandleOpen(socket, session, receivedSeq, payload);
                break;

            case UdpfsProtocol.MsgCloseReq:
                HandleClose(socket, session, receivedSeq, payload);
                break;

            case UdpfsProtocol.MsgWriteReq:
                HandleWriteStart(socket, session, receivedSeq, payload, isBlock: false);
                break;

            case UdpfsProtocol.MsgBwriteReq:
                HandleWriteStart(socket, session, receivedSeq, payload, isBlock: true);
                break;

            case UdpfsProtocol.MsgWriteData:
                HandleWriteDataChunk(socket, session, receivedSeq, payload);
                break;

            case UdpfsProtocol.MsgLseekReq:
                HandleLseek(socket, session, receivedSeq, payload);
                break;

            case UdpfsProtocol.MsgDreadReq:
                HandleDread(socket, session, receivedSeq, payload);
                break;

            case UdpfsProtocol.MsgGetstatReq:
                HandleGetstat(socket, session, receivedSeq, payload);
                break;

            case UdpfsProtocol.MsgMkdirReq:
                HandlePathOp(socket, session, receivedSeq, payload, UdpfsProtocol.MsgMkdirReq);
                break;

            case UdpfsProtocol.MsgRemoveReq:
                HandlePathOp(socket, session, receivedSeq, payload, UdpfsProtocol.MsgRemoveReq);
                break;

            case UdpfsProtocol.MsgRmdirReq:
                HandlePathOp(socket, session, receivedSeq, payload, UdpfsProtocol.MsgRmdirReq);
                break;

            default:
                // Unknown message: ACK so client does not stall
                SendAck(socket, remote, session.TxSeq, receivedSeq, isAck: true);
                break;
        }
    }

    private void SendInform(Socket socket, IPEndPoint remote)
    {
        byte[] inform = UdpfsProtocol.BuildInformPacket(UdpfsProtocol.ServiceId);

        // Always send unicast INFORM back to the PS2's source IP:port
        SendRaw(socket, remote, inform, inform.Length);

        // If PS2 is on a different private subnet (e.g. PS2 192.168.1.10 vs PC 192.168.0.x),
        // also send INFORM via directed LAN subnet broadcasts + global broadcast from port 62966
        // so PS2's ministack receives PC's true LAN IP and auto-adapts its /24 subnet!
        var interfaces = UdpfsLanSecurity.GetActiveLanInterfaces();
        if (!UdpfsLanSecurity.IsInAnyLocalSubnet(remote.Address, interfaces))
        {
            var sentTargets = new HashSet<IPAddress>();
            foreach (var iface in interfaces)
            {
                if (sentTargets.Add(iface.BroadcastAddress))
                    SendRaw(socket, new IPEndPoint(iface.BroadcastAddress, remote.Port), inform, inform.Length);
            }

            if (sentTargets.Add(IPAddress.Broadcast))
                SendRaw(socket, new IPEndPoint(IPAddress.Broadcast, remote.Port), inform, inform.Length);
        }
    }

    private void HandleOpen(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 8)
        {
            SendSingleReply(socket, session, reqSeq,
                UdpfsProtocol.BuildOpenReply(-UdpfsProtocol.ErrInval, 0, 0, DateTime.MinValue, DateTime.MinValue));
            return;
        }

        bool isDir = payload[1] != 0;
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
        string relPath = payload.Length > 8 ? UdpfsProtocol.ReadNullTerminatedString(payload.Slice(8)) : string.Empty;

        if (!UdpfsLanSecurity.TryResolveSafePath(_rootFolder, relPath, out string fullPath))
        {
            SendSingleReply(socket, session, reqSeq,
                UdpfsProtocol.BuildOpenReply(-UdpfsProtocol.ErrAcces, 0, 0, DateTime.MinValue, DateTime.MinValue));
            return;
        }

        byte[] reply;
        try
        {
            if (isDir)
            {
                if (!Directory.Exists(fullPath))
                {
                    int err = File.Exists(fullPath) ? -UdpfsProtocol.ErrNotDir : -UdpfsProtocol.ErrNoEnt;
                    reply = UdpfsProtocol.BuildOpenReply(err, 0, 0, DateTime.MinValue, DateTime.MinValue);
                }
                else
                {
                    var di = new DirectoryInfo(fullPath);
                    var enumOpts = new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = false,
                        AttributesToSkip = 0
                    };

                    var entries = new List<DirEntrySnapshot>();
                    foreach (FileSystemInfo fsi in di.EnumerateFileSystemInfos("*", enumOpts))
                    {
                        try
                        {
                            bool entryIsDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                            long entrySize = entryIsDir ? 0 : ((FileInfo)fsi).Length;
                            entries.Add(new DirEntrySnapshot(
                                fsi.Name,
                                entryIsDir,
                                entrySize,
                                fsi.CreationTime,
                                fsi.LastAccessTime,
                                fsi.LastWriteTime));
                        }
                        catch
                        {
                            // Skip inaccessible single entry without failing directory listing
                        }
                    }

                    int handleId = AllocateHandleSlot();
                    _handles[handleId] = new OpenHandle
                    {
                        HandleId = handleId,
                        FullPath = fullPath,
                        IsDir = true,
                        DirEntries = entries.ToArray(),
                        DirCursor = 0,
                        LastUsedTicks = Environment.TickCount64
                    };
                    _activeHandleCount = _handles.Count;
                    NotifyStatusChanged(force: false);

                    reply = UdpfsProtocol.BuildOpenReply(handleId, UdpfsProtocol.DirMode, 0, di.CreationTime, di.LastWriteTime);
                }
            }
            else
            {
                if (Directory.Exists(fullPath))
                {
                    reply = UdpfsProtocol.BuildOpenReply(-UdpfsProtocol.ErrIsDir, 0, 0, DateTime.MinValue, DateTime.MinValue);
                }
                else
                {
                    bool wantWrite = (flags & UdpfsProtocol.FioOWronly) != 0;
                    bool wantRead = (flags & UdpfsProtocol.FioORdonly) != 0 || !wantWrite;
                    FileAccess access = (wantRead && wantWrite)
                        ? FileAccess.ReadWrite
                        : (wantWrite ? FileAccess.Write : FileAccess.Read);

                    bool creat = (flags & UdpfsProtocol.FioOCreat) != 0;
                    bool trunc = (flags & UdpfsProtocol.FioOTrunc) != 0;
                    bool excl = (flags & UdpfsProtocol.FioOExcl) != 0;
                    bool append = (flags & UdpfsProtocol.FioOAppend) != 0;

                    FileMode mode;
                    if (creat && excl) mode = FileMode.CreateNew;
                    else if (creat && trunc) mode = FileMode.Create;
                    else if (creat) mode = FileMode.OpenOrCreate;
                    else if (trunc) mode = FileMode.Truncate;
                    else mode = FileMode.Open;

                    if (creat)
                    {
                        string? parent = Path.GetDirectoryName(fullPath);
                        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                            Directory.CreateDirectory(parent);
                    }

                    // Use FileOptions.None (not SequentialScan, which evicts pages aggressively on
                    // interleaved multi-stream ISO reads like God of War PART1.PAK). Read-only handles
                    // are served via our dedicated 32 MiB multi-stream UdpfsReadAheadCache in RAM.
                    var fs = new FileStream(fullPath, mode, access, FileShare.ReadWrite, bufferSize: 65536, FileOptions.None);
                    if (append)
                        fs.Seek(0, SeekOrigin.End);

                    long fileLen = fs.Length;
                    var fi = new FileInfo(fullPath);
                    int handleId = AllocateHandleSlot();
                    string displayRel = string.IsNullOrWhiteSpace(relPath)
                        ? Path.GetRelativePath(_rootFolder, fullPath).Replace('\\', '/')
                        : relPath.Replace('\\', '/').TrimStart('/');
                    _handles[handleId] = new OpenHandle
                    {
                        HandleId = handleId,
                        FullPath = fullPath,
                        RelativePath = displayRel,
                        IsDir = false,
                        IsAppend = append,
                        CanWrite = wantWrite,
                        FileLength = fileLen,
                        Stream = fs,
                        LastUsedTicks = Environment.TickCount64
                    };

                    if (!wantWrite && fileLen > 0)
                    {
                        try
                        {
                            _readAheadCache?.RegisterReadOnlyHandle(handleId, fullPath, fileLen);
                        }
                        catch
                        {
                            // Fall back to direct RandomAccess.Read if secondary handle cannot be opened
                        }
                    }

                    _activeHandleCount = _handles.Count;
                    NotifyStatusChanged(force: false);

                    reply = UdpfsProtocol.BuildOpenReply(handleId, UdpfsProtocol.FileMode, fileLen, fi.CreationTime, fi.LastWriteTime);
                }
            }
        }
        catch (Exception ex)
        {
            reply = UdpfsProtocol.BuildOpenReply(UdpfsProtocol.MapExceptionToPs2Errno(ex), 0, 0, DateTime.MinValue, DateTime.MinValue);
        }

        SendSingleReply(socket, session, reqSeq, reply);
    }

    private void HandleClose(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload)
    {
        int result = -UdpfsProtocol.ErrBadf;
        if (payload.Length >= 8)
        {
            int handleId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
            if (_handles.Remove(handleId, out OpenHandle? handle))
            {
                _readAheadCache?.UnregisterHandle(handleId);
                handle.Dispose();
                _activeHandleCount = _handles.Count;
                NotifyStatusChanged(force: false);
                result = 0;
            }
        }

        SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildCloseReply(result));
    }

    private void HandleRead(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 12)
        {
            SendResultDataTransfer(socket, session, reqSeq, -UdpfsProtocol.ErrInval, ReadOnlySpan<byte>.Empty);
            return;
        }

        int handleId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        uint reqSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
        int size = (int)Math.Min(reqSize, (uint)UdpfsProtocol.MaxReadBytes);

        if (!_handles.TryGetValue(handleId, out OpenHandle? handle) || handle.IsDir || handle.Stream == null)
        {
            SendResultDataTransfer(socket, session, reqSeq, -UdpfsProtocol.ErrBadf, ReadOnlySpan<byte>.Empty);
            return;
        }

        handle.LastUsedTicks = Environment.TickCount64;
        if (size <= 0)
        {
            SendResultDataTransfer(socket, session, reqSeq, 0, ReadOnlySpan<byte>.Empty);
            return;
        }

        int totalRead = 0;
        try
        {
            while (totalRead < size)
            {
                int n = handle.Stream.Read(_readBuf, totalRead, size - totalRead);
                if (n <= 0)
                    break;
                totalRead += n;
            }
        }
        catch (Exception ex)
        {
            SendResultDataTransfer(socket, session, reqSeq, UdpfsProtocol.MapExceptionToPs2Errno(ex), ReadOnlySpan<byte>.Empty);
            return;
        }

        if (totalRead > 0)
        {
            Interlocked.Add(ref _bytesServed, totalRead);
            Interlocked.Increment(ref _readOps);
            Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
            if (!string.IsNullOrEmpty(handle.RelativePath))
                _activeFilePath = handle.RelativePath;
        }

        SendResultDataTransfer(socket, session, reqSeq, totalRead, _readBuf.AsSpan(0, totalRead));
    }

    private void HandleBread(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16)
        {
            SendResultDataTransfer(socket, session, reqSeq, -UdpfsProtocol.ErrInval, ReadOnlySpan<byte>.Empty);
            return;
        }

        ushort sectorCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
        int handleId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        uint sectorLo = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
        uint sectorHi = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));

        if (!_handles.TryGetValue(handleId, out OpenHandle? handle) || handle.IsDir || handle.Stream == null)
        {
            SendResultDataTransfer(socket, session, reqSeq, -UdpfsProtocol.ErrBadf, ReadOnlySpan<byte>.Empty);
            return;
        }

        handle.LastUsedTicks = Environment.TickCount64;
        int clampedSectors = Math.Min((int)sectorCount, UdpfsProtocol.MaxSectorRead);
        int byteCount = clampedSectors * UdpfsProtocol.SectorSize;
        if (byteCount <= 0)
        {
            SendResultDataTransfer(socket, session, reqSeq, 0, ReadOnlySpan<byte>.Empty);
            return;
        }

        long byteOffset = (long)(((ulong)sectorHi << 32) | sectorLo) * UdpfsProtocol.SectorSize;
        int totalRead = 0;
        try
        {
            if (byteOffset < 0)
            {
                SendResultDataTransfer(socket, session, reqSeq, 0, ReadOnlySpan<byte>.Empty);
                return;
            }

            // Fast path: read-only ISO/ZSO handles served from our 32 MiB multi-stream RAM read-ahead cache
            // (eliminates 5400 RPM HDD seeks and GetFileSizeEx syscalls on every BREAD).
            UdpfsReadAheadCache? cache = !handle.CanWrite ? _readAheadCache : null;
            int cachedRead = cache != null ? cache.Read(handleId, byteOffset, _readBuf.AsSpan(0, byteCount)) : -1;
            if (cachedRead >= 0)
            {
                totalRead = cachedRead;
            }
            else
            {
                var safeHandle = handle.Stream.SafeFileHandle;
                long fileLen = RandomAccess.GetLength(safeHandle);
                if (byteOffset >= fileLen)
                {
                    SendResultDataTransfer(socket, session, reqSeq, 0, ReadOnlySpan<byte>.Empty);
                    return;
                }

                // Writable files (e.g. VMC) bypass read-ahead cache and read directly from OS Page Cache.
                while (totalRead < byteCount)
                {
                    int n = RandomAccess.Read(safeHandle, _readBuf.AsSpan(totalRead, byteCount - totalRead), byteOffset + totalRead);
                    if (n <= 0)
                        break;
                    totalRead += n;
                }
            }
        }
        catch (Exception ex)
        {
            SendResultDataTransfer(socket, session, reqSeq, UdpfsProtocol.MapExceptionToPs2Errno(ex), ReadOnlySpan<byte>.Empty);
            return;
        }

        if (totalRead > 0)
        {
            Interlocked.Add(ref _bytesServed, totalRead);
            Interlocked.Increment(ref _readOps);
            Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
            if (!string.IsNullOrEmpty(handle.RelativePath))
                _activeFilePath = handle.RelativePath;
        }

        SendResultDataTransfer(socket, session, reqSeq, totalRead, _readBuf.AsSpan(0, totalRead));
    }

    private void HandleWriteStart(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload, bool isBlock)
    {
        int reqHeaderSize = isBlock ? 16 : 12;
        if (payload.Length < reqHeaderSize)
        {
            SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildWriteDone(-UdpfsProtocol.ErrInval));
            return;
        }

        int handleId;
        int totalSize;
        long blockByteOffset = 0;

        if (isBlock)
        {
            ushort sectorCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
            handleId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
            uint sectorLo = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
            uint sectorHi = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));
            blockByteOffset = (long)(((ulong)sectorHi << 32) | sectorLo) * UdpfsProtocol.SectorSize;
            totalSize = sectorCount * UdpfsProtocol.SectorSize;
        }
        else
        {
            handleId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
            totalSize = rawSize > 4 * 1024 * 1024 ? -1 : (int)rawSize;
        }

        bool hasCombinedChunk = payload.Length >= reqHeaderSize + 8 && payload[reqHeaderSize] == UdpfsProtocol.MsgWriteData;

        if (totalSize < 0)
        {
            SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildWriteDone(-UdpfsProtocol.ErrInval));
            return;
        }

        session.PendingWrite = new PendingWriteState
        {
            IsBlock = isBlock,
            Handle = handleId,
            BlockByteOffset = blockByteOffset,
            ExpectedBytes = totalSize,
            TotalChunks = 0,
            ReceivedChunks = 0,
            Buffer = totalSize > 0 ? new byte[totalSize] : Array.Empty<byte>()
        };

        // Combined header format used by PS2 udpfs_core.c: [WRITE_REQ/BWRITE_REQ][WRITE_DATA][data]
        if (hasCombinedChunk)
        {
            IngestWriteChunkAndMaybeComplete(socket, session, reqSeq, payload.Slice(reqHeaderSize));
        }
        else if (totalSize == 0)
        {
            CommitPendingWrite(socket, session, reqSeq);
        }
        else
        {
            // Standalone WRITE_REQ header before WRITE_DATA chunks
            SendAck(socket, session.EndPoint, session.TxSeq, reqSeq, isAck: true);
        }
    }

    private void HandleWriteDataChunk(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload)
    {
        if (session.PendingWrite == null)
        {
            SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildWriteDone(-UdpfsProtocol.ErrInval));
            return;
        }

        IngestWriteChunkAndMaybeComplete(socket, session, reqSeq, payload);
    }

    private void IngestWriteChunkAndMaybeComplete(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> writeData)
    {
        PendingWriteState? pending = session.PendingWrite;
        if (pending == null || writeData.Length < 8)
        {
            session.PendingWrite = null;
            SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildWriteDone(-UdpfsProtocol.ErrInval));
            return;
        }

        ushort chunkNr = BinaryPrimitives.ReadUInt16LittleEndian(writeData.Slice(2, 2));
        ushort chunkSize = BinaryPrimitives.ReadUInt16LittleEndian(writeData.Slice(4, 2));
        ushort totalChunks = BinaryPrimitives.ReadUInt16LittleEndian(writeData.Slice(6, 2));

        pending.TotalChunks = totalChunks;
        int dataAvailable = writeData.Length - 8;
        int copyLen = Math.Min((int)chunkSize, dataAvailable);

        if (pending.SeenChunkNumbers.Add(chunkNr))
        {
            if (copyLen > 0 && pending.WrittenLength + copyLen <= pending.Buffer.Length)
            {
                writeData.Slice(8, copyLen).CopyTo(pending.Buffer.AsSpan(pending.WrittenLength));
                pending.WrittenLength += copyLen;
            }
            pending.ReceivedChunks++;
        }

        bool done = totalChunks == 0 || pending.ReceivedChunks >= totalChunks || pending.WrittenLength >= pending.ExpectedBytes;

        // Always ACK each incoming write chunk immediately so PS2 udprdma_send_ll never times out
        SendAck(socket, session.EndPoint, session.TxSeq, reqSeq, isAck: true);

        if (done)
            CommitPendingWrite(socket, session, reqSeq);
    }

    private void CommitPendingWrite(Socket socket, PeerSession session, ushort reqSeq)
    {
        PendingWriteState? pending = session.PendingWrite;
        session.PendingWrite = null;

        int result;
        if (pending == null)
        {
            result = -UdpfsProtocol.ErrInval;
        }
        else if (!_handles.TryGetValue(pending.Handle, out OpenHandle? handle) || handle.IsDir || handle.Stream == null)
        {
            result = -UdpfsProtocol.ErrBadf;
        }
        else if (!handle.CanWrite)
        {
            result = -UdpfsProtocol.ErrAcces;
        }
        else
        {
            handle.LastUsedTicks = Environment.TickCount64;
            try
            {
                if (pending.IsBlock)
                {
                    if (pending.BlockByteOffset < 0)
                    {
                        result = -UdpfsProtocol.ErrInval;
                    }
                    else
                    {
                        if (pending.WrittenLength > 0)
                        {
                            RandomAccess.Write(
                                handle.Stream.SafeFileHandle,
                                pending.Buffer.AsSpan(0, pending.WrittenLength),
                                pending.BlockByteOffset);
                        }
                        result = pending.WrittenLength;
                    }
                }
                else
                {
                    if (handle.IsAppend)
                        handle.Stream.Seek(0, SeekOrigin.End);
                    if (pending.WrittenLength > 0)
                        handle.Stream.Write(pending.Buffer, 0, pending.WrittenLength);
                    handle.Stream.Flush();
                    result = pending.WrittenLength;
                }

                if (result > 0)
                {
                    Interlocked.Add(ref _bytesWritten, result);
                    Interlocked.Increment(ref _writeOps);
                    Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
                    if (!string.IsNullOrEmpty(handle.RelativePath))
                        _activeFilePath = handle.RelativePath;
                }
            }
            catch (Exception ex)
            {
                result = UdpfsProtocol.MapExceptionToPs2Errno(ex);
            }
        }

        SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildWriteDone(result));
    }

    private void HandleLseek(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16)
        {
            SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildLseekReply(-UdpfsProtocol.ErrInval));
            return;
        }

        byte whence = payload[1];
        int handleId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        uint offsetLo = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
        int offsetHi = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(12, 4));
        long offset = ((long)offsetHi << 32) | offsetLo;

        long result;
        if (!_handles.TryGetValue(handleId, out OpenHandle? handle) || handle.IsDir || handle.Stream == null)
        {
            result = -UdpfsProtocol.ErrBadf;
        }
        else
        {
            handle.LastUsedTicks = Environment.TickCount64;
            try
            {
                SeekOrigin origin = whence switch
                {
                    UdpfsProtocol.SeekSet => SeekOrigin.Begin,
                    UdpfsProtocol.SeekCur => SeekOrigin.Current,
                    UdpfsProtocol.SeekEnd => SeekOrigin.End,
                    _ => (SeekOrigin)(-1)
                };

                result = !Enum.IsDefined(origin)
                    ? -UdpfsProtocol.ErrInval
                    : handle.Stream.Seek(offset, origin);
            }
            catch (IOException)
            {
                result = -UdpfsProtocol.ErrInval;
            }
            catch (Exception ex)
            {
                result = UdpfsProtocol.MapExceptionToPs2Errno(ex);
            }
        }

        SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildLseekReply(result));
    }

    private void HandleDread(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload)
    {
        byte[] reply;
        if (payload.Length < 8)
        {
            reply = UdpfsProtocol.BuildDreadReply(-UdpfsProtocol.ErrInval, null, 0, 0, DateTime.MinValue, DateTime.MinValue, DateTime.MinValue);
        }
        else
        {
            int handleId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
            if (!_handles.TryGetValue(handleId, out OpenHandle? handle) || !handle.IsDir || handle.DirEntries == null)
            {
                reply = UdpfsProtocol.BuildDreadReply(-UdpfsProtocol.ErrBadf, null, 0, 0, DateTime.MinValue, DateTime.MinValue, DateTime.MinValue);
            }
            else
            {
                handle.LastUsedTicks = Environment.TickCount64;
                if (handle.DirCursor >= handle.DirEntries.Length)
                {
                    reply = UdpfsProtocol.BuildDreadReply(0, null, 0, 0, DateTime.MinValue, DateTime.MinValue, DateTime.MinValue);
                }
                else
                {
                    DirEntrySnapshot entry = handle.DirEntries[handle.DirCursor++];
                    reply = UdpfsProtocol.BuildDreadReply(
                        1,
                        entry.Name,
                        entry.IsDir ? UdpfsProtocol.DirMode : UdpfsProtocol.FileMode,
                        entry.Size,
                        entry.CreationTime,
                        entry.LastAccessTime,
                        entry.LastWriteTime);
                }
            }
        }

        SendSingleReply(socket, session, reqSeq, reply);
    }

    private void HandleGetstat(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload)
    {
        string relPath = payload.Length > 4 ? UdpfsProtocol.ReadNullTerminatedString(payload.Slice(4)) : string.Empty;
        byte[] reply;

        if (!UdpfsLanSecurity.TryResolveSafePath(_rootFolder, relPath, out string fullPath))
        {
            reply = UdpfsProtocol.BuildGetstatReply(-UdpfsProtocol.ErrAcces, 0, 0, DateTime.MinValue, DateTime.MinValue, DateTime.MinValue);
        }
        else
        {
            try
            {
                if (Directory.Exists(fullPath))
                {
                    var di = new DirectoryInfo(fullPath);
                    reply = UdpfsProtocol.BuildGetstatReply(0, UdpfsProtocol.DirMode, 0, di.CreationTime, di.LastAccessTime, di.LastWriteTime);
                }
                else if (File.Exists(fullPath))
                {
                    var fi = new FileInfo(fullPath);
                    reply = UdpfsProtocol.BuildGetstatReply(0, UdpfsProtocol.FileMode, fi.Length, fi.CreationTime, fi.LastAccessTime, fi.LastWriteTime);
                }
                else
                {
                    reply = UdpfsProtocol.BuildGetstatReply(-UdpfsProtocol.ErrNoEnt, 0, 0, DateTime.MinValue, DateTime.MinValue, DateTime.MinValue);
                }
            }
            catch (Exception ex)
            {
                reply = UdpfsProtocol.BuildGetstatReply(UdpfsProtocol.MapExceptionToPs2Errno(ex), 0, 0, DateTime.MinValue, DateTime.MinValue, DateTime.MinValue);
            }
        }

        SendSingleReply(socket, session, reqSeq, reply);
    }

    private void HandlePathOp(Socket socket, PeerSession session, ushort reqSeq, ReadOnlySpan<byte> payload, byte opType)
    {
        string relPath = payload.Length > 4 ? UdpfsProtocol.ReadNullTerminatedString(payload.Slice(4)) : string.Empty;
        int result;

        if (!UdpfsLanSecurity.TryResolveSafePath(_rootFolder, relPath, out string fullPath))
        {
            result = -UdpfsProtocol.ErrAcces;
        }
        else
        {
            string normalizedRoot = Path.GetFullPath(_rootFolder).TrimEnd(Path.DirectorySeparatorChar);
            string normalizedTarget = fullPath.TrimEnd(Path.DirectorySeparatorChar);
            bool isRoot = normalizedTarget.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase);

            try
            {
                switch (opType)
                {
                    case UdpfsProtocol.MsgMkdirReq:
                        if (Directory.Exists(fullPath) || File.Exists(fullPath))
                            result = -UdpfsProtocol.ErrExist;
                        else
                        {
                            Directory.CreateDirectory(fullPath);
                            result = 0;
                        }
                        break;

                    case UdpfsProtocol.MsgRemoveReq:
                        if (isRoot || Directory.Exists(fullPath))
                            result = -UdpfsProtocol.ErrIsDir;
                        else if (!File.Exists(fullPath))
                            result = -UdpfsProtocol.ErrNoEnt;
                        else
                        {
                            File.Delete(fullPath);
                            result = 0;
                        }
                        break;

                    case UdpfsProtocol.MsgRmdirReq:
                        if (isRoot)
                            result = -UdpfsProtocol.ErrAcces;
                        else if (File.Exists(fullPath))
                            result = -UdpfsProtocol.ErrNotDir;
                        else if (!Directory.Exists(fullPath))
                            result = -UdpfsProtocol.ErrNoEnt;
                        else
                        {
                            Directory.Delete(fullPath, recursive: false);
                            result = 0;
                        }
                        break;

                    default:
                        result = -UdpfsProtocol.ErrInval;
                        break;
                }
            }
            catch (Exception ex)
            {
                result = UdpfsProtocol.MapExceptionToPs2Errno(ex);
            }
        }

        SendSingleReply(socket, session, reqSeq, UdpfsProtocol.BuildResultReply(result));
    }

    private void SendSingleReply(Socket socket, PeerSession session, ushort ackSeq, ReadOnlySpan<byte> replyPayload)
    {
        ushort seq = session.TxSeq;
        session.TxSeq = (ushort)((session.TxSeq + 1) & 0x0FFF);

        int len = UdpfsProtocol.WriteDataPacket(
            _txSlots[0],
            seqNr: seq,
            seqNrAck: ackSeq,
            flags: (byte)(UdpfsProtocol.FlagAck | UdpfsProtocol.FlagFin),
            appHeader: ReadOnlySpan<byte>.Empty,
            data: replyPayload);
        _txSlotLengths[0] = len;

        // Cache single-packet reply for duplicate-request fast recovery
        byte[] cached = new byte[len];
        Buffer.BlockCopy(_txSlots[0], 0, cached, 0, len);
        session.LastSingleReply = cached;

        SendReliable(socket, session, seq, packetCount: 1);
    }

    private void SendResultDataTransfer(
        Socket socket,
        PeerSession session,
        ushort ackSeq,
        int resultValue,
        ReadOnlySpan<byte> data)
    {
        UdpfsProtocol.WriteResultReply(_resultHdrBuf, resultValue);
        ushort startSeq = session.TxSeq;
        int packetCount = 0;

        if (resultValue <= 0 || data.IsEmpty)
        {
            ushort seq = session.TxSeq;
            session.TxSeq = (ushort)((session.TxSeq + 1) & 0x0FFF);

            _txSlotLengths[0] = UdpfsProtocol.WriteDataPacket(
                _txSlots[0],
                seqNr: seq,
                seqNrAck: ackSeq,
                flags: (byte)(UdpfsProtocol.FlagAck | UdpfsProtocol.FlagFin),
                appHeader: _resultHdrBuf,
                data: ReadOnlySpan<byte>.Empty);
            packetCount = 1;
        }
        else
        {
            int offset = 0;
            int remaining = data.Length;
            bool first = true;

            while (remaining > 0 && packetCount < MaxTxSlots)
            {
                int chunk = Math.Min(remaining, UdpfsProtocol.DmaChunkSize);
                bool isLast = (remaining - chunk) == 0;
                ushort seq = session.TxSeq;
                session.TxSeq = (ushort)((session.TxSeq + 1) & 0x0FFF);

                byte flags = isLast
                    ? (byte)(UdpfsProtocol.FlagAck | UdpfsProtocol.FlagFin)
                    : UdpfsProtocol.FlagAck;

                _txSlotLengths[packetCount] = UdpfsProtocol.WriteDataPacket(
                    _txSlots[packetCount],
                    seqNr: seq,
                    seqNrAck: ackSeq,
                    flags: flags,
                    appHeader: first ? _resultHdrBuf : ReadOnlySpan<byte>.Empty,
                    data: data.Slice(offset, chunk));

                packetCount++;
                offset += chunk;
                remaining -= chunk;
                first = false;
            }
        }

        if (packetCount == 1)
        {
            int len0 = _txSlotLengths[0];
            byte[] cached = new byte[len0];
            Buffer.BlockCopy(_txSlots[0], 0, cached, 0, len0);
            session.LastSingleReply = cached;
        }

        SendReliable(socket, session, startSeq, packetCount);
    }

    private static int GetRetransmitTimeoutMs(int retries) => retries switch
    {
        0 => 35,
        1 => 60,
        2 => 100,
        _ => 150
    };

    private static void PaceMicroseconds(long lastSendTimestamp, int pacingUs)
    {
        if (pacingUs <= 0 || lastSendTimestamp == 0)
            return;

        long targetTicks = (long)(pacingUs * (Stopwatch.Frequency / 1_000_000.0));
        if (targetTicks <= 0)
            return;

        while (Stopwatch.GetTimestamp() - lastSendTimestamp < targetTicks)
            Thread.SpinWait(16);
    }

    /// <summary>
    /// Zero-allocation Go-Back-N reliable transmitter matching PS2 udprdma.c
    /// (SendWindow = 10, PS2 ACK window = 4, 1408 B pure-DMA chunks, immediate NACK rewind,
    /// 35 ms fast LAN backoff, adaptive 1 Gbps -> 100 Mbps micro-pacing, and lossless deferral
    /// of pipelined requests).
    /// </summary>
    private void SendReliable(Socket socket, PeerSession session, ushort startSeq, int packetCount)
    {
        int baseIdx = 0;
        int nextToSend = 0;
        int retries = 0;
        bool hadLoss = false;
        bool usePacing = packetCount > 1 && !IPAddress.IsLoopback(session.Address);
        long lastSendTs = 0;
        _deferredScratch.Clear();

        try
        {
            while (baseIdx < packetCount && !_stopRequested)
            {
                bool sentAny = false;
                while (nextToSend < packetCount && (nextToSend - baseIdx) < UdpfsProtocol.SendWindow)
                {
                    if (usePacing && lastSendTs != 0)
                        PaceMicroseconds(lastSendTs, session.PacingUs);

                    SendRaw(socket, session.EndPoint, _txSlots[nextToSend], _txSlotLengths[nextToSend]);
                    if (usePacing)
                        lastSendTs = Stopwatch.GetTimestamp();

                    nextToSend++;
                    sentAny = true;
                }

                int timeoutMs = GetRetransmitTimeoutMs(retries);
                long deadlineTicks = Stopwatch.GetTimestamp() + (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));

                while (baseIdx < packetCount && !_stopRequested)
                {
                    if (!TryReceiveIncoming(socket, deadlineTicks, out IPEndPoint? remote, out ReadOnlySpan<byte> incomingSpan))
                    {
                        // Timeout expired waiting for ACK/NACK
                        Interlocked.Increment(ref _timeouts);
                        hadLoss = true;
                        retries++;
                        if (retries > MaxRetransmits)
                            return;

                        if (usePacing)
                        {
                            session.PacingUs = Math.Min(MaxPacingUs, session.PacingUs + PacingStepUpUs);
                            session.CleanMultiTransfers = 0;
                            Volatile.Write(ref _pacingMicroseconds, session.PacingUs);
                        }

                        // Go-Back-N retransmit from baseIdx
                        int resentCount = nextToSend - baseIdx;
                        if (resentCount > 0)
                            Interlocked.Add(ref _retransmits, resentCount);
                        nextToSend = baseIdx;
                        break;
                    }

                    if (!remote!.Address.Equals(session.Address))
                    {
                        _deferredScratch.Add((remote, incomingSpan.ToArray()));
                        continue;
                    }

                    if (!UdpfsProtocol.TryParseBaseHeader(incomingSpan, out var hdr))
                        continue;

                    if (hdr.PacketType == UdpfsProtocol.PtDiscovery)
                    {
                        // Peer restarted / re-discovered: abort current send and let main loop handle DISCOVERY
                        _deferredScratch.Add((remote, incomingSpan.ToArray()));
                        return;
                    }

                    if (hdr.PacketType != UdpfsProtocol.PtData)
                        continue;

                    var dh = UdpfsProtocol.ParseDataHeader(incomingSpan);
                    bool needResendOrSlide = false;

                    if (dh.IsAck)
                    {
                        bool advanced = false;
                        while (baseIdx < nextToSend)
                        {
                            ushort pktSeq = (ushort)((startSeq + baseIdx) & 0x0FFF);
                            if (!UdpfsProtocol.AckCovers(dh.SeqNrAck, pktSeq))
                                break;
                            baseIdx++;
                            advanced = true;
                        }
                        if (advanced)
                        {
                            retries = 0;
                            needResendOrSlide = true;
                        }
                    }
                    else
                    {
                        // NACK: dh.SeqNrAck is the exact seq the PS2 expects next
                        int matchIdx = -1;
                        for (int i = baseIdx; i < nextToSend; i++)
                        {
                            ushort pktSeq = (ushort)((startSeq + i) & 0x0FFF);
                            if (pktSeq == dh.SeqNrAck)
                            {
                                matchIdx = i;
                                break;
                            }
                        }

                        if (matchIdx >= 0)
                        {
                            Interlocked.Increment(ref _nacksReceived);
                            hadLoss = true;
                            int rewound = nextToSend - matchIdx;
                            if (rewound > 0)
                                Interlocked.Add(ref _retransmits, rewound);

                            if (usePacing)
                            {
                                session.PacingUs = Math.Min(MaxPacingUs, session.PacingUs + PacingStepUpUs);
                                session.CleanMultiTransfers = 0;
                                Volatile.Write(ref _pacingMicroseconds, session.PacingUs);
                            }

                            baseIdx = matchIdx;
                            nextToSend = matchIdx;
                            retries = 0;
                            needResendOrSlide = true;
                        }
                    }

                    if (dh.TotalPayloadBytes > 0)
                    {
                        ushort prevReqSeq = (ushort)((session.RxExpected - 1) & 0x0FFF);
                        if (baseIdx < packetCount && hdr.SeqNr == prevReqSeq)
                        {
                            // PS2 retransmitted the same request because it missed our reply: resend immediately
                            int resent = nextToSend - baseIdx;
                            if (resent > 0)
                                Interlocked.Add(ref _retransmits, resent);
                            nextToSend = baseIdx;
                            needResendOrSlide = true;
                        }
                        else
                        {
                            // Pipelined next request (whose piggybacked ACK may have just finished this transfer)
                            _deferredScratch.Add((remote, incomingSpan.ToArray()));
                        }
                    }

                    if (needResendOrSlide || baseIdx >= packetCount)
                        break;

                    if (!sentAny)
                        break;
                }
            }

            if (usePacing && !hadLoss && baseIdx >= packetCount)
            {
                session.CleanMultiTransfers++;
                if (session.CleanMultiTransfers >= CleanTransfersBeforeRelax)
                {
                    session.CleanMultiTransfers = 0;
                    if (session.PacingUs > BasePacingUs)
                    {
                        session.PacingUs = Math.Max(BasePacingUs, session.PacingUs - PacingStepDownUs);
                        Volatile.Write(ref _pacingMicroseconds, session.PacingUs);
                    }
                }
            }
        }
        finally
        {
            if (_deferredScratch.Count > 0)
            {
                if (_pendingPackets.Count > 0)
                {
                    var existing = _pendingPackets.ToArray();
                    _pendingPackets.Clear();
                    foreach (var d in _deferredScratch)
                        _pendingPackets.Enqueue(d);
                    foreach (var e in existing)
                        _pendingPackets.Enqueue(e);
                }
                else
                {
                    foreach (var d in _deferredScratch)
                        _pendingPackets.Enqueue(d);
                }
                _deferredScratch.Clear();
            }
        }
    }

    private bool TryReceiveIncoming(
        Socket socket,
        long deadlineTicks,
        out IPEndPoint? remote,
        out ReadOnlySpan<byte> data)
    {
        if (_pendingPackets.Count > 0)
        {
            var queued = _pendingPackets.Dequeue();
            remote = queued.Remote;
            data = queued.Data;
            return true;
        }

        EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
        while (!_stopRequested)
        {
            long remainingTicks = deadlineTicks - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
            {
                remote = null;
                data = ReadOnlySpan<byte>.Empty;
                return false;
            }

            int rxLen;
            try
            {
                if (socket.Available == 0)
                {
                    int pollUs = (int)Math.Min(Math.Max(1000, remainingTicks * 1_000_000L / Stopwatch.Frequency), 25_000);
                    if (!socket.Poll(pollUs, SelectMode.SelectRead))
                        continue;
                }

                rxLen = socket.ReceiveFrom(_rxBuf, 0, _rxBuf.Length, SocketFlags.None, ref ep);
            }
            catch (ObjectDisposedException)
            {
                remote = null;
                data = ReadOnlySpan<byte>.Empty;
                return false;
            }
            catch (SocketException) when (_stopRequested)
            {
                remote = null;
                data = ReadOnlySpan<byte>.Empty;
                return false;
            }
            catch (SocketException)
            {
                continue;
            }

            if (rxLen <= 0 || ep is not IPEndPoint ipEp)
                continue;

            if (!UdpfsLanSecurity.IsPrivateLanAddress(ipEp.Address))
                continue;

            remote = ipEp;
            data = _rxBuf.AsSpan(0, rxLen);
            return true;
        }

        remote = null;
        data = ReadOnlySpan<byte>.Empty;
        return false;
    }

    private void SendAck(Socket socket, IPEndPoint target, ushort txSeq, ushort ackSeq, bool isAck)
    {
        int len = UdpfsProtocol.WriteAckPacket(_ackBuf, txSeq, ackSeq, isAck);
        SendRaw(socket, target, _ackBuf, len);
    }

    private static void SendRaw(Socket socket, IPEndPoint target, byte[] buffer, int length)
    {
        try
        {
            socket.SendTo(buffer, 0, length, SocketFlags.None, target);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private int AllocateHandleSlot()
    {
        if (_handles.Count >= MaxHandles)
        {
            // Evict least-recently-used handle so repeated PS2 hard resets never exhaust handles
            OpenHandle? oldest = null;
            foreach (OpenHandle h in _handles.Values)
            {
                if (oldest == null || h.LastUsedTicks < oldest.LastUsedTicks)
                    oldest = h;
            }
            if (oldest != null && _handles.Remove(oldest.HandleId, out _))
            {
                _readAheadCache?.UnregisterHandle(oldest.HandleId);
                oldest.Dispose();
            }
        }

        for (int tries = 0; tries < 1024; tries++)
        {
            int candidate = _nextHandleId++;
            if (_nextHandleId > 0x7FFF)
                _nextHandleId = 1;
            if (!_handles.ContainsKey(candidate))
                return candidate;
        }

        throw new IOException("No free UDPFS handles available.");
    }

    private void CloseAllHandles()
    {
        foreach (OpenHandle h in _handles.Values)
        {
            try { h.Dispose(); } catch { }
        }
        _handles.Clear();
    }

    private void NotifyStatusChanged(bool force)
    {
        long now = Environment.TickCount64;
        if (!force)
        {
            long prev = Interlocked.Read(ref _lastTelemetryNotifyTicks);
            if (now - prev < 250)
                return;
        }
        Interlocked.Exchange(ref _lastTelemetryNotifyTicks, now);
        StatusChanged?.Invoke();
    }
}
