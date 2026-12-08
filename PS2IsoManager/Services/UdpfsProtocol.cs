using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace PS2IsoManager.Services;

/// <summary>
/// Wire-level UDPRDMA + UDPFS binary protocol constants and little-endian serializers,
/// matching PS2-Launcher's udprdma_packet.h, udpfs_packet.h, udprdma_seq.h, and PS2SDK iox_stat/io_common.
/// </summary>
public static class UdpfsProtocol
{
    public const int UdpfsPort = 62966;          // 0xF5F6
    public const ushort ServiceId = 0xF5F5;      // UDPRDMA_SVC_UDPFS
    public const int MaxPayload = 1408;          // UDPRDMA_MAX_PAYLOAD (11 * 128 B pure SMAP DMA)
    public const int DmaChunkSize = 1408;        // 11 * 128 B (100% SMAP DMA, fits 1500 MTU with 8 B app hdr)
    public const int SendWindow = 10;            // <= 14.6 KiB in-flight (fits 16 KiB SMAP RX FIFO; PS2 ACKs every 4)
    public const int SectorSize = 512;
    public const int MaxPathBytes = 256;
    public const int MaxReadBytes = 64 * 1024;
    public const int MaxSectorRead = 128;

    // UDPRDMA packet types (4-bit field)
    public const byte PtDiscovery = 0;
    public const byte PtInform = 1;
    public const byte PtData = 2;

    // UDPRDMA DATA flags (2-bit field)
    public const byte FlagAck = 1 << 0;
    public const byte FlagFin = 1 << 1;

    // UDPFS message types
    public const byte MsgOpenReq = 0x10;
    public const byte MsgOpenReply = 0x11;
    public const byte MsgCloseReq = 0x12;
    public const byte MsgCloseReply = 0x13;
    public const byte MsgReadReq = 0x14;
    public const byte MsgWriteReq = 0x16;
    public const byte MsgWriteData = 0x17;
    public const byte MsgWriteDone = 0x18;
    public const byte MsgLseekReq = 0x1A;
    public const byte MsgLseekReply = 0x1B;
    public const byte MsgDreadReq = 0x1C;
    public const byte MsgDreadReply = 0x1D;
    public const byte MsgGetstatReq = 0x1E;
    public const byte MsgGetstatReply = 0x1F;
    public const byte MsgMkdirReq = 0x20;
    public const byte MsgRemoveReq = 0x22;
    public const byte MsgRmdirReq = 0x24;
    public const byte MsgResultReply = 0x26;
    public const byte MsgBreadReq = 0x28;
    public const byte MsgBwriteReq = 0x2A;

    // PS2SDK io_common.h open flags (NOT Windows or Linux O_* flags)
    public const ushort FioORdonly = 0x0001;
    public const ushort FioOWronly = 0x0002;
    public const ushort FioORdwr = 0x0003;
    public const ushort FioOAppend = 0x0100;
    public const ushort FioOCreat = 0x0200;
    public const ushort FioOTrunc = 0x0400;
    public const ushort FioOExcl = 0x0800;

    // PS2SDK iox_stat.h file modes (NOT POSIX 0x4000/0x8000)
    public const uint FioSIfdir = 0x1000;
    public const uint FioSIfreg = 0x2000;
    public const uint DirMode = FioSIfdir | 0x01FF;
    public const uint FileMode = FioSIfreg | 0x01FF;

    // PS2SDK newlib errno values
    public const int ErrNoEnt = 2;
    public const int ErrIo = 5;
    public const int ErrBadf = 9;
    public const int ErrAcces = 13;
    public const int ErrExist = 17;
    public const int ErrNotDir = 20;
    public const int ErrIsDir = 21;
    public const int ErrInval = 22;
    public const int ErrMfile = 24;
    public const int ErrNoSpc = 28;
    public const int ErrNotEmpty = 90;
    public const int ErrNameTooLong = 91;

