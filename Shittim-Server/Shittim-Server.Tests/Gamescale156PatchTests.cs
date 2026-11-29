using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("native-ias-patch")]
public class Gamescale156PatchTests : IDisposable
{
    private static readonly byte[] IfinpayV156 =
    [
        0x48, 0x89, 0xF1, 0xBA, 0x93, 0xB3, 0xCD, 0x2F,
        0xE8, 0xC0, 0x7F, 0xE3, 0xFF, 0xC7, 0x44, 0x24, 0x28, 0x00, 0x00, 0x00, 0x00
    ];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-gs156-{Guid.NewGuid():N}");
    private readonly RecordingLogger _log = new();
    private readonly string _path;

    private static readonly (string Name, int Offset, string Original, string Expected)[] Urls =
    [
        ("toy", 0x100, "https://public.api.nexon.com/toy", "http://userxx@127.0.0.1:5000/toy"),
        ("ims", 0x180, "https://public.api.nexon.com/ims", "http://userxx@127.0.0.1:5000/ims"),
        ("ias", 0x200, "https://public.api.nexon.com/ias/live/public", "http://userxx@127.0.0.1:5000/ias/live/public"),
        ("stamp", 0x280, "https://public.api.nexon.com/stamp/live", "http://userxx@127.0.0.1:5000/stamp/live"),
        ("toy_v2", 0x300, "https://public.api.nexon.com/toy/v2", "http://userxx@127.0.0.1:5000/toy/v2"),
        ("sdk_api", 0x380, "https://public.api.nexon.com/sdk-api", "http://userxx@127.0.0.1:5000/sdk-api"),
        ("toy_push", 0x400, "https://public.api.nexon.com/toy-push/live", "http://userxx@127.0.0.1:5000/toy-push/live"),
        ("pcc_gid", 0x480, "https://platform.gamescale.nexon.com/pcc/gid", "http://userxxxxxxxxxx@127.0.0.1:5000/pcc/gid"),
    ];

    private const int IfinpayOffset = 0x600;

    public Gamescale156PatchTests()
    {
        Directory.CreateDirectory(_dir);
        var data = new byte[4096];

        foreach (var (_, offset, original, _) in Urls)
            Encoding.ASCII.GetBytes(original).CopyTo(data, offset);

        IfinpayV156.CopyTo(data, IfinpayOffset);

        _path = Path.Combine(_dir, "gamescale.core.dll");
        File.WriteAllBytes(_path, data);

        Environment.SetEnvironmentVariable("SHITTIM_IAS_PATCH_PORT", "5000");
        Environment.SetEnvironmentVariable("SHITTIM_AUTO_PATCH_GAMESCALE_IAS", "true");
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GAMESCALE_CORE_PATH", _path);
    }

    [Fact]
    public async Task FixedWidthUrlsPreserveExactLengthAndInlineTailsAndRestoreByteIdentical()
    {
        var originalBytes = File.ReadAllBytes(_path);
        var originalHash = Convert.ToHexString(SHA256.HashData(originalBytes));

        var service = new ClientNativeIasPatchService(_log);
        await service.StartAsync(CancellationToken.None);

        var patched = File.ReadAllBytes(_path);
        foreach (var (_, offset, original, expected) in Urls)
        {
            Assert.Equal(original.Length, expected.Length);
            var actual = Encoding.ASCII.GetString(patched, offset, expected.Length);
            Assert.Equal(expected, actual);
            Assert.Equal(0, patched[offset + expected.Length]);
            Assert.DoesNotContain('\0', actual);
        }

        // Verify clang-cl inline tail constants still align byte-for-byte
        Assert.Equal("amp/live", Encoding.ASCII.GetString(patched, 0x280 + 31, 8));
        Assert.Equal("y/v2", Encoding.ASCII.GetString(patched, 0x300 + 31, 4));
        Assert.Equal("-api", Encoding.ASCII.GetString(patched, 0x380 + 32, 4));

        // Verify IFInpay v1.5.6.0 mov edx, 0x2FCDB393 -> mov edx, 0
        Assert.Equal(new byte[] { 0xBA, 0x00, 0x00, 0x00, 0x00 }, patched[(IfinpayOffset + 3)..(IfinpayOffset + 8)]);
        Assert.DoesNotContain(_log.Entries, e => e.Level == LogLevel.Error);

        // Idempotent second start while already patched
        await new ClientNativeIasPatchService(_log).StartAsync(CancellationToken.None);
        Assert.Equal(patched, File.ReadAllBytes(_path));

        // Clean revert back to exact original SHA-256
        await service.StopAsync(CancellationToken.None);
        var restored = File.ReadAllBytes(_path);
        Assert.Equal(originalHash, Convert.ToHexString(SHA256.HashData(restored)));
        Assert.False(File.Exists(_path + ".shittim_native_ias_patch.json"));
    }

    public void Dispose()
    {
        foreach (var name in new[]
        {
            "SHITTIM_IAS_PATCH_PORT", "SHITTIM_AUTO_PATCH_GAMESCALE_IAS", "SHITTIM_CLIENT_GAMESCALE_CORE_PATH"
        })
            Environment.SetEnvironmentVariable(name, null);

        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private sealed class RecordingLogger : ILogger<ClientNativeIasPatchService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
