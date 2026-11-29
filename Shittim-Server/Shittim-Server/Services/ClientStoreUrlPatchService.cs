using System.Text;
using BlueArchiveAPI.Configuration;

namespace Shittim_Server.Services
{
    // UnityWebRequest (NPA.Editor.Network) respects Windows IE/System Proxy (e.g. Clash/FlClash on 127.0.0.1:7890),
    // which causes external HTTPS requests from BlueArchive.exe to leave via the proxy process instead of BlueArchive.exe
    // and therefore bypass mitmproxy --mode local:BlueArchive.exe. In addition, ToySteam builds its store lookup from a
    // literal with no name server in offline mode. Rewriting these shorter loopback URLs directly in global-metadata.dat
    // routes all UnityWebRequest SDK calls (Store AppDetails, Toy Bolt /toy/sdk/*.nx, and Push /sdk/push/*) straight to
    // 127.0.0.1:<HostPort> (bypassing system proxies via 127.* override) while preserving exact bit-for-bit restore.
    public class ClientStoreUrlPatchService : IHostedService
    {
        private const uint Il2CppMetadataMagic = 0xFAB11BAF;
        private const int MetadataHeaderMinBytes = 24;

        private sealed record LiteralUrlPatch(string Name, string StockUrl, string LocalPathSuffix);

        private static readonly LiteralUrlPatch[] LiteralPatches =
        [
            new(
                "steam-store-appdetails",
                "https://store.steampowered.com/api/appdetails?appids={0}",
                "/api/appdetails?appids={0}"),
            new(
                "toy-sdk-base",
                "https://public.api.nexon.com/toy",
                "/toy"),
            new(
                "toy-push-base",
                "https://sdk-push.mp.nexon.com",
                "/push"),
        ];

        private readonly ILogger<ClientStoreUrlPatchService> logger;

        public ClientStoreUrlPatchService(ILogger<ClientStoreUrlPatchService> logger)
        {
            this.logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (!IsEnabled())
            {
                try
                {
                    RewriteAll(toLocal: false);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to restore client UnityWebRequest URLs when disabled");
                }
                return Task.CompletedTask;
            }

            try
            {
                RewriteAll(toLocal: true);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to point client UnityWebRequest URLs at the local server");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                RewriteAll(toLocal: false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to restore client UnityWebRequest URLs");
            }

            return Task.CompletedTask;
        }

        private static bool IsEnabled()
        {
            var env = Environment.GetEnvironmentVariable("SHITTIM_AUTO_PATCH_CLIENT_STORE_URL");
            if (!string.IsNullOrWhiteSpace(env) && bool.TryParse(env, out var enabled))
                return enabled;

            return Config.Instance.ServerConfiguration.AutoPatchClientStoreUrl;
        }

        private static string GetLocalOrigin()
        {
            var host = Config.Instance.ServerConfiguration.HostAddress;
            if (string.IsNullOrWhiteSpace(host))
                host = "127.0.0.1";

            var port = Config.Instance.ServerConfiguration.HostPort;
            if (string.IsNullOrWhiteSpace(port))
                port = "5000";

            return $"http://{host.Trim()}:{port.Trim()}";
        }

        // Each replacement is shorter than the stock url, so it goes down over the same bytes and only the record's length
        // moves. That keeps the tail of the stock text sitting untouched under it and restoring writes all original bytes
        // and the original length back bit-for-bit.
        private void RewriteAll(bool toLocal)
        {
            var path = ClientMetadataPatchService.GetMetadataPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return;

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < MetadataHeaderMinBytes)
            {
                logger.LogWarning("Metadata file {MetadataPath} is too small ({Length} bytes); leaving URLs alone", path, bytes.Length);
                return;
            }

            var magic = BitConverter.ToUInt32(bytes, 0);
            if (magic != Il2CppMetadataMagic)
            {
                logger.LogWarning("Metadata file {MetadataPath} has unexpected magic 0x{Magic:X8}; leaving URLs alone", path, magic);
                return;
            }

            var literals = BitConverter.ToInt32(bytes, 8);
            var literalsSize = BitConverter.ToInt32(bytes, 12);
            var data = BitConverter.ToInt32(bytes, 16);
            var dataSize = BitConverter.ToInt32(bytes, 20);

            if (literals < 0 || literalsSize < 0 || literals + (long)literalsSize > bytes.Length ||
                data < 0 || dataSize < 0 || data + (long)dataSize > bytes.Length)
            {
                logger.LogWarning("Metadata file {MetadataPath} has out-of-range string literal headers; leaving URLs alone", path);
                return;
            }

            var localOrigin = GetLocalOrigin();
            var pendingWrites = new List<(string Name, string Url, int RecordOffset, int DataOffset, byte[] Wanted)>();

            foreach (var patch in LiteralPatches)
            {
                var localUrl = localOrigin + patch.LocalPathSuffix;
                var stock = Encoding.UTF8.GetBytes(patch.StockUrl);
                var local = Encoding.UTF8.GetBytes(localUrl);

                if (local.Length > stock.Length)
                {
                    logger.LogWarning(
                        "Local URL {LocalUrl} ({LocalLen} bytes) exceeds stock literal {StockUrl} ({StockLen} bytes) for {PatchName}; skipping",
                        localUrl, local.Length, patch.StockUrl, stock.Length, patch.Name);
                    continue;
                }

                var wantedUrl = toLocal ? localUrl : patch.StockUrl;
                var wanted = toLocal ? local : stock;

                var record = -1;
                var index = 0;
                var alreadyWanted = false;
                var ambiguous = false;

                for (var i = literals; i + 8 <= literals + literalsSize; i += 8)
                {
                    var length = BitConverter.ToInt32(bytes, i);
                    var at = BitConverter.ToInt32(bytes, i + 4);
                    if (at < 0 || length < 0 || at + (long)length > dataSize)
                        continue;

                    if (length != stock.Length && length != local.Length)
                        continue;

                    var text = bytes.AsSpan(data + at, length);
                    var isStock = length == stock.Length && text.SequenceEqual(stock);
                    var isLocal = length == local.Length && text.SequenceEqual(local);
                    if (!isStock && !isLocal)
                        continue;

                    if (record >= 0)
                    {
                        logger.LogWarning("More than one {PatchName} literal in {MetadataPath}; leaving it alone", patch.Name, path);
                        ambiguous = true;
                        break;
                    }

                    record = i;
                    index = at;
                    alreadyWanted = toLocal ? isLocal : isStock;
                }

                if (ambiguous)
                    continue;

                if (record < 0)
                {
                    if (toLocal)
                        logger.LogWarning("Could not find {PatchName} literal in {MetadataPath}; leaving it alone", patch.Name, path);
                    continue;
                }

                if (alreadyWanted)
                {
                    if (toLocal)
                        logger.LogInformation("Client URL {PatchName} already set to {Url}: {MetadataPath}", patch.Name, wantedUrl, path);
                    continue;
                }

                pendingWrites.Add((patch.Name, wantedUrl, record, data + index, wanted));
            }

            if (pendingWrites.Count == 0)
                return;

            using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                foreach (var write in pendingWrites)
                {
                    stream.Position = write.DataOffset;
                    stream.Write(write.Wanted, 0, write.Wanted.Length);

                    stream.Position = write.RecordOffset;
                    stream.Write(BitConverter.GetBytes(write.Wanted.Length), 0, 4);
                }

                stream.Flush(true);
            }

            foreach (var write in pendingWrites)
                logger.LogInformation("Client URL {PatchName} set to {Url}: {MetadataPath}", write.Name, write.Url, path);
        }
    }
}
