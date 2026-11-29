using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace BlueArchiveLauncher.Services;

/// <summary>
/// Manages an idempotent, tagged loopback redirect block in Windows hosts so BlueArchive.exe
/// connects directly to 127.0.0.2 (Windows loopback, bypassing FlClash TUN and eliminating
/// WinDivert / windows-redirector.exe completely).
/// </summary>
public static class HostsManager
{
    public const string LoopbackProxyIp = "127.0.0.2";
    public const string BlockStartMarker = "# >>> BLUEARCHIVE_LAUNCHER_START (auto-managed, removed on exit)";
    public const string BlockEndMarker = "# <<< BLUEARCHIVE_LAUNCHER_END";

    public static readonly string DefaultHostsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "drivers", "etc", "hosts");

    public static readonly IReadOnlyList<string> ManagedDomains =
    [
        // Server config & CDN (server_config rewritten locally; asset bundles forwarded upstream in Online CDN mode)
        "d2vaidpni345rp.cloudfront.net",
        // Regional game API (:5000) & gateway (:5100) hosts
        "nxm-eu-bagl.nexon.com",
        "nxm-th-bagl.nexon.com",
        "nxm-kr-bagl.nexon.com",
        "nxm-tw-bagl.nexon.com",
        "nxm-ios-bagl.nexon.com",
        "nxm-or-bagl.nexon.com",
        // Accounts / SDK / config / telemetry / NGS hosts
        "public.api.nexon.com",
        "sandbox.api.nexon.com",
        "signin.nexon.com",
        "pre-signin.nexon.com",
        "test-signin.nexon.com",
        "dev-signin.nexon.com",
        "config.na.nexon.com",
        "psm-log.ngs.nexon.com",
        "toy.log.nexon.io",
        "sdk-push.mp.nexon.com",
        "gtable.inface.nexon.com",
        "test-gtable.inface.nexon.com",
        "dev-gtable.inface.nexon.com",
        "platform.gamescale.nexon.com",
        "x-init.ngs.nexon.com",
        "x-phaethon.ngs.nexon.com",
        "x-csauth.ngs.nexon.com",
        "bolo7yechd.execute-api.ap-northeast-1.amazonaws.com"
    ];

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DnsFlushResolverCacheNative();

    public static bool FlushDnsCache()
    {
        try
        {
            return DnsFlushResolverCacheNative();
        }
        catch
        {
            return false;
        }
    }

    public static string RemoveManagedBlock(string content)
    {
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>(lines.Length);
        var inBlock = false;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(BlockStartMarker, StringComparison.Ordinal))
            {
                inBlock = true;
                continue;
            }
            if (inBlock)
            {
                if (trimmed.StartsWith(BlockEndMarker, StringComparison.Ordinal))
                    inBlock = false;
                continue;
            }
            kept.Add(line);
        }

        // Trim trailing blank lines left behind by previous block removal
        while (kept.Count > 0 && string.IsNullOrWhiteSpace(kept[^1]))
            kept.RemoveAt(kept.Count - 1);

        if (kept.Count == 0)
            return string.Empty;

        return string.Join("\r\n", kept) + "\r\n";
    }

    public static string ApplyManagedBlock(
        string existingContent,
        IReadOnlyList<string>? domains = null,
        string targetIp = LoopbackProxyIp)
    {
        var clean = RemoveManagedBlock(existingContent);
        var list = domains ?? ManagedDomains;

        var sb = new StringBuilder(clean.Length + list.Count * 48 + 160);
        if (!string.IsNullOrEmpty(clean))
        {
            sb.Append(clean);
            if (!clean.EndsWith("\r\n", StringComparison.Ordinal))
                sb.Append("\r\n");
            sb.Append("\r\n");
        }

        sb.Append(BlockStartMarker).Append("\r\n");
        foreach (var domain in list)
        {
            sb.Append(targetIp).Append(' ').Append(domain).Append("\r\n");
        }
        sb.Append(BlockEndMarker).Append("\r\n");
        return sb.ToString();
    }

    public static bool HasManagedBlock(string? hostsPath = null)
    {
        var path = hostsPath ?? DefaultHostsPath;
        if (!File.Exists(path))
            return false;
        var text = File.ReadAllText(path, Encoding.UTF8);
        return text.Contains(BlockStartMarker, StringComparison.Ordinal);
    }

    public static (bool Ok, string Message) Install(string? hostsPath = null, bool flushDns = true)
    {
        var path = hostsPath ?? DefaultHostsPath;
        try
        {
            var backupPath = path + ".ba_launcher.bak";
            var existing = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty;

            if (!File.Exists(backupPath))
            {
                var cleanOriginal = RemoveManagedBlock(existing);
                File.WriteAllText(backupPath, cleanOriginal, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            ClearReadOnlyAttribute(path);
            var updated = ApplyManagedBlock(existing);
            File.WriteAllText(path, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (flushDns)
                FlushDnsCache();

            return (true, $"已写入 {ManagedDomains.Count} 条回环 hosts 映射 ({LoopbackProxyIp}) 并刷新 DNS 缓存。");
        }
        catch (Exception ex)
        {
            return (false, $"写入 hosts 失败：{ex.Message}");
        }
    }

    public static (bool Ok, bool Changed, string Message) Remove(string? hostsPath = null, bool flushDns = true)
    {
        var path = hostsPath ?? DefaultHostsPath;
        try
        {
            if (!File.Exists(path))
                return (true, false, "hosts 文件不存在，无需清理。");

            var existing = File.ReadAllText(path, Encoding.UTF8);
            if (!existing.Contains(BlockStartMarker, StringComparison.Ordinal))
                return (true, false, "hosts 中无启动器托管条目。");

            ClearReadOnlyAttribute(path);
            var cleaned = RemoveManagedBlock(existing);
            File.WriteAllText(path, cleaned, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (flushDns)
                FlushDnsCache();

            return (true, true, "已清理启动器托管的 hosts 映射并刷新 DNS 缓存。");
        }
        catch (Exception ex)
        {
            return (false, false, $"清理 hosts 失败：{ex.Message}");
        }
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        if (!File.Exists(path))
            return;
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }
}
