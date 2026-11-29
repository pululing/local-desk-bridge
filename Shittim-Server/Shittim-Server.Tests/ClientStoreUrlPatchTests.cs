using System.Text;
using Microsoft.Extensions.Logging;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("metadata-url-patch")]
public class ClientStoreUrlPatchTests : IDisposable
{
    private const uint Il2CppMetadataMagic = 0xFAB11BAF;
    private const string StoreStock = "https://store.steampowered.com/api/appdetails?appids={0}";
    private const string StoreLocal = "http://127.0.0.1:5000/api/appdetails?appids={0}";
    private const string ToyStock = "https://public.api.nexon.com/toy";
    private const string ToyLocal = "http://127.0.0.1:5000/toy";
    private const string PushStock = "https://sdk-push.mp.nexon.com";
    private const string PushLocal = "http://127.0.0.1:5000/push";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-store-url-{Guid.NewGuid():N}");
    private readonly RecordingLogger _log = new();
    private readonly string _path;

    public ClientStoreUrlPatchTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "global-metadata.dat");
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_METADATA_PATH", _path);
        Environment.SetEnvironmentVariable("SHITTIM_AUTO_PATCH_CLIENT_STORE_URL", "true");
    }

    [Fact]
    public async Task StartRewritesAllUnityWebRequestUrlsAndStopRestoresBitForBit()
    {
        var original = BuildSyntheticMetadata([StoreStock, "unrelated-literal", ToyStock, PushStock]);
        File.WriteAllBytes(_path, original);

        var service = new ClientStoreUrlPatchService(_log);
        await service.StartAsync(CancellationToken.None);

        var patchedLiterals = ReadLiterals(File.ReadAllBytes(_path));
        Assert.Equal([StoreLocal, "unrelated-literal", ToyLocal, PushLocal], patchedLiterals);

        // Second start on an already-patched file must stay idempotent.
        await service.StartAsync(CancellationToken.None);
        Assert.Equal([StoreLocal, "unrelated-literal", ToyLocal, PushLocal], ReadLiterals(File.ReadAllBytes(_path)));

        await service.StopAsync(CancellationToken.None);
        Assert.Equal(original, File.ReadAllBytes(_path));
    }

    [Fact]
    public async Task DisablingPatchRestoresPreviouslyPatchedMetadataAfterUngracefulStop()
    {
        var original = BuildSyntheticMetadata([StoreStock, ToyStock, PushStock]);
        File.WriteAllBytes(_path, original);

        await new ClientStoreUrlPatchService(_log).StartAsync(CancellationToken.None);
        Assert.NotEqual(original, File.ReadAllBytes(_path));

        Environment.SetEnvironmentVariable("SHITTIM_AUTO_PATCH_CLIENT_STORE_URL", "false");
        await new ClientStoreUrlPatchService(_log).StartAsync(CancellationToken.None);

        Assert.Equal(original, File.ReadAllBytes(_path));
    }

    [Fact]
    public async Task DuplicateLiteralIsSkippedWithoutCorruptingMetadata()
    {
        var original = BuildSyntheticMetadata([ToyStock, ToyStock, StoreStock, PushStock]);
        File.WriteAllBytes(_path, original);

        var service = new ClientStoreUrlPatchService(_log);
        await service.StartAsync(CancellationToken.None);

        var patchedLiterals = ReadLiterals(File.ReadAllBytes(_path));
        Assert.Equal([ToyStock, ToyStock, StoreLocal, PushLocal], patchedLiterals);

        await service.StopAsync(CancellationToken.None);
        Assert.Equal(original, File.ReadAllBytes(_path));
    }

    private static byte[] BuildSyntheticMetadata(string[] literals)
    {
        var tableOffset = 32;
        var tableSize = literals.Length * 8;
        var dataOffset = tableOffset + tableSize;

        using var dataStream = new MemoryStream();
        var records = new List<(int Length, int Offset)>(literals.Length);
        foreach (var literal in literals)
        {
            var bytes = Encoding.UTF8.GetBytes(literal);
            records.Add((bytes.Length, (int)dataStream.Position));
            dataStream.Write(bytes, 0, bytes.Length);
        }

        var dataBytes = dataStream.ToArray();
        var file = new byte[dataOffset + dataBytes.Length];

        BitConverter.GetBytes(Il2CppMetadataMagic).CopyTo(file, 0);
        BitConverter.GetBytes(31).CopyTo(file, 4);
        BitConverter.GetBytes(tableOffset).CopyTo(file, 8);
        BitConverter.GetBytes(tableSize).CopyTo(file, 12);
        BitConverter.GetBytes(dataOffset).CopyTo(file, 16);
        BitConverter.GetBytes(dataBytes.Length).CopyTo(file, 20);

        for (var i = 0; i < records.Count; i++)
        {
            BitConverter.GetBytes(records[i].Length).CopyTo(file, tableOffset + i * 8);
            BitConverter.GetBytes(records[i].Offset).CopyTo(file, tableOffset + i * 8 + 4);
        }

        dataBytes.CopyTo(file, dataOffset);
        return file;
    }

    private static List<string> ReadLiterals(byte[] bytes)
    {
        var tableOffset = BitConverter.ToInt32(bytes, 8);
        var tableSize = BitConverter.ToInt32(bytes, 12);
        var dataOffset = BitConverter.ToInt32(bytes, 16);
        var result = new List<string>(tableSize / 8);

        for (var i = tableOffset; i + 8 <= tableOffset + tableSize; i += 8)
        {
            var length = BitConverter.ToInt32(bytes, i);
            var at = BitConverter.ToInt32(bytes, i + 4);
            result.Add(Encoding.UTF8.GetString(bytes, dataOffset + at, length));
        }

        return result;
    }

    public void Dispose()
    {
        foreach (var name in new[] { "SHITTIM_CLIENT_METADATA_PATH", "SHITTIM_AUTO_PATCH_CLIENT_STORE_URL" })
            Environment.SetEnvironmentVariable(name, null);

        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private sealed class RecordingLogger : ILogger<ClientStoreUrlPatchService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
