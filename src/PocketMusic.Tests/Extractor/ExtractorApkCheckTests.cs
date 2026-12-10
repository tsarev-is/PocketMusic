using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace PocketMusic.Tests.Extractor;

public sealed class ExtractorApkCheckTests
{
    private const string Abi = "arm64-v8a";
    private const string TopPath = "lib/arm64-v8a/libqjs.so";
    private const string NestedPath = "lib/arm64-v8a/libpython.zip.so";
    private const string NestedName = "usr/lib/libssl.so";
    private static readonly byte[] Asset = Encoding.UTF8.GetBytes("extractor fixture");

    [TestCase("valid", null, null)]
    [TestCase("top-4k", "PMX004", TopPath)]
    [TestCase("nested-4k", "PMX004", NestedPath + "!" + NestedName)]
    [TestCase("truncated", "PMX003", TopPath)]
    [TestCase("unexpected-abi", "PMX003", "Unexpected APK ABI x86_64")]
    public async Task ValidatesFixtureApksWithTheProductionMsBuildTask(string fixture, string? code, string? diagnostic)
    {
        var temporary = Directory.CreateTempSubdirectory("pm-apk-check-");
        try
        {
            var apk = Path.Combine(temporary.FullName, "fixture.apk");
            var aar = Path.Combine(temporary.FullName, "pinned.aar");
            var project = Path.Combine(temporary.FullName, "Fixture.proj");

            var goodElf = Elf(0x4000);
            var goodPrefix = Prefix(goodElf);
            using (var original = ZipFile.Open(aar, ZipArchiveMode.Create))
            {
                Add(original, $"jni/{Abi}/libqjs.so", goodElf);
                Add(original, $"jni/{Abi}/libpython.zip.so", goodPrefix);
            }

            using (var package = ZipFile.Open(apk, ZipArchiveMode.Create))
            {
                var executable = fixture switch
                {
                    "top-4k" => Elf(0x1000),
                    "truncated" => goodElf[..80],
                    _ => goodElf,
                };
                Add(package, TopPath, executable);
                Add(package, NestedPath, fixture == "nested-4k" ? Prefix(Elf(0x1000)) : goodPrefix);
                if (fixture == "unexpected-abi")
                    Add(package, "lib/x86_64/libqjs.so", goodElf);

                foreach (var asset in new[] { "yt-dlp", "yt-dlp.version", "yt-dlp-public.key", "self-test-url.txt" })
                    Add(package, "assets/extractor/" + asset, Asset);
            }

            if (fixture == "truncated")
                SetDeclaredLength(apk, TopPath, goodElf.Length);

            new XElement("Project",
                new XElement("Import", new XAttribute("Project", RepositoryPaths.File("build", "extractor.targets"))),
                new XElement("Target", new XAttribute("Name", "CheckFixture"),
                    new XElement("ExtractorApkCheck",
                        new XAttribute("Apks", apk),
                        new XAttribute("RequiredAbi", Abi),
                        new XAttribute("Names", "libqjs.so;libpython.zip.so"),
                        new XAttribute("Aar", aar),
                        new XAttribute("ZipappSha256", Convert.ToHexString(SHA256.HashData(Asset))))))
                .Save(project);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var (status, output) = await CheckAsync(project, timeout.Token);
            if (code is null)
                Assert.That(status, Is.Zero, output);
            else
            {
                Assert.Multiple(() =>
                {
                    Assert.That(status, Is.Not.Zero, output);
                    Assert.That(output, Does.Contain("error " + code).And.Contain(diagnostic).And.Not.Contain("MSB4018"));
                });
            }
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Output)> CheckAsync(string project, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "msbuild", project, "-t:CheckFixture", "-nologo" })
            info.ArgumentList.Add(argument);

        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            return (process.ExitCode, await output + await errors);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
    }

    private static byte[] Elf(ulong alignment)
    {
        // ELF64 little-endian AArch64 header with one PT_LOAD.
        var bytes = new byte[120];
        new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1 }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x12), 183);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x20), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x36), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x38), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(64 + 0x30), alignment);
        return bytes;
    }

    private static byte[] Prefix(byte[] elf)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            Add(archive, NestedName, elf);
        return bytes.ToArray();
    }

    private static void Add(ZipArchive zip, string name, byte[] bytes)
    {
        using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        entry.Write(bytes);
    }

    private static void SetDeclaredLength(string apk, string name, int length)
    {
        // Keep the advertised ELF size large enough for the header, while leaving its stream truncated.
        var bytes = File.ReadAllBytes(apk);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 6, 4));
        while (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)) == 0x02014b50)
        {
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 28));
            if (Encoding.UTF8.GetString(bytes, offset + 46, nameLength) == name)
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset + 24), length);
                File.WriteAllBytes(apk, bytes);
                return;
            }

            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 32));
            offset += 46 + nameLength + extraLength + commentLength;
        }

        Assert.Fail("Test ZIP entry was not found.");
    }
}
