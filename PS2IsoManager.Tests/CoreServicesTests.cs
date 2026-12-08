using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using PS2IsoManager.Models;
using PS2IsoManager.Services;
using Xunit;

namespace PS2IsoManager.Tests;

public sealed class CoreServicesTests : IDisposable
{
    private readonly string _tempRoot;

    public CoreServicesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "PS2IsoManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore cleanup issues on temp folder
        }
    }

    private string CreateDir(string name)
    {
        string path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte[] CreateDeterministicPayload(int length, int seed)
    {
        var rng = new Random(seed);
        var data = new byte[length];
        rng.NextBytes(data);
        return data;
    }

    private static byte[] CreateValidJpegBytes(int length)
    {
        var data = CreateDeterministicPayload(length, seed: 101);
        data[0] = 0xFF;
        data[1] = 0xD8;
        data[2] = 0xFF;
        return data;
    }

    private static byte[] CreateValidPngBytes(int length)
    {
        var data = CreateDeterministicPayload(length, seed: 202);
        byte[] sig = { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };
        Array.Copy(sig, data, sig.Length);
        return data;
    }

    private static void WriteCover(string rootDir, string gameId, byte[]? content = null)
    {
        string artDir = Path.Combine(rootDir, "ART");
        Directory.CreateDirectory(artDir);
        File.WriteAllBytes(Path.Combine(artDir, $"{gameId}_COV.jpg"), content ?? CreateValidJpegBytes(2048));
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    [Fact]
    public void UlCfgService_Roundtrip_CaseInsensitiveRenameAndDelete()
    {
        string dir = CreateDir("ulcfg");
        string ulCfgPath = Path.Combine(dir, "ul.cfg");

        var g1 = new GameEntry { DisplayName = "God of War II", GameId = "SCUS_974.81", ChunkCount = 5, Media = MediaType.DVD };
        var g2 = new GameEntry { DisplayName = "Crash Bandicoot", GameId = "SLUS_202.38", ChunkCount = 1, Media = MediaType.CD };

        UlCfgService.AppendEntry(ulCfgPath, g1);
        UlCfgService.AppendEntry(ulCfgPath, g2);

        var loaded = UlCfgService.ReadAll(ulCfgPath);
        Assert.Equal(2, loaded.Count);
        Assert.Equal("God of War II", loaded[0].DisplayName);
        Assert.Equal("SCUS_974.81", loaded[0].GameId);
        Assert.Equal(5, loaded[0].ChunkCount);
        Assert.Equal(MediaType.DVD, loaded[0].Media);
        Assert.Equal(MediaType.CD, loaded[1].Media);

        // Case-insensitive rename
        UlCfgService.RenameEntry(ulCfgPath, "scus_974.81", "God of War 2");
        loaded = UlCfgService.ReadAll(ulCfgPath);
        Assert.Equal("God of War 2", loaded[0].DisplayName);

        // Case-insensitive delete
        UlCfgService.DeleteEntry(ulCfgPath, "slus_202.38");
        loaded = UlCfgService.ReadAll(ulCfgPath);
        Assert.Single(loaded);
        Assert.Equal("SCUS_974.81", loaded[0].GameId);
    }

    [Fact]
    public async Task IsoSplitterService_SplitAndReassemble_IsBitExact()
    {
        string srcDir = CreateDir("iso_src");
        string outDir = CreateDir("iso_out");
        string isoPath = Path.Combine(srcDir, "test.iso");

        byte[] payload = CreateDeterministicPayload(350_000, seed: 42);
        await File.WriteAllBytesAsync(isoPath, payload);

        byte chunks = await IsoSplitterService.SplitAsync(
            isoPath, outDir, "Shadow of the Colossus", "SCUS_974.72",
            chunkSizeBytes: 100_000);

        Assert.Equal(4, chunks);

        string[] chunkPaths = IsoSplitterService.GetChunkPaths(outDir, "Shadow of the Colossus", "SCUS_974.72", chunks);
        Assert.All(chunkPaths, p => Assert.True(File.Exists(p)));

        using var ms = new MemoryStream();
        foreach (string cp in chunkPaths)
        {
            byte[] part = await File.ReadAllBytesAsync(cp);
            ms.Write(part, 0, part.Length);
        }

        Assert.Equal(SHA256.HashData(payload), SHA256.HashData(ms.ToArray()));
    }

    [Fact]
    public async Task CoverArtService_Ps2Launcher_DownloadsJpegCoverToArtlAndLogoToLogo()
    {
        string outDir = CreateDir("ps2l_artl");
        byte[] jpegBytes = CreateValidJpegBytes(3200);
        byte[] pngLogoBytes = CreateValidPngBytes(4096);

        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "http://ps2api.appdadz.com/art/SLUS_217.82_COV.jpg")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(jpegBytes)
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                return resp;
            }
            if (url == "http://ps2api.appdadz.com/logo/SLUS_217.82_LOGO.png")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(pngLogoBytes)
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var result = await CoverArtService.DownloadPs2LauncherAssetsAsync(
            "slus_217.82", outDir, downloadLogo: true, httpClient: client);

        Assert.NotNull(result.CoverPath);
        Assert.NotNull(result.LogoPath);
        Assert.Equal(Path.Combine(outDir, "ARTL", "SLUS_217.82_COV.jpg"), result.CoverPath);
        Assert.Equal(Path.Combine(outDir, "LOGO", "SLUS_217.82_LOGO.png"), result.LogoPath);
        Assert.Equal(jpegBytes, await File.ReadAllBytesAsync(result.CoverPath!));
        Assert.Equal(pngLogoBytes, await File.ReadAllBytesAsync(result.LogoPath!));
        Assert.False(Directory.Exists(Path.Combine(outDir, "ART")));
    }

    [Fact]
    public async Task CoverArtService_Ps2Launcher_FallsBackToPngAndRejectsHtmlOrCorruptBytes()
    {
        string outDir = CreateDir("ps2l_fallback");
        byte[] pngCoverBytes = CreateValidPngBytes(2500);

        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("_COV.jpg", StringComparison.OrdinalIgnoreCase))
            {
                var bad = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(new string('<', 2000))
                };
                bad.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
                return bad;
            }
            if (url == "http://ps2api.appdadz.com/art/SCUS_974.81_COV.png")
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(pngCoverBytes)
                };
                ok.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return ok;
            }
            if (url == "http://ps2api.appdadz.com/logo/SCUS_974.81_LOGO.png")
            {
                var tiny = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(CreateValidPngBytes(128))
                };
                tiny.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return tiny;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var result = await CoverArtService.DownloadPs2LauncherAssetsAsync(
            "SCUS_974.81", outDir, downloadLogo: true, httpClient: client);

        Assert.Equal(Path.Combine(outDir, "ARTL", "SCUS_974.81_COV.png"), result.CoverPath);
        Assert.Null(result.LogoPath);
        Assert.False(Directory.Exists(Path.Combine(outDir, "LOGO")));
    }

    [Fact]
    public void CoverArtService_ArtlAndArt_CoexistIndependently_AndPreferArtl()
    {
        string root = CreateDir("art_coexist");
        WriteCover(root, "SLUS_209.46", CreateValidJpegBytes(1500));

        // Fallback finds ART when ARTL does not exist yet
        Assert.Equal(Path.Combine(root, "ART", "SLUS_209.46_COV.jpg"), CoverArtService.FindExistingCover("SLUS_209.46", root));
        Assert.Null(CoverArtService.FindExistingCover("SLUS_209.46", root, CoverArtSource.Ps2Launcher, fallbackToOther: false));

        string artlDir = Path.Combine(root, "ARTL");
        Directory.CreateDirectory(artlDir);
        string artlFile = Path.Combine(artlDir, "SLUS_209.46_COV.jpg");
        File.WriteAllBytes(artlFile, CreateValidJpegBytes(2200));

        // Once ARTL exists, FindExistingCover prefers ARTL over ART
        Assert.Equal(artlFile, CoverArtService.FindExistingCover("SLUS_209.46", root));
        Assert.Equal(artlFile, CoverArtService.FindExistingCover("SLUS_209.46", root, CoverArtSource.Ps2Launcher, fallbackToOther: false));
        Assert.Equal(Path.Combine(root, "ART", "SLUS_209.46_COV.jpg"), CoverArtService.FindExistingCover("SLUS_209.46", root, CoverArtSource.Opl, fallbackToOther: false));
    }

    [Fact]
    public void GamesCacheService_RenameEntry_UpdatesExact188ByteRecordAndPreservesOthers()
    {
        string root = CreateDir("games_bin_test");
        string dvdDir = Path.Combine(root, "DVD");
        Directory.CreateDirectory(dvdDir);
        string cachePath = Path.Combine(dvdDir, "games.bin");

        var data = new byte[GamesCacheService.EntrySize * 2];

        // Entry 0: stale entry with trailing space
        GamesCacheService.WriteNullTerminatedString(data, 0, 161, "GTA Vice City Stories ");
        GamesCacheService.WriteNullTerminatedString(data, 161, 13, "SLUS_215.90");
        GamesCacheService.WriteNullTerminatedString(data, 174, 5, ".iso");
        data[179] = 1;
        data[180] = 0x14;
        data[181] = 1;
        BitConverter.GetBytes(2082u).CopyTo(data, 184);

        // Entry 1: untouched sibling game
        int e1 = GamesCacheService.EntrySize;
        GamesCacheService.WriteNullTerminatedString(data, e1 + 0, 161, "Persona 4");
        GamesCacheService.WriteNullTerminatedString(data, e1 + 161, 13, "SLUS_217.82");
        GamesCacheService.WriteNullTerminatedString(data, e1 + 174, 5, ".iso");
        data[e1 + 179] = 1;
        data[e1 + 180] = 0x14;
        data[e1 + 181] = 1;
        BitConverter.GetBytes(4096u).CopyTo(data, e1 + 184);

        File.WriteAllBytes(cachePath, data);

        bool updated = GamesCacheService.RenameEntry(
            root,
            MediaType.DVD,
            "SLUS_215.90",
            "SLUS_215.90.GTA Vice City Stories.iso",
            "GTA VCS: Remastered?",
            "SLUS_215.90.GTA VCS_ Remastered_.iso");

        Assert.True(updated);

        byte[] result = File.ReadAllBytes(cachePath);
        Assert.Equal(GamesCacheService.EntrySize * 2, result.Length);
        Assert.Equal("GTA VCS_ Remastered_", GamesCacheService.ReadNullTerminatedString(result, 0, 161));
        Assert.Equal("SLUS_215.90", GamesCacheService.ReadNullTerminatedString(result, 161, 13));
        Assert.Equal(".iso", GamesCacheService.ReadNullTerminatedString(result, 174, 5));
        Assert.Equal(2082u, BitConverter.ToUInt32(result, 184));
        Assert.Equal("Persona 4", GamesCacheService.ReadNullTerminatedString(result, e1 + 0, 161));
        Assert.Equal(4096u, BitConverter.ToUInt32(result, e1 + 184));
    }

    [Fact]
    public void GamesCacheService_RenameEntry_NoOpWhenMissing_AndDeletesCorruptCache()
    {
        string root = CreateDir("games_bin_edge");
        Assert.False(GamesCacheService.RenameEntry(
            root, MediaType.CD, "SLUS_202.38", "SLUS_202.38.Crash.iso", "Crash Bandicoot", "SLUS_202.38.Crash Bandicoot.iso"));

        string cdDir = Path.Combine(root, "CD");
        Directory.CreateDirectory(cdDir);
        string corruptCache = Path.Combine(cdDir, "games.bin");
        File.WriteAllBytes(corruptCache, new byte[50]);

        Assert.False(GamesCacheService.RenameEntry(
            root, MediaType.CD, "SLUS_202.38", "SLUS_202.38.Crash.iso", "Crash Bandicoot", "SLUS_202.38.Crash Bandicoot.iso"));
        Assert.False(File.Exists(corruptCache));
    }
}