    // Seek whence
    public const byte SeekSet = 0;
    public const byte SeekCur = 1;
    public const byte SeekEnd = 2;

    public readonly record struct UdprdmaBaseHeader(byte PacketType, ushort SeqNr);

    public readonly record struct UdprdmaDataHeader(
        ushort SeqNrAck,
        byte Flags,
        byte HdrWordCount,
        ushort DataByteCount)
    {
        public bool IsAck => (Flags & FlagAck) != 0;
        public bool IsFin => (Flags & FlagFin) != 0;
        public int HdrByteCount => HdrWordCount * 4;
        public int TotalPayloadBytes => HdrByteCount + DataByteCount;
    }

    public static bool AckCovers(ushort acknowledged, ushort sent)
    {
        return ((acknowledged - sent) & 0x0FFF) < 0x0800;
    }

    public static int Align4(int length) => (length + 3) & ~3;

    public static bool TryParseBaseHeader(ReadOnlySpan<byte> packet, out UdprdmaBaseHeader header)
    {
        if (packet.Length < 6)
        {
            header = default;
            return false;
        }

        ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        header = new UdprdmaBaseHeader(
            PacketType: (byte)(raw & 0x000F),
            SeqNr: (ushort)((raw >> 4) & 0x0FFF));
        return true;
    }

