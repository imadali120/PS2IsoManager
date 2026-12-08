using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PS2IsoManager.Services;
using Xunit;

namespace PS2IsoManager.Tests;

public class UdpfsServerTests
{
    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("10.255.255.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.0.10", true)]
    [InlineData("192.168.1.254", true)]
    [InlineData("169.254.12.34", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.167.1.10", false)]
    [InlineData("203.0.113.5", false)]
    [InlineData("::1", false)]
    public void IsPrivateLanAddress_EnforcesLanOnlyPolicy(string ipStr, bool expected)
    {
        var ip = IPAddress.Parse(ipStr);
        Assert.Equal(expected, UdpfsLanSecurity.IsPrivateLanAddress(ip));
    }

    [Fact]
    public void TryResolveSafePath_AllowsSandboxedPathsAndBlocksEscapes()
    {
        string root = Path.Combine(Path.GetTempPath(), "udpfs_sandbox_test_" + Guid.NewGuid().ToString("N"));

        Assert.True(UdpfsLanSecurity.TryResolveSafePath(root, "", out string pRoot));
        Assert.Equal(Path.GetFullPath(root), pRoot);

        Assert.True(UdpfsLanSecurity.TryResolveSafePath(root, "/DVD/SLUS_202.65.Game.iso", out string pIso));
        Assert.Equal(Path.Combine(Path.GetFullPath(root), "DVD", "SLUS_202.65.Game.iso"), pIso);

        Assert.True(UdpfsLanSecurity.TryResolveSafePath(root, "\\VMC\\generic_0.bin", out string pVmc));
        Assert.Equal(Path.Combine(Path.GetFullPath(root), "VMC", "generic_0.bin"), pVmc);

        // Drive root edge case (e.g. "C:\") must not produce drive-relative "C:DVD"
        Assert.True(UdpfsLanSecurity.TryResolveSafePath(@"C:\", "DVD/test.iso", out string driveChild));
        Assert.Equal(@"C:\DVD\test.iso", driveChild);

        // Reject escapes, UNC, drive letters, NTFS ADS, NUL
        Assert.False(UdpfsLanSecurity.TryResolveSafePath(root, "../secret.txt", out _));
        Assert.False(UdpfsLanSecurity.TryResolveSafePath(root, "DVD/../../Windows/win.ini", out _));
        Assert.False(UdpfsLanSecurity.TryResolveSafePath(root, @"C:\Windows\win.ini", out _));
        Assert.False(UdpfsLanSecurity.TryResolveSafePath(root, @"\\server\share\file.iso", out _));
        Assert.False(UdpfsLanSecurity.TryResolveSafePath(root, "//server/share/file.iso", out _));
        Assert.False(UdpfsLanSecurity.TryResolveSafePath(root, "DVD/game.iso:hidden", out _));
        Assert.False(UdpfsLanSecurity.TryResolveSafePath(root, "DVD/bad\0name.iso", out _));
    }

    [Fact]
    public void AckCovers_Handles12BitWrapAroundAndAmbiguity()
    {
        Assert.True(UdpfsProtocol.AckCovers(0, 0));
        Assert.True(UdpfsProtocol.AckCovers(5, 0));
        Assert.True(UdpfsProtocol.AckCovers(0, 4095));      // wrap-around
        Assert.True(UdpfsProtocol.AckCovers(2, 4094));      // wrap-around
        Assert.False(UdpfsProtocol.AckCovers(4095, 0));     // initial unacked sentinel
        Assert.False(UdpfsProtocol.AckCovers(10, 11));      // stale ACK
        Assert.False(UdpfsProtocol.AckCovers(2048, 0));     // exact half-ring ambiguity
    }

    [Fact]
    public async Task EndToEnd_UdpfsBinaryProtocol_ReadWriteBlockIoAndIopReboot()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ps2isomanager_udpfs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            using var server = new UdpfsServerService();
            server.Start(tempRoot, port: 0); // Ephemeral port so test never collides with live 62966
            Assert.True(server.IsRunning);
            Assert.True(server.Port > 0);

            using var client = new Ps2WireTestClient(server.Port);

            // 1. DISCOVERY -> INFORM
            await client.DiscoverAsync();
            Assert.Equal("127.0.0.1", server.ConnectedClientIp);

            // 2. MKDIR + duplicate MKDIR (-EEXIST)
            Assert.Equal(0, await client.PathOpAsync(UdpfsProtocol.MsgMkdirReq, "DVD"));
            Assert.Equal(-UdpfsProtocol.ErrExist, await client.PathOpAsync(UdpfsProtocol.MsgMkdirReq, "DVD"));
            Assert.Equal(0, await client.PathOpAsync(UdpfsProtocol.MsgMkdirReq, "VMC"));

            // 3. OPEN (RDWR | CREAT | TRUNC) + multi-chunk WRITE (> 3 KiB)
            (int fileHandle, uint openMode, long openSize) = await client.OpenAsync(
                "DVD/test_stream.bin",
                isDir: false,
                flags: (ushort)(UdpfsProtocol.FioORdwr | UdpfsProtocol.FioOCreat | UdpfsProtocol.FioOTrunc));
            Assert.True(fileHandle >= 1);
            Assert.Equal(UdpfsProtocol.FileMode, openMode);
            Assert.Equal(0, openSize);

            byte[] payload = new byte[9 * 1024]; // 9 KiB -> 9 packets on READ, 7 chunks on WRITE
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)((i * 37 + 13) & 0xFF);

            int written = await client.WriteAsync(fileHandle, payload);
            Assert.Equal(payload.Length, written);

            // 4. LSEEK (SEEK_END, SEEK_SET, SEEK_CUR)
            Assert.Equal(payload.Length, await client.LseekAsync(fileHandle, 0, UdpfsProtocol.SeekEnd));
            Assert.Equal(0, await client.LseekAsync(fileHandle, 0, UdpfsProtocol.SeekSet));
            Assert.Equal(16, await client.LseekAsync(fileHandle, 16, UdpfsProtocol.SeekCur));
            Assert.Equal(0, await client.LseekAsync(fileHandle, 0, UdpfsProtocol.SeekSet));

            // 5. Multi-packet READ with simulated packet drop + Go-Back-N NACK recovery
            (int readResult, byte[] readBack) = await client.ReadAsync(fileHandle, payload.Length, dropPacketIndexOnce: 3);
            Assert.Equal(payload.Length, readResult);
            Assert.Equal(payload, readBack);

            // 6. Odd-length file READ (513 bytes) verifying exact logical byte count + 4-byte wire padding
            string oddPath = Path.Combine(tempRoot, "DVD", "odd_513.bin");
            byte[] oddData = new byte[513];
            for (int i = 0; i < oddData.Length; i++)
                oddData[i] = (byte)(0xA0 ^ (i & 0xFF));
            await File.WriteAllBytesAsync(oddPath, oddData);

            (int oddHandle, _, long oddSize) = await client.OpenAsync("DVD/odd_513.bin", isDir: false, flags: UdpfsProtocol.FioORdonly);
            Assert.Equal(513, oddSize);
            (int oddReadRes, byte[] oddReadBytes, int wireLen) = await client.ReadSinglePacketRawAsync(oddHandle, 4096);
            Assert.Equal(513, oddReadRes);
            Assert.Equal(oddData, oddReadBytes);
            Assert.Equal(0, (wireLen - 6) % 4); // 4-byte aligned payload for SMAP RX FIFO
            Assert.Equal(0, await client.CloseAsync(oddHandle));

            // 7. Simulate PS2 IOP reboot before in-game launch:
            //    Open VMC handle, send a NEW DISCOVERY (resetting seq to 0), then BWRITE & BREAD on the SAME handle!
            (int vmcHandle, _, _) = await client.OpenAsync(
                "VMC/slot0.bin",
                isDir: false,
                flags: (ushort)(UdpfsProtocol.FioORdwr | UdpfsProtocol.FioOCreat | UdpfsProtocol.FioOTrunc));
            Assert.True(vmcHandle >= 1);

            byte[] blankVmc = new byte[8 * 512]; // 8 sectors
            Assert.Equal(blankVmc.Length, await client.WriteAsync(vmcHandle, blankVmc));

            // IOP reboot -> fresh DISCOVERY resets sequences to 0, server MUST preserve open handles!
            await client.DiscoverAsync();

            byte[] sectorWriteData = new byte[4 * 512]; // 4 sectors = 2048 B at sector 2
            for (int i = 0; i < sectorWriteData.Length; i++)
                sectorWriteData[i] = (byte)((i * 17 + 5) & 0xFF);

            int bwriteBytes = await client.BwriteAsync(vmcHandle, sectorNr: 2, sectorWriteData);
            Assert.Equal(sectorWriteData.Length, bwriteBytes);

            (int breadBytes, byte[] breadData) = await client.BreadAsync(vmcHandle, sectorNr: 2, sectorCount: 4);
            Assert.Equal(sectorWriteData.Length, breadBytes);
            Assert.Equal(sectorWriteData, breadData);

            // Original ISO handle opened BEFORE reboot must also still be readable via BREAD!
            (int isoBreadBytes, byte[] isoSector0) = await client.BreadAsync(fileHandle, sectorNr: 0, sectorCount: 2);
            Assert.Equal(1024, isoBreadBytes);
            Assert.Equal(payload.AsSpan(0, 1024).ToArray(), isoSector0);

            Assert.Equal(0, await client.CloseAsync(vmcHandle));
            Assert.Equal(0, await client.CloseAsync(fileHandle));

            // 8. DOPEN + DREAD on root and DVD
            (int dirHandle, uint dirMode, _) = await client.OpenAsync("DVD", isDir: true, flags: 0);
            Assert.True(dirHandle >= 1);
            Assert.Equal(UdpfsProtocol.DirMode, dirMode);

            var listedNames = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                var (dres, dname, dmode, _) = await client.DreadAsync(dirHandle);
                if (dres == 0) break;
                Assert.Equal(1, dres);
                listedNames[dname] = dmode;
            }
            Assert.Equal(0, await client.CloseAsync(dirHandle));
            Assert.True(listedNames.ContainsKey("test_stream.bin"));
            Assert.True(listedNames.ContainsKey("odd_513.bin"));
            Assert.Equal(UdpfsProtocol.FileMode, listedNames["test_stream.bin"]);

            // 9. GETSTAT (file, dir, missing, traversal blocked)
            var (stFileRes, stFileMode, stFileSize) = await client.GetstatAsync("DVD/odd_513.bin");
            Assert.Equal(0, stFileRes);
            Assert.Equal(UdpfsProtocol.FileMode, stFileMode);
            Assert.Equal(513, stFileSize);

            var (stDirRes, stDirMode, _) = await client.GetstatAsync("DVD");
            Assert.Equal(0, stDirRes);
            Assert.Equal(UdpfsProtocol.DirMode, stDirMode);

            var (stMissingRes, _, _) = await client.GetstatAsync("DVD/does_not_exist.iso");
            Assert.Equal(-UdpfsProtocol.ErrNoEnt, stMissingRes);

            var (stEscapeRes, _, _) = await client.GetstatAsync("../../Windows/win.ini");
            Assert.Equal(-UdpfsProtocol.ErrAcces, stEscapeRes);

            // 10. REMOVE & RMDIR
            Assert.Equal(-UdpfsProtocol.ErrNotEmpty, await client.PathOpAsync(UdpfsProtocol.MsgRmdirReq, "DVD"));
            Assert.Equal(0, await client.PathOpAsync(UdpfsProtocol.MsgRemoveReq, "DVD/odd_513.bin"));
            Assert.Equal(0, await client.PathOpAsync(UdpfsProtocol.MsgRemoveReq, "DVD/test_stream.bin"));
            Assert.Equal(0, await client.PathOpAsync(UdpfsProtocol.MsgRmdirReq, "DVD"));
            Assert.False(Directory.Exists(Path.Combine(tempRoot, "DVD")));

            server.Stop();
            Assert.False(server.IsRunning);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void TelemetryTracker_ComputesReadWriteRatesPeaksHistoryAndReset()
    {
        // Use a deterministic 1000 ticks/sec virtual clock
        var tracker = new UdpfsTelemetryTracker(tickFrequency: 1000.0);
        DateTime startUtc = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

        var s0 = new UdpfsRawTelemetrySnapshot(true, "192.168.1.50", 62966, "192.168.1.10", 1, "DVD/TEST.iso", 0, 0, 0, 0, startUtc, null);
        UdpfsTelemetrySample first = tracker.Sample(s0, timestampTicks: 1000);
        Assert.Equal(0.0, first.ReadBytesPerSec);
        Assert.Equal(0.0, first.WriteBytesPerSec);
        Assert.Equal(UdpfsTelemetryTracker.HistoryCapacity, first.ReadHistory.Length);
        Assert.Equal(UdpfsTelemetryTracker.HistoryCapacity, first.WriteHistory.Length);

        // 0.25s later: 1 MiB read (4 MiB/s), 64 KiB write (256 KiB/s), 8 read ops, 2 write ops
        var s1 = s0 with { BytesRead = 1024 * 1024, BytesWritten = 64 * 1024, ReadOps = 8, WriteOps = 2, LastActivityUtc = startUtc.AddMilliseconds(250) };
        UdpfsTelemetrySample m1 = tracker.Sample(s1, timestampTicks: 1250);
        Assert.InRange(m1.ReadBytesPerSec, 4_000_000, 4_300_000);
        Assert.InRange(m1.WriteBytesPerSec, 250_000, 270_000);
        Assert.InRange(m1.PeakReadBytesPerSec, 4_000_000, 4_300_000);
        Assert.InRange(m1.PeakWriteBytesPerSec, 250_000, 270_000);
        Assert.InRange(m1.ReadOpsPerSec, 31.5, 32.5);
        Assert.InRange(m1.WriteOpsPerSec, 7.5, 8.5);
        Assert.Equal(1024 * 1024, m1.SessionBytesRead);
        Assert.Equal(64 * 1024, m1.SessionBytesWritten);
        Assert.True(m1.ChartMaxBytesPerSec >= 4.0 * 1024.0 * 1024.0);
        Assert.Equal(m1.ReadBytesPerSec, m1.ReadHistory[^1]);
        Assert.Equal(m1.WriteBytesPerSec, m1.WriteHistory[^1]);

        // Idle ticks decay cleanly to 0 while preserving peak & totals
        UdpfsTelemetrySample idle = m1;
        for (int i = 1; i <= 12; i++)
            idle = tracker.Sample(s1, timestampTicks: 1250 + i * 250);
        Assert.Equal(0.0, idle.ReadBytesPerSec);
        Assert.Equal(0.0, idle.WriteBytesPerSec);
        Assert.True(idle.PeakReadBytesPerSec >= 4_000_000);
        Assert.Equal(1024 * 1024, idle.SessionBytesRead);

        // Reset zeroes session totals, peaks, and history without losing server byte baseline
        tracker.Reset(s1.BytesRead, s1.BytesWritten, s1.ReadOps, s1.WriteOps, timestampTicks: 5000);
        UdpfsTelemetrySample afterReset = tracker.Sample(s1, timestampTicks: 5250);
        Assert.Equal(0.0, afterReset.PeakReadBytesPerSec);
        Assert.Equal(0.0, afterReset.PeakWriteBytesPerSec);
        Assert.Equal(0, afterReset.SessionBytesRead);
        Assert.Equal(0, afterReset.SessionBytesWritten);
        Assert.All(afterReset.ReadHistory, v => Assert.Equal(0.0, v));
    }

    [Fact]
    public void TelemetryTracker_FormatsRatesAndByteCountsCleanly()
    {
        Assert.Equal("0 KB/s", UdpfsTelemetryTracker.FormatRate(0));
        Assert.Equal("512 B/s", UdpfsTelemetryTracker.FormatRate(512));
        Assert.Equal("64.0 KB/s", UdpfsTelemetryTracker.FormatRate(64 * 1024));
        Assert.Equal("512 KB/s", UdpfsTelemetryTracker.FormatRate(512 * 1024));
        Assert.Equal("4.50 MB/s", UdpfsTelemetryTracker.FormatRate(4.5 * 1024 * 1024));

        Assert.Equal("0 B", UdpfsTelemetryTracker.FormatBytes(0));
        Assert.Equal("512 B", UdpfsTelemetryTracker.FormatBytes(512));
        Assert.Equal("2.0 KB", UdpfsTelemetryTracker.FormatBytes(2048));
        Assert.Equal("1.50 MB", UdpfsTelemetryTracker.FormatBytes(1536 * 1024));
        Assert.Equal("2.00 GB", UdpfsTelemetryTracker.FormatBytes(2L * 1024 * 1024 * 1024));
    }

    [Fact]
    public async Task UdpfsServerService_TelemetrySnapshot_TracksLiveReadWriteOpsAndActiveFile()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "udpfs_telemetry_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "DVD"));
        string filePath = Path.Combine(tempRoot, "DVD", "SLUS_202.65.TelemetryTest.iso");
        byte[] payload = new byte[16384];
        new Random(77).NextBytes(payload);
        File.WriteAllBytes(filePath, payload);

        try
        {
            using var server = new UdpfsServerService();
            server.Start(tempRoot, port: 0);

            using var client = new Ps2WireTestClient(server.Port);
            await client.DiscoverAsync();

            var (rdHandle, _, _) = await client.OpenAsync("DVD/SLUS_202.65.TelemetryTest.iso", isDir: false, flags: UdpfsProtocol.FioORdonly);
            Assert.True(rdHandle > 0);
            var (readRes, readData) = await client.ReadAsync(rdHandle, 8192);
            Assert.Equal(8192, readRes);
            Assert.Equal(8192, readData.Length);

            UdpfsRawTelemetrySnapshot snapAfterRead = server.GetTelemetrySnapshot();
            Assert.True(snapAfterRead.IsRunning);
            Assert.Equal("127.0.0.1", snapAfterRead.ConnectedClientIp);
            Assert.Equal(8192, snapAfterRead.BytesRead);
            Assert.Equal(1, snapAfterRead.ReadOps);
            Assert.Equal("DVD/SLUS_202.65.TelemetryTest.iso", snapAfterRead.ActiveFilePath);
            Assert.NotNull(snapAfterRead.StartedAtUtc);
            Assert.NotNull(snapAfterRead.LastActivityUtc);
            await client.CloseAsync(rdHandle);

            var (wrHandle, _, _) = await client.OpenAsync("VMC/test_card.bin", isDir: false,
                flags: (ushort)(UdpfsProtocol.FioOWronly | UdpfsProtocol.FioOCreat | UdpfsProtocol.FioOTrunc));
            Assert.True(wrHandle > 0);
            byte[] writeBuf = new byte[2048];
            new Random(99).NextBytes(writeBuf);
            Assert.Equal(2048, await client.WriteAsync(wrHandle, writeBuf));
            await client.CloseAsync(wrHandle);

            UdpfsRawTelemetrySnapshot snapAfterWrite = server.GetTelemetrySnapshot();
            Assert.Equal(2048, snapAfterWrite.BytesWritten);
            Assert.Equal(1, snapAfterWrite.WriteOps);
            Assert.Equal("VMC/test_card.bin", snapAfterWrite.ActiveFilePath);

            server.Stop();
            Assert.False(server.GetTelemetrySnapshot().IsRunning);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UdpfsServer_HighThroughput64KiB_NackAndFastTailTimeoutRecovery_ReportsHealthMetrics()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ps2isomanager_perf_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "DVD"));

        try
        {
            // 256 KiB synthetic ISO stream (4 x 64 KiB BREAD chunks, 47 x 1408 B packets each)
            byte[] isoData = new byte[256 * 1024];
            new Random(1337).NextBytes(isoData);
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "DVD", "SLUS_209.46.PerfTest.iso"), isoData);

            using var server = new UdpfsServerService();
            server.Start(tempRoot, port: 0);
            using var client = new Ps2WireTestClient(server.Port);
            await client.DiscoverAsync();

            var (handle, _, size) = await client.OpenAsync("DVD/SLUS_209.46.PerfTest.iso", isDir: false, flags: UdpfsProtocol.FioORdonly);
            Assert.Equal(isoData.Length, size);

            // 1. Clean 64 KiB BREAD (128 sectors of 512 B) -> 0 retransmits, 0 NACKs, 0 timeouts
            var (len0, chunk0) = await client.BreadAsync(handle, sectorNr: 0, sectorCount: 128);
            Assert.Equal(65536, len0);
            Assert.Equal(isoData.AsSpan(0, 65536).ToArray(), chunk0);

            var cleanSnap = server.GetTelemetrySnapshot();
            Assert.Equal(0, cleanSnap.Retransmits);
            Assert.Equal(0, cleanSnap.NacksReceived);
            Assert.Equal(0, cleanSnap.Timeouts);

            // 2. Mid-transfer packet drop (packet #12) -> immediate NACK Go-Back-N recovery + counters updated
            var (len1, chunk1) = await client.BreadAsync(handle, sectorNr: 128, sectorCount: 128, dropPacketIndexOnce: 12);
            Assert.Equal(65536, len1);
            Assert.Equal(isoData.AsSpan(65536, 65536).ToArray(), chunk1);

            var afterNackSnap = server.GetTelemetrySnapshot();
            Assert.True(afterNackSnap.NacksReceived >= 1);
            Assert.True(afterNackSnap.Retransmits >= 1);
            Assert.Equal(0, afterNackSnap.Timeouts);

            // 3. Dropped final FIN packet -> fast LAN backoff (~35 ms, must recover well under old 250 ms freeze!)
            var sw = Stopwatch.StartNew();
            var (len2, chunk2) = await client.BreadAsync(handle, sectorNr: 256, sectorCount: 128, dropFinOnce: true);
            sw.Stop();
            Assert.Equal(65536, len2);
            Assert.Equal(isoData.AsSpan(131072, 65536).ToArray(), chunk2);
            Assert.True(sw.ElapsedMilliseconds < 220, $"Fast tail recovery took {sw.ElapsedMilliseconds} ms (expected < 220 ms vs old 250 ms stall)");

            var afterTimeoutSnap = server.GetTelemetrySnapshot();
            Assert.True(afterTimeoutSnap.Timeouts >= 1);
            Assert.True(afterTimeoutSnap.Retransmits > afterNackSnap.Retransmits);

            // 4. Sustained streaming: 64 x 64 KiB = 4 MiB over loopback (zero corruption)
            for (int iter = 0; iter < 64; iter++)
            {
                int slot = iter & 3;
                var (bLen, bData) = await client.BreadAsync(handle, sectorNr: (ulong)(slot * 128), sectorCount: 128);
                Assert.Equal(65536, bLen);
                Assert.Equal(isoData[slot * 65536], bData[0]);
                Assert.Equal(isoData[slot * 65536 + 65535], bData[65535]);
            }

            await client.CloseAsync(handle);
            server.Stop();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void UdpfsServer_OptsOutOfWindowsBackgroundPowerThrottling_AndRestoresPriorityOnStop()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempRoot = Path.Combine(Path.GetTempPath(), "ps2isomanager_bg_guard_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            ProcessPriorityClass before = Process.GetCurrentProcess().PriorityClass;

            using var server = new UdpfsServerService();
            server.Start(tempRoot, port: 0);

            Assert.True(server.IsBackgroundThrottlingOptOutActive);
            ProcessPriorityClass whileRunning = Process.GetCurrentProcess().PriorityClass;
            Assert.True(
                whileRunning is ProcessPriorityClass.High or ProcessPriorityClass.AboveNormal,
                $"Expected elevated priority while serving, got {whileRunning}");

            server.Stop();

            Assert.False(server.IsBackgroundThrottlingOptOutActive);
            Assert.Equal(before, Process.GetCurrentProcess().PriorityClass);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void UdpfsReadAheadCache_ServesInterleavedMultiStreamReads_WithExactByteParityAndHighHitRate()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ps2isomanager_cache_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string isoPath = Path.Combine(tempRoot, "gow_sim.iso");

        try
        {
            // 3 MiB + 1536 B synthetic ISO to exercise 512 KiB block crossings + unaligned EOF tail
            int totalBytes = (3 * 1024 * 1024) + 1536;
            byte[] payload = new byte[totalBytes];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)((i * 73 + (i >> 9) * 19 + 7) & 0xFF);
            File.WriteAllBytes(isoPath, payload);

            using var cache = new UdpfsReadAheadCache(maxSlots: 16);
            cache.RegisterReadOnlyHandle(1, isoPath, payload.Length);

            byte[] readBuf = new byte[16 * 1024];

            // Interleave Stream A (starting near 0) and Stream B (starting at 1.5 MiB) across 512 KiB boundaries
            int streamA = 0;
            int streamB = 1536 * 1024 - (8 * 1024); // Starts 8 KiB before a 512 KiB boundary
            for (int step = 0; step < 64; step++)
            {
                int offA = streamA + step * (16 * 1024);
                int gotA = cache.Read(1, offA, readBuf);
                Assert.Equal(readBuf.Length, gotA);
                Assert.True(payload.AsSpan(offA, gotA).SequenceEqual(readBuf.AsSpan(0, gotA)),
                    $"Stream A mismatch at offset {offA}");

                if ((step & 1) == 0)
                {
                    int offB = streamB + (step / 2) * (16 * 1024);
                    int gotB = cache.Read(1, offB, readBuf);
                    Assert.Equal(readBuf.Length, gotB);
                    Assert.True(payload.AsSpan(offB, gotB).SequenceEqual(readBuf.AsSpan(0, gotB)),
                        $"Stream B mismatch at offset {offB}");
                }
            }

            // Cross-EOF tail clamp check
            int tailOffset = totalBytes - 2048;
            int gotTail = cache.Read(1, tailOffset, readBuf);
            Assert.Equal(2048, gotTail);
            Assert.True(payload.AsSpan(tailOffset, gotTail).SequenceEqual(readBuf.AsSpan(0, gotTail)));

            // Past-EOF check
            Assert.Equal(0, cache.Read(1, totalBytes + 512, readBuf));

            // Multi-stream sequential reads must achieve overwhelmingly high RAM cache hit rate (>85%)
            long hits = cache.CacheHits;
            long misses = cache.CacheMisses;
            Assert.True(hits > 0 && (hits * 100.0 / (hits + misses)) >= 85.0,
                $"Expected >=85% cache hit rate, got {hits} hits / {misses} misses");

            cache.UnregisterHandle(1);
            Assert.Equal(-1, cache.Read(1, 0, readBuf));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UdpfsServer_BreadUsesReadAheadCacheForReadOnlyIso_AndInvalidatesOnClose()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ps2isomanager_iso_cache_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "DVD"));
        string isoPath = Path.Combine(tempRoot, "DVD", "SCES_531.33.God of War.iso");

        try
        {
            // 2 MiB synthetic ISO (4096 x 512 B sectors)
            byte[] iso = new byte[2 * 1024 * 1024];
            for (int i = 0; i < iso.Length; i++)
                iso[i] = (byte)((i * 29 + (i >> 11) * 13 + 5) & 0xFF);
            File.WriteAllBytes(isoPath, iso);

            using var server = new UdpfsServerService();
            server.Start(tempRoot, port: 0);

            using var client = new Ps2WireTestClient(server.Port);
            await client.DiscoverAsync();

            var (handle, _, size) = await client.OpenAsync("DVD/SCES_531.33.God of War.iso", isDir: false, flags: UdpfsProtocol.FioORdonly);
            Assert.True(handle > 0);
            Assert.Equal(iso.Length, size);

            // Issue 24 x 16 KiB (32-sector) interleaved reads across two regions + crossing 512 KiB block edge
            for (int i = 0; i < 16; i++)
            {
                ulong secA = (ulong)(992 + i * 32); // Starts near 496 KiB, crosses 512 KiB boundary
                var (resA, dataA) = await client.BreadAsync(handle, secA, 32);
                Assert.Equal(16 * 1024, resA);
                Assert.True(iso.AsSpan((int)(secA * 512), resA).SequenceEqual(dataA));

                if ((i & 1) == 0)
                {
                    ulong secB = (ulong)(2048 + (i / 2) * 32); // Region B at 1 MiB
                    var (resB, dataB) = await client.BreadAsync(handle, secB, 32);
                    Assert.Equal(16 * 1024, resB);
                    Assert.True(iso.AsSpan((int)(secB * 512), resB).SequenceEqual(dataB));
                }
            }

            var snap = server.GetTelemetrySnapshot();
            Assert.True(snap.CacheHits > 15, $"Expected strong RAM cache hits, got hits={snap.CacheHits} misses={snap.CacheMisses}");
            Assert.Equal(0, snap.Retransmits);

            Assert.Equal(0, await client.CloseAsync(handle));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UdpfsServer_WritableVmcBypassesReadAheadCache_PreservingWriteReadCoherency()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ps2isomanager_vmc_nocache_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "VMC"));
        string vmcPath = Path.Combine(tempRoot, "VMC", "slot0.bin");

        try
        {
            byte[] initial = new byte[64 * 1024];
            Array.Fill(initial, (byte)0xAA);
            File.WriteAllBytes(vmcPath, initial);

            using var server = new UdpfsServerService();
            server.Start(tempRoot, port: 0);

            using var client = new Ps2WireTestClient(server.Port);
            await client.DiscoverAsync();

            var (handle, _, _) = await client.OpenAsync("VMC/slot0.bin", isDir: false, flags: UdpfsProtocol.FioORdwr);
            Assert.True(handle > 0);

            var (res1, data1) = await client.BreadAsync(handle, 4, 8);
            Assert.Equal(4096, res1);
            Assert.All(data1, b => Assert.Equal((byte)0xAA, b));

            // Overwrite sectors 4..11 via BWRITE and immediately BREAD back
            byte[] updated = new byte[4096];
            for (int i = 0; i < updated.Length; i++)
                updated[i] = (byte)(0x55 ^ (i & 0xFF));
            Assert.Equal(4096, await client.BwriteAsync(handle, 4, updated));

            var (res2, data2) = await client.BreadAsync(handle, 4, 8);
            Assert.Equal(4096, res2);
            Assert.Equal(updated, data2);

            // Writable handles must never pollute read-ahead cache counters
            Assert.Equal(0, server.CacheHits);
            Assert.Equal(0, server.CacheMisses);

            Assert.Equal(0, await client.CloseAsync(handle));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    /// <summary>
    /// Minimal wire-exact PS2 UDPRDMA + UDPFS client used strictly by tests to validate the server.
    /// </summary>
    private sealed class Ps2WireTestClient : IDisposable
    {
        private readonly UdpClient _udp;
        private readonly IPEndPoint _serverEp;
        private ushort _txSeq;
        private ushort _rxExpected;

        public Ps2WireTestClient(int serverPort)
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            _serverEp = new IPEndPoint(IPAddress.Loopback, serverPort);
        }

        public void Dispose() => _udp.Dispose();

        private async Task<byte[]> RecvAsync(int timeoutMs = 3000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            var res = await _udp.ReceiveAsync(cts.Token);
            return res.Buffer;
        }

        public async Task DiscoverAsync()
        {
            _txSeq = 0;
            _rxExpected = 0;
            byte[] disc = UdpfsProtocol.BuildDiscoveryPacket();
            await _udp.SendAsync(disc, _serverEp);

            byte[] reply = await RecvAsync();
            Assert.True(UdpfsProtocol.TryParseBaseHeader(reply, out var hdr));
            Assert.Equal(UdpfsProtocol.PtInform, hdr.PacketType);
            Assert.Equal(UdpfsProtocol.ServiceId, UdpfsProtocol.ParseDiscoveryServiceId(reply));
        }

        private async Task SendRequestPacketAsync(ReadOnlyMemory<byte> appHdr, ReadOnlyMemory<byte> data)
        {
            ushort seq = _txSeq;
            _txSeq = (ushort)((_txSeq + 1) & 0x0FFF);
            ushort ack = (ushort)((_rxExpected - 1) & 0x0FFF);

            // Mirror PS2 udprdma_send/_send_data_ll (4-byte padded data_byte_count)
            int paddedLen = UdpfsProtocol.Align4(data.Length);
            byte[] paddedData = new byte[paddedLen];
            data.Span.CopyTo(paddedData);

            byte[] pkt = UdpfsProtocol.BuildDataPacket(
                seq,
                ack,
                (byte)(UdpfsProtocol.FlagAck | UdpfsProtocol.FlagFin),
                appHdr.Span,
                paddedData);
            await _udp.SendAsync(pkt, _serverEp);
        }

        private async Task SendAckOrNackAsync(bool isAck)
        {
            ushort ackVal = isAck ? (ushort)((_rxExpected - 1) & 0x0FFF) : _rxExpected;
            byte[] pkt = UdpfsProtocol.BuildAckPacket(_txSeq, ackVal, isAck);
            await _udp.SendAsync(pkt, _serverEp);
        }

        private async Task<byte[]> RequestSingleReplyAsync(byte[] reqPayload)
        {
            await SendRequestPacketAsync(ReadOnlyMemory<byte>.Empty, reqPayload);

            while (true)
            {
                byte[] pkt = await RecvAsync();
                Assert.True(UdpfsProtocol.TryParseBaseHeader(pkt, out var hdr));
                Assert.Equal(UdpfsProtocol.PtData, hdr.PacketType);
                var dh = UdpfsProtocol.ParseDataHeader(pkt);

                if (dh.TotalPayloadBytes == 0)
                    continue; // Standalone ACK

                Assert.Equal(_rxExpected, hdr.SeqNr);
                _rxExpected = (ushort)((_rxExpected + 1) & 0x0FFF);
                await SendAckOrNackAsync(isAck: true);
                return pkt.AsSpan(6 + dh.HdrByteCount, dh.DataByteCount).ToArray();
            }
        }

        public async Task<(int Handle, uint Mode, long Size)> OpenAsync(string path, bool isDir, ushort flags)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            int paddedPath = UdpfsProtocol.Align4(pathBytes.Length + 1);
            byte[] req = new byte[8 + paddedPath];
            req[0] = UdpfsProtocol.MsgOpenReq;
            req[1] = isDir ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(2, 2), flags);
            pathBytes.CopyTo(req.AsSpan(8));

            byte[] rep = await RequestSingleReplyAsync(req);
            Assert.Equal(UdpfsProtocol.MsgOpenReply, rep[0]);
            int handle = BinaryPrimitives.ReadInt32LittleEndian(rep.AsSpan(4, 4));
            uint mode = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(8, 4));
            uint lo = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(12, 4));
            uint hi = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(16, 4));
            return (handle, mode, (long)(((ulong)hi << 32) | lo));
        }

        public async Task<int> CloseAsync(int handle)
        {
            byte[] req = new byte[8];
            req[0] = UdpfsProtocol.MsgCloseReq;
            BinaryPrimitives.WriteInt32LittleEndian(req.AsSpan(4, 4), handle);
            byte[] rep = await RequestSingleReplyAsync(req);
            Assert.Equal(UdpfsProtocol.MsgCloseReply, rep[0]);
            return BinaryPrimitives.ReadInt32LittleEndian(rep.AsSpan(4, 4));
        }

        public async Task<long> LseekAsync(int handle, long offset, byte whence)
        {
            byte[] req = new byte[16];
            req[0] = UdpfsProtocol.MsgLseekReq;
            req[1] = whence;
            BinaryPrimitives.WriteInt32LittleEndian(req.AsSpan(4, 4), handle);
            BinaryPrimitives.WriteInt32LittleEndian(req.AsSpan(8, 4), (int)(offset & 0xFFFFFFFF));
            BinaryPrimitives.WriteInt32LittleEndian(req.AsSpan(12, 4), (int)(offset >> 32));
            byte[] rep = await RequestSingleReplyAsync(req);
            Assert.Equal(UdpfsProtocol.MsgLseekReply, rep[0]);
            int lo = BinaryPrimitives.ReadInt32LittleEndian(rep.AsSpan(4, 4));
            int hi = BinaryPrimitives.ReadInt32LittleEndian(rep.AsSpan(8, 4));
            if (lo < 0 && hi == -1) return lo;
            return (long)(((ulong)(uint)hi << 32) | (uint)lo);
        }

        public async Task<int> PathOpAsync(byte opType, string path)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            int paddedPath = UdpfsProtocol.Align4(pathBytes.Length + 1);
            byte[] req = new byte[4 + paddedPath];
            req[0] = opType;
            pathBytes.CopyTo(req.AsSpan(4));
            byte[] rep = await RequestSingleReplyAsync(req);
            Assert.Equal(UdpfsProtocol.MsgResultReply, rep[0]);
            return BinaryPrimitives.ReadInt32LittleEndian(rep.AsSpan(4, 4));
        }

        public async Task<(int Result, uint Mode, long Size)> GetstatAsync(string path)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            int paddedPath = UdpfsProtocol.Align4(pathBytes.Length + 1);
            byte[] req = new byte[4 + paddedPath];
            req[0] = UdpfsProtocol.MsgGetstatReq;
            pathBytes.CopyTo(req.AsSpan(4));
            byte[] rep = await RequestSingleReplyAsync(req);
            Assert.Equal(UdpfsProtocol.MsgGetstatReply, rep[0]);
            int result = BinaryPrimitives.ReadInt32LittleEndian(rep.AsSpan(4, 4));
            uint mode = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(8, 4));
            uint lo = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(16, 4));
            uint hi = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(20, 4));
            return (result, mode, (long)(((ulong)hi << 32) | lo));
        }

        public async Task<(int Result, string Name, uint Mode, long Size)> DreadAsync(int handle)
        {
            byte[] req = new byte[8];
            req[0] = UdpfsProtocol.MsgDreadReq;
            BinaryPrimitives.WriteInt32LittleEndian(req.AsSpan(4, 4), handle);
            byte[] rep = await RequestSingleReplyAsync(req);
            Assert.Equal(UdpfsProtocol.MsgDreadReply, rep[0]);
            ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(rep.AsSpan(2, 2));
            int result = BinaryPrimitives.ReadInt32LittleEndian(rep.AsSpan(4, 4));
            uint mode = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(8, 4));
            uint lo = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(16, 4));
            uint hi = BinaryPrimitives.ReadUInt32LittleEndian(rep.AsSpan(20, 4));
            string name = (result > 0 && nameLen > 0) ? Encoding.UTF8.GetString(rep, 48, nameLen) : string.Empty;
            return (result, name, mode, (long)(((ulong)hi << 32) | lo));
        }

        public async Task<int> WriteAsync(int handle, byte[] data)
        {
            byte[] reqHdr = new byte[12];
            reqHdr[0] = UdpfsProtocol.MsgWriteReq;
            BinaryPrimitives.WriteInt32LittleEndian(reqHdr.AsSpan(4, 4), handle);
            BinaryPrimitives.WriteUInt32LittleEndian(reqHdr.AsSpan(8, 4), (uint)data.Length);
            return await WriteCombinedAsync(reqHdr, data);
        }

        public async Task<int> BwriteAsync(int handle, ulong sectorNr, byte[] data)
        {
            byte[] reqHdr = new byte[16];
            reqHdr[0] = UdpfsProtocol.MsgBwriteReq;
            BinaryPrimitives.WriteUInt16LittleEndian(reqHdr.AsSpan(2, 2), (ushort)(data.Length / UdpfsProtocol.SectorSize));
            BinaryPrimitives.WriteInt32LittleEndian(reqHdr.AsSpan(4, 4), handle);
            BinaryPrimitives.WriteUInt32LittleEndian(reqHdr.AsSpan(8, 4), (uint)(sectorNr & 0xFFFFFFFF));
            BinaryPrimitives.WriteUInt32LittleEndian(reqHdr.AsSpan(12, 4), (uint)(sectorNr >> 32));
            return await WriteCombinedAsync(reqHdr, data);
        }

        private async Task<int> WriteCombinedAsync(byte[] reqHdr, byte[] data)
        {
            const int maxChunk = 1400 - 8; // Matches udpfs_core.c UDPFS_MAX_PAYLOAD - sizeof(write_data)
            ushort totalChunks = (ushort)((data.Length + maxChunk - 1) / maxChunk);
            int firstSize = Math.Min(data.Length, maxChunk);

            byte[] combinedHdr = new byte[reqHdr.Length + 8];
            reqHdr.CopyTo(combinedHdr, 0);
            combinedHdr[reqHdr.Length] = UdpfsProtocol.MsgWriteData;
            BinaryPrimitives.WriteUInt16LittleEndian(combinedHdr.AsSpan(reqHdr.Length + 2, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(combinedHdr.AsSpan(reqHdr.Length + 4, 2), (ushort)firstSize);
            BinaryPrimitives.WriteUInt16LittleEndian(combinedHdr.AsSpan(reqHdr.Length + 6, 2), totalChunks);

            await SendRequestPacketAsync(combinedHdr, data.AsMemory(0, firstSize));
            await WaitForAckCoveringAsync((ushort)((_txSeq - 1) & 0x0FFF));

            int sent = firstSize;
            for (ushort chunkNr = 1; sent < data.Length; chunkNr++)
            {
                int chunkSize = Math.Min(data.Length - sent, maxChunk);
                byte[] chunkHdr = new byte[8];
                chunkHdr[0] = UdpfsProtocol.MsgWriteData;
                BinaryPrimitives.WriteUInt16LittleEndian(chunkHdr.AsSpan(2, 2), chunkNr);
                BinaryPrimitives.WriteUInt16LittleEndian(chunkHdr.AsSpan(4, 2), (ushort)chunkSize);
                BinaryPrimitives.WriteUInt16LittleEndian(chunkHdr.AsSpan(6, 2), totalChunks);

                await SendRequestPacketAsync(chunkHdr, data.AsMemory(sent, chunkSize));
                await WaitForAckCoveringAsync((ushort)((_txSeq - 1) & 0x0FFF));
                sent += chunkSize;
            }

            // Receive WRITE_DONE
            while (true)
            {
                byte[] pkt = await RecvAsync();
                Assert.True(UdpfsProtocol.TryParseBaseHeader(pkt, out var hdr));
                var dh = UdpfsProtocol.ParseDataHeader(pkt);
                if (dh.TotalPayloadBytes == 0) continue;

                Assert.Equal(_rxExpected, hdr.SeqNr);
                _rxExpected = (ushort)((_rxExpected + 1) & 0x0FFF);
                await SendAckOrNackAsync(isAck: true);
                byte[] rep = pkt.AsSpan(6 + dh.HdrByteCount, dh.DataByteCount).ToArray();
                Assert.Equal(UdpfsProtocol.MsgWriteDone, rep[0]);
                return BinaryPrimitives.ReadInt32LittleEndian(rep.AsSpan(4, 4));
            }
        }

        private async Task WaitForAckCoveringAsync(ushort sentSeq)
        {
            while (true)
            {
                byte[] pkt = await RecvAsync();
                Assert.True(UdpfsProtocol.TryParseBaseHeader(pkt, out var hdr));
                Assert.Equal(UdpfsProtocol.PtData, hdr.PacketType);
                var dh = UdpfsProtocol.ParseDataHeader(pkt);
                if (dh.IsAck && UdpfsProtocol.AckCovers(dh.SeqNrAck, sentSeq))
                    return;
            }
        }

        public async Task<(int Result, byte[] Data)> ReadAsync(int handle, int size, int dropPacketIndexOnce = -1)
        {
            byte[] req = new byte[12];
            req[0] = UdpfsProtocol.MsgReadReq;
            BinaryPrimitives.WriteInt32LittleEndian(req.AsSpan(4, 4), handle);
            BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(8, 4), (uint)size);
            return await RecvResultTransferAsync(req, dropPacketIndexOnce);
        }

        public async Task<(int Result, byte[] Data, int WireLen)> ReadSinglePacketRawAsync(int handle, int size)
        {
            byte[] req = new byte[12];
            req[0] = UdpfsProtocol.MsgReadReq;
            BinaryPrimitives.WriteInt32LittleEndian(req.AsSpan(4, 4), handle);
            BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(8, 4), (uint)size);
            await SendRequestPacketAsync(ReadOnlyMemory<byte>.Empty, req);

            while (true)
            {
                byte[] pkt = await RecvAsync();
                Assert.True(UdpfsProtocol.TryParseBaseHeader(pkt, out var hdr));
                var dh = UdpfsProtocol.ParseDataHeader(pkt);
                if (dh.TotalPayloadBytes == 0) continue;

                Assert.Equal(_rxExpected, hdr.SeqNr);
                _rxExpected = (ushort)((_rxExpected + 1) & 0x0FFF);
                await SendAckOrNackAsync(isAck: true);

                Assert.Equal(2, dh.HdrWordCount);
                Assert.Equal(UdpfsProtocol.MsgResultReply, pkt[6]);
                int result = BinaryPrimitives.ReadInt32LittleEndian(pkt.AsSpan(10, 4));
                byte[] data = pkt.AsSpan(6 + dh.HdrByteCount, dh.DataByteCount).ToArray();
                return (result, data, pkt.Length);
            }
        }

        public async Task<(int Result, byte[] Data)> BreadAsync(
            int handle,
            ulong sectorNr,
            ushort sectorCount,
            int dropPacketIndexOnce = -1,
            bool dropFinOnce = false)
        {
            byte[] req = new byte[16];
            req[0] = UdpfsProtocol.MsgBreadReq;
            BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(2, 2), sectorCount);
            BinaryPrimitives.WriteInt32LittleEndian(req.AsSpan(4, 4), handle);
            BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(8, 4), (uint)(sectorNr & 0xFFFFFFFF));
            BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(12, 4), (uint)(sectorNr >> 32));
            return await RecvResultTransferAsync(req, dropPacketIndexOnce, dropFinOnce);
        }

        private async Task<(int Result, byte[] Data)> RecvResultTransferAsync(
            byte[] req,
            int dropPacketIndexOnce,
            bool dropFinOnce = false)
        {
            await SendRequestPacketAsync(ReadOnlyMemory<byte>.Empty, req);

            using var ms = new MemoryStream();
            int result = int.MinValue;
            int acceptedPackets = 0;
            int windowCount = 0;
            bool droppedOnce = false;
            bool droppedFinOnce = false;
            bool nackSent = false;

            while (true)
            {
                byte[] pkt = await RecvAsync();
                Assert.True(UdpfsProtocol.TryParseBaseHeader(pkt, out var hdr));
                Assert.Equal(UdpfsProtocol.PtData, hdr.PacketType);
                var dh = UdpfsProtocol.ParseDataHeader(pkt);
                if (dh.TotalPayloadBytes == 0) continue;

                if (hdr.SeqNr == _rxExpected)
                {
                    if (!droppedOnce && dropPacketIndexOnce >= 0 && acceptedPackets == dropPacketIndexOnce)
                    {
                        droppedOnce = true;
                        continue; // Simulate packet loss! Next packet will trigger NACK
                    }

                    if (!droppedFinOnce && dropFinOnce && dh.IsFin)
                    {
                        droppedFinOnce = true;
                        continue; // Simulate lost tail/FIN packet -> server must recover via fast timeout
                    }

                    if (dh.HdrWordCount > 0 && result == int.MinValue)
                    {
                        Assert.Equal(2, dh.HdrWordCount);
                        Assert.Equal(UdpfsProtocol.MsgResultReply, pkt[6]);
                        result = BinaryPrimitives.ReadInt32LittleEndian(pkt.AsSpan(10, 4));
                    }

                    if (dh.DataByteCount > 0)
                        ms.Write(pkt, 6 + dh.HdrByteCount, dh.DataByteCount);

                    _rxExpected = (ushort)((_rxExpected + 1) & 0x0FFF);
                    acceptedPackets++;
                    nackSent = false;

                    if (dh.IsFin)
                    {
                        await SendAckOrNackAsync(isAck: true);
                        return (result, ms.ToArray());
                    }

                    if (++windowCount >= 4) // UDPRDMA_RX_ACK_WINDOW = 4
                    {
                        windowCount = 0;
                        await SendAckOrNackAsync(isAck: true);
                    }
                }
                else if (((_rxExpected - hdr.SeqNr) & 0x0FFF) < 2048)
                {
                    await SendAckOrNackAsync(isAck: true);
                }
                else if (!nackSent)
                {
                    nackSent = true;
                    await SendAckOrNackAsync(isAck: false); // Send NACK requesting _rxExpected
                }
            }
        }
    }
}