    public static ushort ParseDiscoveryServiceId(ReadOnlySpan<byte> packet)
    {
        return BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(2, 2));
    }

    public static UdprdmaDataHeader ParseDataHeader(ReadOnlySpan<byte> packet)
    {
        uint raw = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(2, 4));
        return new UdprdmaDataHeader(
            SeqNrAck: (ushort)(raw & 0x0FFF),
            Flags: (byte)((raw >> 12) & 0x03),
            HdrWordCount: (byte)((raw >> 14) & 0x0F),
            DataByteCount: (ushort)((raw >> 18) & 0x3FFF));
    }

    public static void WriteBaseHeader(Span<byte> dst, byte packetType, ushort seqNr)
    {
        ushort raw = (ushort)((packetType & 0x0F) | ((seqNr & 0x0FFF) << 4));
        BinaryPrimitives.WriteUInt16LittleEndian(dst, raw);
    }

    public static void WriteDataHeader(Span<byte> dst, ushort seqNrAck, byte flags, byte hdrWordCount, ushort dataByteCount)
    {
        uint raw = (uint)(seqNrAck & 0x0FFF)
                   | ((uint)(flags & 0x03) << 12)
                   | ((uint)(hdrWordCount & 0x0F) << 14)
                   | ((uint)(dataByteCount & 0x3FFF) << 18);
        BinaryPrimitives.WriteUInt32LittleEndian(dst, raw);
    }

    public static byte[] BuildDiscoveryPacket(ushort serviceId = ServiceId)
    {
        byte[] pkt = new byte[6];
        WriteBaseHeader(pkt, PtDiscovery, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(2, 2), serviceId);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(4, 2), 0);
        return pkt;
    }

    public static byte[] BuildInformPacket(ushort serviceId = ServiceId)
    {
        byte[] pkt = new byte[6];
        WriteBaseHeader(pkt, PtInform, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(2, 2), serviceId);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(4, 2), 0);
        return pkt;
    }

    public static byte[] BuildAckPacket(ushort txSeqNr, ushort seqNrAck, bool isAck)
    {
        byte[] pkt = new byte[6];
        WriteAckPacket(pkt, txSeqNr, seqNrAck, isAck);
        return pkt;
    }

    public static int WriteAckPacket(Span<byte> dst, ushort txSeqNr, ushort seqNrAck, bool isAck)
    {
        WriteBaseHeader(dst, PtData, txSeqNr);
        WriteDataHeader(dst.Slice(2, 4), seqNrAck, isAck ? FlagAck : (byte)0, 0, 0);
        return 6;
    }

    /// <summary>
    /// Builds a UDPRDMA DATA datagram with optional 4-byte-aligned app header and raw data.
    /// The wire datagram is padded to a 4-byte payload boundary for PS2 SMAP RX FIFO word reads,
    /// while data_byte_count preserves the exact logical byte count.
    /// </summary>
    public static byte[] BuildDataPacket(
        ushort seqNr,
        ushort seqNrAck,
        byte flags,
        ReadOnlySpan<byte> appHeader,
        ReadOnlySpan<byte> data)
    {
        int paddedDataLen = Align4(data.Length);
        byte[] pkt = new byte[6 + appHeader.Length + paddedDataLen];
        WriteDataPacket(pkt, seqNr, seqNrAck, flags, appHeader, data);
        return pkt;
    }

    /// <summary>
    /// Zero-allocation serializer writing a UDPRDMA DATA datagram directly into a preallocated buffer.
    /// Returns the total wire length in bytes.
    /// </summary>
    public static int WriteDataPacket(
        Span<byte> dst,
        ushort seqNr,
        ushort seqNrAck,
        byte flags,
        ReadOnlySpan<byte> appHeader,
        ReadOnlySpan<byte> data)
    {
        if ((appHeader.Length & 3) != 0)
            throw new ArgumentException("App header must be 4-byte aligned.", nameof(appHeader));
        if (appHeader.Length > 60)
            throw new ArgumentOutOfRangeException(nameof(appHeader), "App header exceeds 60 bytes.");
        if (data.Length > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(data), "Data exceeds UDPRDMA_MAX_PAYLOAD.");

        int paddedDataLen = Align4(data.Length);
        int totalLen = 6 + appHeader.Length + paddedDataLen;
        if (dst.Length < totalLen)
            throw new ArgumentException("Destination buffer is too small.", nameof(dst));

        WriteBaseHeader(dst, PtData, seqNr);
        WriteDataHeader(dst.Slice(2, 4), seqNrAck, flags, (byte)(appHeader.Length / 4), (ushort)data.Length);

        if (!appHeader.IsEmpty)
            appHeader.CopyTo(dst.Slice(6));
        if (!data.IsEmpty)
            data.CopyTo(dst.Slice(6 + appHeader.Length));
        if (paddedDataLen > data.Length)
            dst.Slice(6 + appHeader.Length + data.Length, paddedDataLen - data.Length).Clear();

        return totalLen;
    }

    public static string ReadNullTerminatedString(ReadOnlySpan<byte> span)
    {
        int nul = span.IndexOf((byte)0);
        ReadOnlySpan<byte> slice = nul >= 0 ? span.Slice(0, nul) : span;
        return Encoding.UTF8.GetString(slice);
    }

    public static void WritePs2Timestamp(Span<byte> dst8, DateTime time)
    {
        dst8.Clear();
        if (time == DateTime.MinValue)
            return;

        DateTime local = time.Kind == DateTimeKind.Utc ? time.ToLocalTime() : time;
        dst8[0] = 0;
        dst8[1] = (byte)local.Second;
        dst8[2] = (byte)local.Minute;
        dst8[3] = (byte)local.Hour;
        dst8[4] = (byte)local.Day;
        dst8[5] = (byte)local.Month;
        BinaryPrimitives.WriteUInt16LittleEndian(dst8.Slice(6, 2), (ushort)local.Year);
    }

    public static byte[] BuildOpenReply(int handleOrNegErrno, uint mode, long size, DateTime ctime, DateTime mtime)
    {
        byte[] buf = new byte[36];
        buf[0] = MsgOpenReply;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), handleOrNegErrno);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), mode);
        ulong uSize = size > 0 ? (ulong)size : 0UL;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)(uSize & 0xFFFFFFFF));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), (uint)(uSize >> 32));
        WritePs2Timestamp(buf.AsSpan(20, 8), ctime);
        WritePs2Timestamp(buf.AsSpan(28, 8), mtime);
        return buf;
    }

    public static byte[] BuildCloseReply(int result)
    {
        byte[] buf = new byte[8];
        buf[0] = MsgCloseReply;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), result);
        return buf;
    }

    public static byte[] BuildWriteDone(int result)
    {
        byte[] buf = new byte[8];
        buf[0] = MsgWriteDone;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), result);
        return buf;
    }

    public static byte[] BuildResultReply(int result)
    {
        byte[] buf = new byte[8];
        WriteResultReply(buf, result);
        return buf;
    }

    public static void WriteResultReply(Span<byte> dst8, int result)
    {
        dst8.Slice(0, 8).Clear();
        dst8[0] = MsgResultReply;
        BinaryPrimitives.WriteInt32LittleEndian(dst8.Slice(4, 4), result);
    }

    public static byte[] BuildLseekReply(long newPositionOrNegErrno)
    {
        byte[] buf = new byte[12];
        buf[0] = MsgLseekReply;
        if (newPositionOrNegErrno < 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), (int)newPositionOrNegErrno);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), -1);
        }
        else
        {
            ulong pos = (ulong)newPositionOrNegErrno;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)(pos & 0xFFFFFFFF));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)(pos >> 32));
        }
        return buf;
    }

    public static byte[] BuildGetstatReply(int result, uint mode, long size, DateTime ctime, DateTime atime, DateTime mtime)
    {
        byte[] buf = new byte[48];
        buf[0] = MsgGetstatReply;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), result);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), mode);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 0);
        ulong uSize = size > 0 ? (ulong)size : 0UL;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), (uint)(uSize & 0xFFFFFFFF));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), (uint)(uSize >> 32));
        WritePs2Timestamp(buf.AsSpan(24, 8), ctime);
        WritePs2Timestamp(buf.AsSpan(32, 8), atime);
        WritePs2Timestamp(buf.AsSpan(40, 8), mtime);
        return buf;
    }

    public static byte[] BuildDreadReply(
        int result,
        string? name,
        uint mode,
        long size,
        DateTime ctime,
        DateTime atime,
        DateTime mtime)
    {
        if (result <= 0 || string.IsNullOrEmpty(name))
        {
            byte[] endBuf = new byte[48];
            endBuf[0] = MsgDreadReply;
            BinaryPrimitives.WriteUInt16LittleEndian(endBuf.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteInt32LittleEndian(endBuf.AsSpan(4, 4), result);
            return endBuf;
        }

        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        int nameLen = Math.Min(nameBytes.Length, 255);
        int paddedNameLen = Align4(nameLen + 1); // null-terminated, padded to 4-byte boundary
        byte[] buf = new byte[48 + paddedNameLen];

        buf[0] = MsgDreadReply;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), (ushort)nameLen);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), result);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), mode);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 0);
        ulong uSize = size > 0 ? (ulong)size : 0UL;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), (uint)(uSize & 0xFFFFFFFF));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), (uint)(uSize >> 32));
        WritePs2Timestamp(buf.AsSpan(24, 8), ctime);
        WritePs2Timestamp(buf.AsSpan(32, 8), atime);
        WritePs2Timestamp(buf.AsSpan(40, 8), mtime);

        nameBytes.AsSpan(0, nameLen).CopyTo(buf.AsSpan(48));
        return buf;
    }

    public static int MapExceptionToPs2Errno(Exception ex) => ex switch
    {
        FileNotFoundException => -ErrNoEnt,
        DirectoryNotFoundException => -ErrNoEnt,
        UnauthorizedAccessException => -ErrAcces,
        PathTooLongException => -ErrNameTooLong,
        IOException ioEx when (ioEx.HResult & 0xFFFF) is 80 or 183 => -ErrExist,
        IOException ioEx when (ioEx.HResult & 0xFFFF) is 112 or 39 => -ErrNoSpc,
        IOException ioEx when (ioEx.HResult & 0xFFFF) == 145 => -ErrNotEmpty,
        _ => -ErrIo
    };
}
